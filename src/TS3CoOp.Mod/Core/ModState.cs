using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        private static int sCounter = 0;
        private static int sLastCommand = 0;
        private static bool sPumping = false;   // is our real-time timer running?
        private static int sLastFollowSeq = 0;  // the last host state we copied
        private static string sLastSaveName = null;   // the save name we last told the bridge

        // How often the real-time pump runs, in milliseconds. It's how fast we notice the bridge's messages, so it sets the delay.
        private const float kPumpMilliseconds = 100f;
        private static int sPumpCount = 0;   // for the jobs that don't need to run ten times a second

        // The last real speed. Build/buy and CAS stop the clock, and that must never reach the other players as "the host paused".
        private static Sims3.SimIFace.Gameflow.GameSpeed sLastLiveSpeed = Sims3.SimIFace.Gameflow.GameSpeed.Normal;

        // Clock correction on a client. Drift = our time minus the host's, in sim minutes: positive means we're ahead.
        private const float kToleranceMinutes = 0.5f;        // inside this nobody corrects anything: TS3 drifts a little on its own (a bit more is allowed at high speed)
        private const float kToleranceMinutesPaused = 0.2f;  // while the host is paused there is no network delay to allow for
        private const float kMaxHoldMinutes = 3f;            // ahead by more than this: only report it. Pausing for longer than a few seconds is worse than the drift
        private const float kMaxCatchUpMinutes = 240f;       // behind by more than this: only report it. A returning host can be hours behind (1 real minute in build/buy = 1 sim hour at 1x)
        private static int sSyncMode = 0;                    // one of the Mailbox.Sync... values
        private static DateTime sLastFollowAt = DateTime.Now;   // when a new host state last arrived

        // Crash safety: never change speed for a correction more than once a second, or right after a replayed interaction started.
        private static DateTime sLastCorrectionAt = DateTime.MinValue;
        private static DateTime sReplayStartedAt = DateTime.MinValue;
        private static int sLastHostSpeed = -1;   // so a real host pause/unpause is still followed instantly

        // Interactions from the other player wait here while our clock is being corrected, and run once we're in step again.
        private static System.Collections.Generic.List<string> sReplayQueue = new System.Collections.Generic.List<string>();
        private static System.Collections.Generic.List<DateTime> sReplayQueueTimes = new System.Collections.Generic.List<DateTime>();
        private const double kMaxReplayWaitSeconds = 60.0;   // queued entries can wait a while (a pause, a long interaction ahead). Older: drop it
        // A replay the game refused while the puppet was still busy (getting into the pool, walking over): try it again a few times.
        private static System.Collections.Generic.List<string> sRetryLines = new System.Collections.Generic.List<string>();
        private static System.Collections.Generic.List<DateTime> sRetryAt = new System.Collections.Generic.List<DateTime>();
        private static System.Collections.Generic.Dictionary<string, DateTime> sRetryFirst = new System.Collections.Generic.Dictionary<string, DateTime>();
        private const double kRetrySeconds = 12.0;   // keep trying this long after the first refusal, once a second
        private const float kTownieFarMeters = 12f;  // a townie the owner's Sim talks to, further than this from where it stands there: bring it over

        // Position sync. The owner sends where its Sims stand; we put a puppet right when it stands idle in the wrong place.
        private const int kPositionPumps = 15;            // every 15 pumps = 1.5 seconds: a puppet is never wrong for long (about 1 line a second)
        private const float kDriftMeters = 1.5f;          // closer than this counts as "the same spot": a Sim is about half a metre wide, and
                                                          // the same chair or counter seen from two PCs can differ by a step
        private const float kSnapMeters = 20f;            // further than this: teleport. Walking 20+ metres takes long and drifts on the way
        private const float kOtherLotWalkMeters = 8f;     // on another lot (or the street vs a lot): only walk when it's right next door
        private const int kWalkTries = 2;                 // two walks that didn't get it there (no route, blocked): teleport instead
        private const double kFixWaitSeconds = 5.0;       // after a correction, give it this long before judging that puppet again
        private const double kStrikeSeconds = 1.0;        // two sightings in a row must be at least this far apart (old lines can arrive in a burst)
        private const double kArriveGraceSeconds = 6.0;   // owner arrived on another lot: a busy puppet gets this long to get there itself
        private static bool kShowDriftPopups = true;      // a popup for every correction. On for testing; switch off once it behaves
        private static System.Collections.Generic.Dictionary<ulong, int> sDriftStrikes = new System.Collections.Generic.Dictionary<ulong, int>();   // puppet -> times seen in the wrong place in a row
        private static System.Collections.Generic.Dictionary<ulong, DateTime> sDriftSeenAt = new System.Collections.Generic.Dictionary<ulong, DateTime>();   // puppet -> when we last counted a sighting
        private static System.Collections.Generic.Dictionary<ulong, DateTime> sLastFixAt = new System.Collections.Generic.Dictionary<ulong, DateTime>();   // puppet -> when we last corrected it
        private static System.Collections.Generic.Dictionary<ulong, int> sWalksTried = new System.Collections.Generic.Dictionary<ulong, int>();   // puppet -> walks since it was last in the right place

        // Interactions that open CAS or a shopping screen. Replaying one would pull the other player into that screen too,
        // so the puppet just walks over to the object instead. Matched against the definition's type name, e.g. "...Mirror+ChangeAppearance+Definition".
        private static readonly string[] kModeOpeners = new string[] {
            "+ChangeAppearance+", "+ChangeScaleColor+", "+CreateAnOutfit+", "+PlanOutfit+", "+PurchaseCustomOutfit+",
            "+EditOutfit+", "+CustomizeCollarAndCoats+", "+PlanResortUniform+", "+EditSimInCAS+",
            "Sims3.Gameplay.Objects.HobbiesSkills.TattooChair+", "ShoppingRabbitHole+" };

        // The interaction we last reported for each Sim (key = SimDescriptionId, value = InteractionInstance.Id).
        private static System.Collections.Generic.Dictionary<ulong, ulong> sLastInteractionIds =
            new System.Collections.Generic.Dictionary<ulong, ulong>();

        // Interactions we replayed for the other player (key = GroupId). Their follow-ups share the GroupId, so none get sent back.
        private static System.Collections.Generic.Dictionary<ulong, bool> sReplayedGroups =
            new System.Collections.Generic.Dictionary<ulong, bool>();

        // Autonomous actions are sent like clicks now. The puppets' own free will is off on the other PC (RefreshPuppets), so nothing doubles.
        // Flood guard: when this many messages already wait for the bridge, an autonomous one isn't sent. Clicks and cancels always are.
        private const int kMaxPendingForAutonomous = 12;
        // A popup for every autonomous action that WAS sent? Off: with free will synced they come every few seconds. Skips always show.
        private static bool kShowAutonomousPopups = false;

        // Queue sync. We watch every Sim's whole queue, not just what it's doing now: an interaction is sent the moment it's queued,
        // and a cancel is sent when one we sent gets cancelled (still waiting in the queue, or while running).
        private static System.Collections.Generic.Dictionary<ulong, System.Collections.Generic.List<ulong>> sQueueSeen =
            new System.Collections.Generic.Dictionary<ulong, System.Collections.Generic.List<ulong>>();   // SimDescriptionId -> interaction Ids seen last pump
        private static System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Interactions.InteractionInstance> sSentInteractions =
            new System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Interactions.InteractionInstance>();   // what we sent, by its Id
        private static System.Collections.Generic.Dictionary<ulong, bool> sCancelsSent =
            new System.Collections.Generic.Dictionary<ulong, bool>();   // sent interactions whose cancel we already sent
        // Receiving side: "senderSimId:senderInteractionId" -> the replay we queued for it, so a cancel finds it.
        private static System.Collections.Generic.Dictionary<string, Sims3.Gameplay.Interactions.InteractionInstance> sReplayedBySender =
            new System.Collections.Generic.Dictionary<string, Sims3.Gameplay.Interactions.InteractionInstance>();

        // The object table, built once per world load. NetId = a hash of the object's key, so both PCs get the same number.
        private static System.Collections.Generic.Dictionary<ulong, Sims3.SimIFace.ObjectGuid> sObjectsByNetId =
            new System.Collections.Generic.Dictionary<ulong, Sims3.SimIFace.ObjectGuid>();   // NetId -> the local object's ObjectId
        private static System.Collections.Generic.Dictionary<ulong, ulong> sNetIdByObjectId =
            new System.Collections.Generic.Dictionary<ulong, ulong>();   // local ObjectId.Value -> NetId
        private static bool sObjectTableBuilt = false;

        // Save transfer (a player joins, or a client drifted too far): the server pauses everyone, the host saves, the others load it.
        private static DateTime sHoldSince = DateTime.MinValue;   // backstop: a hold never lasts longer than kMaxJoinHoldMinutes
        private const int kMaxJoinHoldMinutes = 9;               // the server gives up after 2 (save) + 4 (load) minutes at most
        private static bool sHold = false;                 // the server says: stay paused until everyone has the save
        private static bool sSessionOver = false;          // the host left: we stopped syncing, until the next world load
        private static int sSpeedBeforeHold = -1;          // the speed to go back to afterwards, if we're the clock
        private static string sJoinQuestion = null;        // host: "count|names|again", waiting to be shown
        private static bool sAskOpen = false;              // host: the join question is on screen
        private static bool sSavePending = false;          // host: the server asked us to save
        private static bool sSaveRunning = false;          // host: our save task is busy
        private static int sSaveTries = 0;
        private static DateTime sSaveRetryAt = DateTime.MinValue;
        private const int kMaxSaveTries = 6;               // 6 tries, 5 seconds apart, then we tell the server it failed
        private static string sLoadFile = null;            // a fresh save the bridge unpacked for us
        private static string sHouseholdTodo = null;       // client: "id|name|used=a,b" from the server ("||used=..." = ask the player)
        private static ulong sReportedHousehold = 0;       // the active household we last told the server about
        private static string sPlayersText = null;         // map tags: "name=householdId,..." from the server
        private static bool sPlayersChanged = false;
        private static System.Collections.Generic.List<Sims3.Gameplay.MapTags.MapTag> sPlayerTags =
            new System.Collections.Generic.List<Sims3.Gameplay.MapTags.MapTag>();   // the tags we added, so we can take them away again

        // A new household: the client makes it in Edit Town, we spot it back in live mode and send it; the host moves it in and saves.
        private static System.Collections.Generic.Dictionary<ulong, bool> sHouseholdsBefore = null;   // client: households that existed when "create new" was picked; null = not watching
        private static Sims3.Gameplay.CAS.Household sNewHousehold = null;   // client: the household we found and send
        private static string sNewHouseholdFailed = null;   // client: why the host couldn't add it, waiting to be shown
        private static string sHouseholdOffer = null;       // host: "player|lotId|funds|file|name", waiting to be shown
        private static bool sNewHouseholdTaskOpen = false;  // one of these dialogs is on screen

        // Puppets: the Sims of another player's household. Their own free will is switched off on our PC, because only their owner's
        // game decides what they do; its actions arrive here as replays. Key = SimDescriptionId, value = the Autonomy we switched off,
        // so we switch exactly that one back on later (a Sim that gets reset comes back with a new one).
        private static System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Autonomy.Autonomy> sPuppets =
            new System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Autonomy.Autonomy>();
        // The game keeps a "free will off" counter per Sim, and it goes into the save. We add this many at once, so a save made
        // while a Sim was our puppet (a fresh save from the host, or a normal save) shows our part clearly, and we can take it off again.
        // The game's own reasons (a wedding, a performance, a ghost hunt) only ever add 1 or 2.
        private const int kPuppetMark = 1000;
        private static bool sPuppetsHealed = false;   // this world load's leftover marks are cleaned (at the first pump in live mode)
    }
}
