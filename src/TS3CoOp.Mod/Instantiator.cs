using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public class Instantiator
    {
        [Tunable]
        protected static bool kInstantiator = false;
        static Instantiator()
        {
            World.OnWorldLoadFinishedEventHandler += new EventHandler(OnWorldLoadFinished);
            World.OnWorldQuitEventHandler += new EventHandler(OnWorldQuit);
        }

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

        // Position sync. The owner sends where its Sims stand; we put a puppet right when it stands idle in the wrong place.
        private const int kPositionPumps = 30;            // every 30 pumps = 3 seconds: a puppet is never wrong for long, and it's under 1 line a second
        private const float kDriftMeters = 1.5f;          // closer than this counts as "the same spot": a Sim is about half a metre wide, and
                                                          // the same chair or counter seen from two PCs can differ by a step
        private const float kSnapMeters = 20f;            // further than this: teleport. Walking 20+ metres takes long and drifts on the way
        private const float kOtherLotWalkMeters = 8f;     // on another lot (or the street vs a lot): only walk when it's right next door
        private const int kWalkTries = 2;                 // two walks that didn't get it there (no route, blocked): teleport instead
        private const double kFixWaitSeconds = 8.0;       // after a correction, give it this long before judging that puppet again
        private const double kStrikeSeconds = 2.0;        // two sightings in a row must be at least this far apart (old lines can arrive in a burst)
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
        
        private static void OnWorldLoadFinished(object sender, EventArgs e)
        {
            try
            {
                sCounter = 0;
                sLastCommand = 0;
                sLastFollowSeq = 0;
                sLastSaveName = null;   // so the first pump writes the name into the new mailbox
                sSyncMode = 0;
                sLastLiveSpeed = Sims3.SimIFace.Gameflow.GameSpeed.Normal;
                sLastFollowAt = DateTime.Now;
                sPumpCount = 0;
                sLastCorrectionAt = DateTime.MinValue;
                sReplayStartedAt = DateTime.MinValue;
                sLastHostSpeed = -1;
                sReplayQueue.Clear();
                sReplayQueueTimes.Clear();
                sLastInteractionIds.Clear();   // new world, start watching interactions from scratch
                sReplayedGroups.Clear();
                sQueueSeen.Clear();
                sSentInteractions.Clear();
                sCancelsSent.Clear();
                sReplayedBySender.Clear();
                sDriftStrikes.Clear();   // new world, no puppet has drifted yet
                sDriftSeenAt.Clear();
                sLastFixAt.Clear();
                sWalksTried.Clear();
                sHold = false;   // a new world starts free. If the others still wait, the server tells us again
                sSessionOver = false;
                sSpeedBeforeHold = -1;
                sJoinQuestion = null;
                sAskOpen = false;
                sSavePending = false;
                sSaveRunning = false;
                sLoadFile = null;
                sHouseholdTodo = null;
                sReportedHousehold = 0;
                sHouseholdsBefore = null;   // a new world: no household transfer is going on any more
                sNewHousehold = null;
                sNewHouseholdFailed = null;
                sHouseholdOffer = null;
                sNewHouseholdTaskOpen = false;
                sPlayersText = null;   // tags don't live in the save; the server sends the list again after the load
                sPlayerTags.Clear();
                sPuppets.Clear();          // the old world's Sims are gone. Marks that came with the save are cleaned at the first live pump
                sPuppetsHealed = false;
                ClearObjectTable();   // new world, build the table again
                Mailbox.Init();

                AlarmManager.Global.AddAlarm(1f, TimeUnit.Minutes, new AlarmTimerCallback(ShowHello),
                    "TS3CoOp hello", AlarmType.NeverPersisted, null);
                AlarmManager.Global.AddAlarmRepeating(1f, TimeUnit.Minutes, new AlarmTimerCallback(Tick),
                    1f, TimeUnit.Minutes, "TS3CoOp tick", AlarmType.NeverPersisted, null);

                // Hear about every pause and speed change right away. Remove first, so we never listen twice.
                Sims3.Gameplay.Gameflow.GameSpeedChanged -= new GameSpeedChangedCallback(OnGameSpeedChanged);
                Sims3.Gameplay.Gameflow.GameSpeedChanged += new GameSpeedChangedCallback(OnGameSpeedChanged);

                PublishState();
                StartPump();
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        private static void OnWorldQuit(object sender, EventArgs e)
        {
            sPumping = false;
            Sims3.Gameplay.Gameflow.GameSpeedChanged -= new GameSpeedChangedCallback(OnGameSpeedChanged);
            Mailbox.Retire();
            ClearObjectTable();
            sLastInteractionIds.Clear();
            sReplayedGroups.Clear();
            ClearObjectTable();
        }

        private static void Tick()
        {
            try
            {
                sCounter++;
                Mailbox.WriteInt(Mailbox.CounterOffset, sCounter);
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        // Has the bridge left us a new message? Runs on the real-time timer, so chat also arrives while paused.
        private static void CheckMessages()
        {
            int command = Mailbox.ReadInt(Mailbox.CommandOffset);
            if (command == sLastCommand) return;

            // Only show chat in live mode proper. A notification during the lot picker, CAS or a menu can jam that screen.
            // We don't ack it yet, so it stays waiting in the mailbox and shows up as soon as we're back in live mode.
            if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;

            sLastCommand = command;
            int length = Mailbox.ReadInt(Mailbox.LengthOffset);
            if (length < 0 || length > Mailbox.MaxText) length = 0;   // never trust what comes in from outside
            StyledNotification.Show(new StyledNotification.Format(Mailbox.ReadText(length),
                StyledNotification.NotificationStyle.kSystemMessage));
            Mailbox.WriteInt(Mailbox.AckOffset, command);   // tell the bridge we're ready for the next one
        }

        // Our Tick alarm runs on sim time and stops when the game is paused, so the clock gets a real-time timer.
        private static void StartPump()
        {
            sPumping = true;
            // The UI version: the Gameplay one counts as a running UI task, which blocks the game's own "Let's play" task.
            Simulator.AddObject(new Sims3.UI.OneShotFunctionTask(new Sims3.UI.Function(Pump),
                StopWatch.TickStyles.Milliseconds, kPumpMilliseconds));
        }

        private static void Pump()
        {
            if (!sPumping) return;   // the world was closed, so let the timer die
            try
            {
                sPumpCount++;
                PublishState();
                if (sPumpCount % 5 == 0) PublishSaveName();   // the name hardly ever changes, so twice a second is plenty
                if (sPumpCount % 5 == 0) ReportActiveHousehold();
                if (sPlayersChanged || sPumpCount % 10 == 0) RefreshPuppets();      // every second too. Before the tags, which clear sPlayersChanged
                if (sPlayersChanged || sPumpCount % 50 == 0) RefreshPlayerTags();   // every 5 s too: the game rebuilds its tags now and then
                CheckMessages();
                if (sSessionOver) { }   // the session ended: our clock is ours, nobody to follow or wait for
                else if (sHold) EnforceHold(); else ApplyFollow();   // during a save transfer we stay paused instead of following
                CheckSaveAndJoin();
                BuildObjectTableOnce();
                if (!sSessionOver) CheckInteractions();   // nobody to send them to any more
                if (!sSessionOver && sPumpCount % kPositionPumps == 0) SendPositions();   // every 3 seconds: where our Sims stand
                Mailbox.FlushActions();   // hand the next queued interaction to the bridge, if the slot is free
                CheckIncomingActions();
            }
            catch (Exception ex)
            {
                sPumping = false;    // stop, or we'd show the same error ten times a second
                ShowError(ex);
                return;
            }
            // A one-shot task runs once, so schedule the next one.
            // The UI version: the Gameplay one counts as a running UI task, which blocks the game's own "Let's play" task.
            Simulator.AddObject(new Sims3.UI.OneShotFunctionTask(new Sims3.UI.Function(Pump),
                StopWatch.TickStyles.Milliseconds, kPumpMilliseconds));
        }

        private static void OnGameSpeedChanged(Sims3.SimIFace.Gameflow.GameSpeed newSpeed, bool locked)
        {
            try
            {
                PublishState();
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        // On a client, the bridge tells us what the host's game is doing. Copy its speed and pause, and keep our clock close to
        // the host's: if we're ahead we wait for it, if we're behind we run faster until we've caught up.
        private static void ApplyFollow()
        {
            int seq = Mailbox.ReadInt(Mailbox.FollowSeqOffset);
            if (seq == 0)
            {
                // We're not following anyone: we're the clock (the host, or whoever took over while the host is away).
                StopFollowing();
                return;
            }

            // In CAS, build/buy or a menu the speed belongs to the game. Our GameStates call would clear its lock,
            // so wait: we don't remember this seq, so we try again on the next tick and apply it once we're back in live mode.
            if (Sims3.Gameplay.Gameflow.GameSpeedLocked || !GameStates.IsLiveState)
            {
                SetSyncMode(Mailbox.SyncWeAway);
                return;
            }

            // The bridge packs two things into the speed number: the speed in the low byte, the host's flags in the next one.
            int packed = Mailbox.ReadInt(Mailbox.FollowSpeedOffset);
            int hostSpeed = packed & 0xFF;
            int hostFlags = (packed >> 8) & 0xFF;
            if (hostSpeed > 4) { sLastFollowSeq = seq; return; }   // never trust what comes in from outside
            if (hostSpeed == 4) hostSpeed = 3;   // skip is unstable on clients, so use the fastest normal speed
            long hostTicks = (long)(uint)Mailbox.ReadInt(Mailbox.FollowTicksLowOffset) | ((long)Mailbox.ReadInt(Mailbox.FollowTicksHighOffset) << 32);

            bool release = false;
            if (seq != sLastFollowSeq)
            {
                sLastFollowSeq = seq;
                sLastFollowAt = DateTime.Now;
            }
            else
            {
                // No news. If the host went quiet while we were pausing or racing to catch up, let go,
                // or we'd wait for a clock that isn't coming.
                bool silent = (DateTime.Now - sLastFollowAt).TotalSeconds > 3.0;
                release = silent && (sSyncMode == Mailbox.SyncHolding || sSyncMode == Mailbox.SyncCatchingUp);
                if (!release) return;
            }

            int mode = Mailbox.SyncInStep;
            int wanted = hostSpeed;

            if ((hostFlags & Mailbox.FlagAway) != 0)
            {
                // The host is in build/buy or CAS. Its clock is stopped, so there's nothing to compare with. Keep running.
                mode = Mailbox.SyncHostAway;
            }
            else if (!release)
            {
                float drift = SimClock.ConvertFromTicks(SimClock.CurrentTicks - hostTicks, TimeUnit.Minutes);   // positive = we're ahead
                float tolerance = hostSpeed == 0 ? kToleranceMinutesPaused : kToleranceMinutes + 0.15f * SpeedRate(hostSpeed);
                float stop = tolerance * 0.5f;   // once we're correcting, keep going until well inside the band, so we don't flip at its edge

                if (drift > kMaxHoldMinutes || drift < -kMaxCatchUpMinutes) mode = Mailbox.SyncTooFar;
                // Ahead while the clock is paused: we're paused too, so there's nothing to hold. Count it as in step,
                // or replays would wait the whole pause. Once the clock runs again, being ahead means holding, as before.
                else if (hostSpeed != 0 && (drift > tolerance || (sSyncMode == Mailbox.SyncHolding && drift > stop))) mode = Mailbox.SyncHolding;
                else if (drift < -tolerance || (sSyncMode == Mailbox.SyncCatchingUp && drift < -stop)) mode = Mailbox.SyncCatchingUp;

                if (mode == Mailbox.SyncHolding) wanted = 0;   // wait for the host to catch up with us
                else if (mode == Mailbox.SyncCatchingUp) wanted = CatchUpSpeed(hostSpeed, -drift);
            }

            // Safety: a correction (starting or ending a hold or a catch-up) may change our speed at most once a second,
            // and never in the first second after a replayed interaction started. A real host pause/unpause is always followed at once.
            bool hostChanged = hostSpeed != sLastHostSpeed;
            sLastHostSpeed = hostSpeed;
            bool correcting = mode == Mailbox.SyncHolding || mode == Mailbox.SyncCatchingUp;
            bool wasCorrecting = sSyncMode == Mailbox.SyncHolding || sSyncMode == Mailbox.SyncCatchingUp;
            if ((correcting || wasCorrecting) && mode != sSyncMode && !hostChanged && !release)
            {
                DateTime now = DateTime.Now;
                if ((now - sLastCorrectionAt).TotalSeconds < 1.0 || (now - sReplayStartedAt).TotalSeconds < 1.0) return;   // the next host state tries again
                sLastCorrectionAt = now;
            }
            SetSyncMode(mode);

            Sims3.SimIFace.Gameflow.GameSpeed target = (Sims3.SimIFace.Gameflow.GameSpeed)wanted;
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != target)
                // GameStates sets the speed exactly. The other contexts would turn "pause while paused" into "play".
                Sims3.Gameplay.Gameflow.SetGameSpeed(target, Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
        }

        // We just became the clock. If we were pausing or racing to correct our time, go back to the speed we were following,
        // or we'd stay paused (or at 3x) with nobody left to tell us otherwise.
        private static void StopFollowing()
        {
            sLastFollowSeq = 0;
            if (sSyncMode == Mailbox.SyncInStep) return;
            int mode = sSyncMode;
            SetSyncMode(Mailbox.SyncInStep);
            bool correcting = mode == Mailbox.SyncHolding || mode == Mailbox.SyncCatchingUp;
            if (correcting && sLastHostSpeed >= 0 && !Sims3.Gameplay.Gameflow.GameSpeedLocked && GameStates.IsLiveState)
                Sims3.Gameplay.Gameflow.SetGameSpeed((Sims3.SimIFace.Gameflow.GameSpeed)sLastHostSpeed,
                    Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
            sLastHostSpeed = -1;   // so the first state we follow later is applied at once
        }

        // Sim minutes per real second at each speed, roughly: the game runs Normal, Double and Triple at 1x, 3x and 10x.
        private static float SpeedRate(int speed)
        {
            if (speed == 2) return 3f;
            if (speed == 3) return 10f;
            return 1f;
        }

        // How fast to run to catch up: 10x while we're more than 3 sim minutes behind, 3x for the last bit. Never slower than the clock.
        private static int CatchUpSpeed(int hostSpeed, float behindMinutes)
        {
            int speed = behindMinutes > 3f ? 3 : 2;
            return hostSpeed > speed ? hostSpeed : speed;
        }

        // Tells the bridge what the correction is doing, so it can show it. Only writes when it changes.
        private static void SetSyncMode(int mode)
        {
            if (mode == sSyncMode) return;
            sSyncMode = mode;
            Mailbox.WriteInt(Mailbox.SyncModeOffset, mode);
        }

        // Tells the bridge which save is loaded: "Name.sims3", or "World.world" for a new world that hasn't been saved yet.
        private static void PublishSaveName()
        {
            string name = null;
            Sims3.UI.IOptionsModel options = Sims3.UI.Responder.Instance.OptionsModel;
            if (options != null) name = options.SaveName;
            if (name == null || name.Length == 0) name = Sims3.Gameplay.GameStates.LoadFileName;
            if (name == null) name = "";

            int colon = name.IndexOf(':');   // on vacation it's "Name.sims3:China_0x...", and we only want the home save
            if (colon >= 0) name = name.Substring(0, colon);

            if (name == sLastSaveName) return;   // only write when it changes
            sLastSaveName = name;
            Mailbox.WriteSaveName(name);
        }

        // Writes the time, speed and pause state into the mailbox for the bridge.
        // Build/buy and CAS stop the clock on their own: the game locks the speed to "pause", or pauses the simulator itself.
        // That must not reach the other players as "the host paused". So while we're away we keep sending the last real speed
        // and set the Away flag: the others keep running, and they know our time isn't moving.
        private static void PublishState()
        {
            bool live = GameStates.IsLiveState;
            bool locked = Sims3.Gameplay.Gameflow.GameSpeedLocked;
            bool away = !live || locked;

            Sims3.SimIFace.Gameflow.GameSpeed speed = Sims3.Gameplay.Gameflow.CurrentGameSpeed;
            if (!away) sLastLiveSpeed = speed;   // a real choice by the player, remember it
            else speed = sLastLiveSpeed;         // the game's own pause: send the last real one instead

            int flags = 0;
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Pause) flags |= Mailbox.FlagClockPaused;
            if (GameUtils.IsPaused()) flags |= Mailbox.FlagGamePaused;
            if (locked) flags |= Mailbox.FlagSpeedLocked;
            if (live) flags |= Mailbox.FlagLiveMode;
            if (away)
            {
                flags |= Mailbox.FlagAway;
                if (GameStates.IsBuildBuyLikeState) flags |= Mailbox.FlagBuildBuy;
                if (GameStates.IsCasState) flags |= Mailbox.FlagCas;
            }

            Mailbox.WriteState(SimClock.CurrentTicks, (int)speed, flags);
        }

        private static void ShowHello()
        {
            StyledNotification.Show(new StyledNotification.Format("TS3Co-Op is running!",
                StyledNotification.NotificationStyle.kSystemMessage));
            ShowSimIds();
        }

        // Test: notice when a Sim in the active household starts a new interaction.
        private static void CheckInteractions()
        {
            try
            {
                // Same rule as chat: no popups during the lot picker, CAS, build/buy or a menu.
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;

                Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.ActiveHousehold;
                if (household == null) return;

                foreach (Sims3.Gameplay.CAS.SimDescription simDescription in household.SimDescriptions)
                {
                    CheckSimQueue(simDescription);
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);   // our own catch, so one bad interaction can't stop the pump
            }
        }

        // Compares the Sim's queue with what we saw last pump. New entries get reported (and sent), and for the ones we sent:
        // cancelled = send a cancel. That counts both "still waiting, removed by the player" and "stopped while running".
        // An entry that simply finished needs nothing: the puppet finishes its copy on its own.
        private static void CheckSimQueue(Sims3.Gameplay.CAS.SimDescription simDescription)
        {
            if (simDescription == null) return;
            Sims3.Gameplay.Actors.Sim sim = simDescription.CreatedSim;
            if (sim == null || sim.HasBeenDestroyed || sim.InteractionQueue == null) return;   // not in the world right now

            ulong simId = simDescription.SimDescriptionId;
            System.Collections.Generic.List<ulong> seen;
            if (!sQueueSeen.TryGetValue(simId, out seen)) seen = new System.Collections.Generic.List<ulong>();
            System.Collections.Generic.List<ulong> now = new System.Collections.Generic.List<ulong>();

            foreach (Sims3.Gameplay.Interactions.InteractionInstance entry in sim.InteractionQueue.InteractionList)
            {
                if (entry == null || entry.Hidden) continue;   // hidden helpers: the queue doesn't show them either
                now.Add(entry.Id);
                if (!seen.Contains(entry.Id)) ReportNewInteraction(simDescription, entry);
                if (entry.Cancelled) SendCancel(simId, entry.Id);   // cancelled, still on its way out: tell the others right away
            }
            foreach (ulong id in seen)
            {
                if (now.Contains(id)) continue;
                Sims3.Gameplay.Interactions.InteractionInstance gone;
                if (!sSentInteractions.TryGetValue(id, out gone)) continue;
                if (gone.Cancelled) SendCancel(simId, id);
                sSentInteractions.Remove(id);
                sCancelsSent.Remove(id);
            }
            sQueueSeen[simId] = now;
        }

        // Only for interactions we sent. Our replays aren't in sSentInteractions, so cancelling one never echoes back.
        private static void SendCancel(ulong simId, ulong interactionId)
        {
            if (!sSentInteractions.ContainsKey(interactionId) || sCancelsSent.ContainsKey(interactionId)) return;
            sCancelsSent[interactionId] = true;
            Mailbox.QueueAction("AC|" + simId + "|" + interactionId);   // "AC|actor|the sender's interaction Id"
        }

        // A new entry in one of our Sims' queues: show it, and send it unless it's one of our replays.
        private static void ReportNewInteraction(Sims3.Gameplay.CAS.SimDescription simDescription, Sims3.Gameplay.Interactions.InteractionInstance interaction)
        {
            if (interaction == null) return;
            ulong simId = simDescription.SimDescriptionId;

            // What the queue shows the player.
            string interactionName = interaction.GetInteractionNameForUI();
            if (interactionName == null || interactionName.Length == 0) interactionName = interaction.GetType().Name;

            // The identity we'd send over the network: the definition's type name.
            Sims3.Gameplay.Interactions.InteractionDefinition definition = interaction.InteractionDefinition;
            string definitionName = definition != null ? definition.GetType().FullName : interaction.GetType().FullName;

            // The target: a Sim gets its SimDescriptionId (shared between PCs), anything else only its ObjectId (local).
            Sims3.Gameplay.Interfaces.IGameObject target = interaction.Target;
            string targetName = "";
            string targetIdText = "none";
            string objectKeyText = "";
            if (target != null && !target.HasBeenDestroyed)
            {
                Sims3.Gameplay.Actors.Sim targetSim = target as Sims3.Gameplay.Actors.Sim;
                if (targetSim != null && targetSim.SimDescription != null)
                {
                    targetName = targetSim.SimDescription.FullName;
                    targetIdText = "sim " + targetSim.SimDescription.SimDescriptionId;
                }
                else
                {
                    targetName = target is Sims3.Gameplay.Core.Terrain ? "terrain" : target.GetLocalizedName();
                    if (targetName == null || targetName.Length == 0) targetName = target.GetType().Name;
                    targetIdText = "obj " + target.ObjectId.Value;
                    if (!(target is Sims3.Gameplay.Core.Terrain)) objectKeyText = ObjectKey(target);
                }
            }

            // Our own replays (and their follow-ups) came from the other player, so never send those back.
            bool replayed = sReplayedGroups.ContainsKey(interaction.GroupId);
            string sendNote = "";
            if (!replayed) sendNote = TrySendInteraction(interaction, simId);
            if (interaction.Autonomous && !replayed && sendNote.Length == 0 && !kShowAutonomousPopups) return;   // sent fine: no popup every few seconds

            string text = (replayed ? "[replayed] " : "") + simDescription.FullName + ": " + interactionName;
            if (targetName.Length > 0) text += " (" + targetName + ")";
            text += "\n[" + (interaction.Autonomous ? "autonomous" : "user-directed") + "] sim " + simId
                + " | def " + definitionName + " | target " + targetIdText;
            if (objectKeyText.Length > 0) text += "\nkey " + objectKeyText + "\nnet " + NetIdText(target);
            if (sendNote.Length > 0) text += "\n" + sendNote;

            StyledNotification.Show(new StyledNotification.Format(text,
                StyledNotification.NotificationStyle.kSystemMessage));
        }

        // A name for an object that both games agree on after loading the same save: lot, type, position, floor and facing.
        // Numbers are rounded and written as whole numbers, so a float wobble or a decimal comma can't make two PCs disagree.
        private static string ObjectKey(Sims3.Gameplay.Interfaces.IGameObject obj)
        {
            if (obj == null) return "none";

            System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;

            // Which lot it stands on. 0 means "not on a lot" (the street, the world).
            ulong lotId = 0;
            Sims3.Gameplay.Core.Lot lot = obj.LotCurrent;
            if (lot != null) lotId = lot.LotId;

            // Position in hundredths: 1.234 becomes 123.
            Sims3.SimIFace.Vector3 position = obj.Position;
            int x = (int)Math.Round(position.x * 100f);
            int y = (int)Math.Round(position.y * 100f);
            int z = (int)Math.Round(position.z * 100f);

            // Facing, in tenths. Only x and z, because objects turn on the floor and not upside down.
            Sims3.SimIFace.Vector3 forward = obj.ForwardVector;
            int fx = (int)Math.Round(forward.x * 10f);
            int fz = (int)Math.Round(forward.z * 10f);

            return "L" + lotId.ToString(invariant)
                + "|" + obj.GetType().FullName
                + "|" + x.ToString(invariant) + "," + y.ToString(invariant) + "," + z.ToString(invariant)
                + "|lv" + obj.Level.ToString(invariant)
                + "|f" + fx.ToString(invariant) + "," + fz.ToString(invariant);
        }

        // FNV-1a, 64 bit: a simple hash we write ourselves. string.GetHashCode is allowed to differ between PCs and game versions.
        private static ulong Fnv64(string text)
        {
            unchecked
            {
                ulong hash = 14695981039346656037UL;   // FNV offset basis
                for (int i = 0; i < text.Length; i++)
                {
                    hash ^= (ulong)text[i];
                    hash *= 1099511628211UL;   // FNV prime
                }
                return hash;
            }
        }

        private static void ClearObjectTable()
        {
            sObjectsByNetId.Clear();
            sNetIdByObjectId.Clear();
            sObjectTableBuilt = false;
        }

        // Builds the table the first time we're in live mode after a world load. Never runs again until the next load.
        private static void BuildObjectTableOnce()
        {
            if (sObjectTableBuilt) return;
            if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;   // wait until the lot is really up
            sObjectTableBuilt = true;   // set first, so an error below can't make us retry twice a second

            try
            {
                DateTime started = DateTime.Now;
                System.Globalization.CultureInfo invariant = System.Globalization.CultureInfo.InvariantCulture;

                sObjectsByNetId.Clear();
                sNetIdByObjectId.Clear();
                System.Collections.Generic.Dictionary<ulong, bool> duplicates = new System.Collections.Generic.Dictionary<ulong, bool>();
                System.Collections.Generic.Dictionary<ulong, string> duplicateTexts = new System.Collections.Generic.Dictionary<ulong, string>();
                System.Collections.Generic.Dictionary<ulong, int> duplicateCounts = new System.Collections.Generic.Dictionary<ulong, int>();
                int skipped = 0;
                int leftOut = 0;

                // Why objects were skipped. Each object counts under the first reason that matches.
                int skipDestroyed = 0;
                int skipSim = 0;
                int skipLot = 0;
                int skipNotInWorld = 0;
                int skipInventory = 0;
                int skipCarried = 0;

                Sims3.Gameplay.Abstracts.GameObject[] all = Sims3.Gameplay.Queries.GetObjects<Sims3.Gameplay.Abstracts.GameObject>();
                foreach (Sims3.Gameplay.Abstracts.GameObject obj in all)
                {
                    if (obj == null || obj.HasBeenDestroyed) { skipped++; skipDestroyed++; continue; }
                    if (obj is Sims3.Gameplay.Actors.Sim) { skipped++; skipSim++; continue; }   // Sims have their own IDs
                    if (obj is Sims3.Gameplay.Core.Lot) { skipped++; skipLot++; continue; }     // lots are objects too
                    if (!obj.InWorld) { skipped++; skipNotInWorld++; continue; }
                    if (obj.InInventory) { skipped++; skipInventory++; continue; }
                    if (obj.Parent is Sims3.Gameplay.Actors.Sim) { skipped++; skipCarried++; continue; }   // carried: its position follows the Sim

                    string key = ObjectKey(obj);
                    ulong netId = Fnv64(key);

                    if (duplicates.ContainsKey(netId))
                    {
                        leftOut++;   // a third (or fourth...) object with the same key
                        duplicateCounts[netId] = duplicateCounts[netId] + 1;
                        continue;
                    }
                    if (sObjectsByNetId.ContainsKey(netId))
                    {
                        // Two objects share this key, so we can't tell them apart. Leave both out, so we never pair the wrong ones.
                        sObjectsByNetId.Remove(netId);
                        duplicates[netId] = true;
                        duplicateTexts[netId] = DescribeKey(key, obj);
                        duplicateCounts[netId] = 2;
                        leftOut += 2;
                        continue;
                    }
                    sObjectsByNetId.Add(netId, obj.ObjectId);
                }

                // The other direction, for "which NetId does this object have?", and a checksum over all NetIds.
                // Addition and XOR don't care about order, so both PCs get the same checksum if they hold the same NetIds.
                ulong sumCheck = 0;
                ulong xorCheck = 0;
                foreach (System.Collections.Generic.KeyValuePair<ulong, Sims3.SimIFace.ObjectGuid> pair in sObjectsByNetId)
                {
                    sNetIdByObjectId[pair.Value.Value] = pair.Key;
                    unchecked
                    {
                        sumCheck += pair.Key;
                        xorCheck ^= pair.Key;
                    }
                }

                double milliseconds = (DateTime.Now - started).TotalMilliseconds;

                StyledNotification.Show(new StyledNotification.Format("Object table: " + sObjectsByNetId.Count + " objects, "
                    + duplicates.Count + " duplicate keys (" + leftOut + " objects left out), " + skipped + " skipped, built in "
                    + (int)milliseconds + " ms"
                    + "\nchecksum sum " + sumCheck.ToString("X16", invariant) + " xor " + xorCheck.ToString("X16", invariant)
                    + "\nskipped: Sims " + skipSim + ", lots " + skipLot + ", not in world " + skipNotInWorld
                    + ", inventory " + skipInventory + ", carried by Sim " + skipCarried + ", destroyed " + skipDestroyed,
                    StyledNotification.NotificationStyle.kSystemMessage));

                // Second notification: what the duplicate keys are. Sorted, so the order is the same on both PCs.
                System.Collections.Generic.List<string> dupeLines = new System.Collections.Generic.List<string>();
                foreach (System.Collections.Generic.KeyValuePair<ulong, string> pair in duplicateTexts)
                {
                    dupeLines.Add(pair.Value + " x" + duplicateCounts[pair.Key]);
                }
                dupeLines.Sort(StringComparer.Ordinal);
                if (dupeLines.Count > 0)
                {
                    string dupeText = "Dupes:";
                    int shown = 0;
                    foreach (string line in dupeLines)
                    {
                        if (shown == 10)
                        {
                            dupeText += "\n... and " + (dupeLines.Count - shown) + " more";
                            break;
                        }
                        dupeText += "\n" + line;
                        shown++;
                    }
                    StyledNotification.Show(new StyledNotification.Format(dupeText, StyledNotification.NotificationStyle.kSystemMessage));
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
        }

        // Short text for a duplicate key: the type's short name, the rounded position and the floor.
        // key looks like L<lot>|<type full name>|<x>,<y>,<z>|lv<level>|f<fx>,<fz>. A '|' never appears inside those parts.
        private static string DescribeKey(string key, Sims3.Gameplay.Abstracts.GameObject obj)
        {
            string position = "?";
            string level = "?";
            string[] parts = key.Split('|');
            if (parts.Length >= 4)
            {
                position = parts[2];
                level = parts[3];
            }
            return obj.GetType().Name + " at " + position + " " + level;
        }

        // The NetId of a local object as text, for the popup.
        private static string NetIdText(Sims3.Gameplay.Interfaces.IGameObject obj)
        {
            if (!sObjectTableBuilt) return "table not built yet";
            ulong netId;
            if (obj != null && sNetIdByObjectId.TryGetValue(obj.ObjectId.Value, out netId)) return netId.ToString();
            return "not in table";
        }

        // The local object for a NetId, or null if we don't know it (or it's gone). For replaying object actions later.
        public static Sims3.Gameplay.Abstracts.GameObject FindObject(ulong netId)
        {
            Sims3.SimIFace.ObjectGuid guid;
            if (!sObjectsByNetId.TryGetValue(netId, out guid)) return null;
            Sims3.Gameplay.Abstracts.GameObject obj = Sims3.Gameplay.Abstracts.GameObject.GetObject(guid);
            if (obj == null || obj.HasBeenDestroyed) return null;
            return obj;
        }

        // Sends a new interaction to the other player, if we can replay it: the target is a Sim, an object that's in the object table,
        // or a place (the ground, or a lot), which we send as a point in the world.
        // Returns a short "[not sent: why]" note for the popup whenever it does NOT send, so nothing is skipped silently; "" when sent.
        private static string TrySendInteraction(Sims3.Gameplay.Interactions.InteractionInstance interaction, ulong actorId)
        {
            // Autonomous: sent too, unless the outbox is backing up. Then they give way, and the position sync puts the puppet right later.
            if (interaction.Autonomous && Mailbox.PendingCount >= kMaxPendingForAutonomous) return "[not sent: autonomous, the outbox is busy]";
            if (interaction.PushedAsContinuation) return "[not sent: follow-up, the puppet's own copy pushes it]";
            if (interaction is Sims3.Gameplay.Socializing.SocialInteractionB) return "[not sent: reacting side of a social, the other game pushes it]";

            Sims3.Gameplay.Interactions.InteractionDefinition definition = interaction.InteractionDefinition;
            if (definition == null) return "[not sent: no definition]";
            Sims3.Gameplay.Interfaces.IGameObject target = interaction.Target;
            if (target == null) return "[not sent: no target]";

            // Who the target is: "s" = a Sim (the SimDescriptionId both games share), "o" = an object (its NetId from the table),
            // "t" = the ground (no id, only the point), "l" = a lot (its LotId, the same in both saves, plus the point if there is one).
            string kind;
            ulong targetId = 0;
            string point = "";
            Sims3.Gameplay.Actors.Sim targetSim = target as Sims3.Gameplay.Actors.Sim;
            Sims3.Gameplay.Core.Lot targetLot = target as Sims3.Gameplay.Core.Lot;
            if (target is Sims3.Gameplay.Core.Terrain)
            {
                // "Go here" and friends: the clicked spot lives in the interaction, not in the target. Ground interactions keep it as
                // their destination; anything else on the ground that was clicked keeps it in its Hit.
                Sims3.SimIFace.Vector3 spot = interaction is Sims3.Gameplay.Interactions.TerrainInteraction
                    ? interaction.GetTargetPosition() : ClickedPoint(interaction);
                if (!IsRealPoint(spot)) return "[not sent: no destination point]";
                kind = "t";
                point = PointText(spot);
            }
            else if (targetLot != null)
            {
                kind = "l";
                targetId = targetLot.LotId;
                Sims3.SimIFace.Vector3 spot = ClickedPoint(interaction);
                if (IsRealPoint(spot)) point = PointText(spot);   // most lot interactions only need the lot, so no point is fine
            }
            else if (targetSim != null)
            {
                if (targetSim.SimDescription == null) return "[not sent: target Sim has no description]";
                kind = "s";
                targetId = targetSim.SimDescription.SimDescriptionId;
            }
            else
            {
                // Objects bought after the join, duplicates and anything else we couldn't pair have no NetId, so we can't point at them.
                if (!sNetIdByObjectId.TryGetValue(target.ObjectId.Value, out targetId)) return "[not sent: object not in table]";
                kind = "o";
            }

            // Which exact choice: the social's name ("Chat"), or for a menu like the fridge's the recipe and serving ("Waffles~1~0~0").
            string variant = "";
            Sims3.Gameplay.Socializing.SocialInteractionA.Definition social = definition as Sims3.Gameplay.Socializing.SocialInteractionA.Definition;
            if (social != null)
            {
                if (social.ActionKey != null) variant = social.ActionKey;
            }
            else
            {
                variant = VariantKey(definition);
            }

            // How it started: "0" = the player clicked it, "1" = autonomous, "2" = the game pushed it (a career, a motive failure...).
            // Both games may push a "2" on their own, so the other side skips it when the puppet already has one of that type.
            string how = interaction.Autonomous ? "1"
                : (interaction.GetPriority().Level == Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected ? "0" : "2");

            // "A4|actor|kind|target|how|definition type|variant|interaction Id|x;y;z". A4 = A3 plus the point ("" if none).
            string text = "A4|" + actorId + "|" + kind + "|" + targetId + "|" + how + "|" + definition.GetType().FullName
                + "|" + variant + "|" + interaction.Id + "|" + point;
            if (text.Length > Mailbox.MaxActionText) return "[not sent: message too long]";
            Mailbox.QueueAction(text);
            sSentInteractions[interaction.Id] = interaction;   // so we notice when it gets cancelled
            return "";
        }

        // Places come with a point. Invalid, out-of-world and 0,0,0 all mean "no point".
        private static bool IsRealPoint(Sims3.SimIFace.Vector3 p)
        {
            if (p == Sims3.SimIFace.Vector3.Invalid || p == Sims3.SimIFace.Vector3.OutOfWorld || p == Sims3.SimIFace.Vector3.Empty) return false;
            return !float.IsNaN(p.x) && !float.IsInfinity(p.x) && !float.IsNaN(p.z) && !float.IsInfinity(p.z);
        }

        // "x;y;z" with a dot and 3 decimals (millimetres), the same text on every PC whatever its language.
        private static string PointText(Sims3.SimIFace.Vector3 p)
        {
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
            return p.x.ToString("0.###", c) + ";" + p.y.ToString("0.###", c) + ";" + p.z.ToString("0.###", c);
        }

        // Back from "x;y;z". False if it isn't three plain numbers.
        private static bool ParsePoint(string text, out Sims3.SimIFace.Vector3 p)
        {
            p = Sims3.SimIFace.Vector3.Invalid;
            string[] xyz = text.Split(';');
            if (xyz.Length != 3) return false;
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
            System.Globalization.NumberStyles s = System.Globalization.NumberStyles.Float;
            float x, y, z;
            if (!float.TryParse(xyz[0], s, c, out x) || !float.TryParse(xyz[1], s, c, out y) || !float.TryParse(xyz[2], s, c, out z)) return false;
            p = new Sims3.SimIFace.Vector3(x, y, z);
            return IsRealPoint(p);
        }

        // Interactions started by clicking the world keep the click in a public "Hit" field. Read by name, it lives on a generic base class.
        private static Sims3.SimIFace.Vector3 ClickedPoint(Sims3.Gameplay.Interactions.InteractionInstance interaction)
        {
            object hit = ReadField(interaction, "Hit");
            if (!(hit is Sims3.SimIFace.GameObjectHit)) return Sims3.SimIFace.Vector3.Invalid;
            return ((Sims3.SimIFace.GameObjectHit)hit).mPoint;
        }

        // Some definitions carry a choice, like which recipe the fridge cooks. This turns it into text, or "" if there is none.
        // The food menus come in many generic flavours (fridge, stove, grill...), so we read their public fields by name.
        private static string VariantKey(Sims3.Gameplay.Interactions.InteractionDefinition definition)
        {
            Sims3.Gameplay.Objects.FoodObjects.Recipe recipe = ReadField(definition, "ChosenRecipe") as Sims3.Gameplay.Objects.FoodObjects.Recipe;
            if (recipe == null || recipe.Key == null) return "";
            return recipe.Key + "~" + FieldNumber(definition, "Quantity") + "~" + FieldNumber(definition, "Destination")
                + "~" + FieldNumber(definition, "Repetition");
        }

        private static object ReadField(object owner, string name)
        {
            System.Reflection.FieldInfo field = owner.GetType().GetField(name);
            if (field == null) return null;
            return field.GetValue(owner);
        }

        private static string FieldNumber(object owner, string name)
        {
            object value = ReadField(owner, name);
            if (value == null) return "0";
            return Convert.ToInt32(value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // ---- Save transfer ----

        // A line from the server: HOLD|1/0, ASK|count|names|again, SAVE, LOAD|file, HOUSEHOLD|id|name|used=..., PLAYERS|...
        // New households: HHASK|player|lotId|funds|file|name and HHERR|player|why (host, from our bridge), HHFAIL|why (client).
        private static void HandleControl(string text)
        {
            string[] parts = text.Split(new char[] { '|' }, 2);
            string kind = parts[0];
            string rest = parts.Length > 1 ? parts[1] : "";
            if (kind == "HOLD")
            {
                if (rest == "1" && !sHold) { sHold = true; sSpeedBeforeHold = (int)sLastLiveSpeed; }
                else if (rest == "0" && sHold) EndHold();
            }
            else if (kind == "ASK") sJoinQuestion = rest;
            else if (kind == "SAVE") { sSavePending = true; sSaveTries = 0; sSaveRetryAt = DateTime.MinValue; }
            else if (kind == "LOAD" && (rest == "TS3CoOp_Session.sims3" || rest == "TS3CoOp_Resync.sims3")) sLoadFile = rest;   // only our own two folders
            else if (kind == "HOUSEHOLD") sHouseholdTodo = rest;
            else if (kind == "PLAYERS") { sPlayersText = rest; sPlayersChanged = true; }
            else if (kind == "HHASK")
            {
                sHouseholdOffer = rest;
                Sims3.SimIFace.CustomContent.ExportBin.RefreshExportBin();   // the bridge just put the file into the library: let the game look again
            }
            else if (kind == "HHERR") Mailbox.QueueAction("C|HHFAIL|" + rest);   // our bridge couldn't store the file: pass "player|why" on
            else if (kind == "HHFAIL") sNewHouseholdFailed = rest.Length > 0 ? rest : "no reason given";
            else if (kind == "END") EndSession(rest);   // from our bridge: the host left
        }

        // "END|text": the host left, the session is over. Stop syncing and leave the world exactly as it is: puppets stay where
        // they are, our clock is ours again, nothing waits for anyone. Our bridge closes after this. A world load starts fresh.
        private static void EndSession(string text)
        {
            sSessionOver = true;
            if (sHold) EndHold();
            StopFollowing();   // back to the speed we followed, if we were pausing or racing to catch up
            sReplayQueue.Clear();
            sReplayQueueTimes.Clear();
            sReplayedBySender.Clear();
            sJoinQuestion = null;
            sSavePending = false;
            sLoadFile = null;
            sHouseholdTodo = null;
            sHouseholdsBefore = null;
            sHouseholdOffer = null;
            sNewHouseholdFailed = null;
            sPlayersText = "";   // the others' map tags go away
            sPlayersChanged = true;
            RefreshPuppets();    // nobody is a puppet any more: everyone gets their own free will back right now
            Notify(text + "\nTS3Co-Op stopped syncing. Play on alone, or save and quit.");
        }

        // Stay paused. Not while the game owns the speed (CAS, build/buy, a dialog): our GameStates call would clear its lock.
        private static void EnforceHold()
        {
            if (Sims3.Gameplay.Gameflow.GameSpeedLocked || !GameStates.IsLiveState) return;
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != Sims3.SimIFace.Gameflow.GameSpeed.Pause)
                Sims3.Gameplay.Gameflow.SetGameSpeed(Sims3.SimIFace.Gameflow.GameSpeed.Pause, Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
        }

        // The hold is over. The clock goes back to its old speed, a follower simply follows the clock again.
        private static void EndHold()
        {
            sHold = false;
            bool clock = Mailbox.ReadInt(Mailbox.FollowSeqOffset) == 0;
            if (clock && sSpeedBeforeHold > 0 && !Sims3.Gameplay.Gameflow.GameSpeedLocked && GameStates.IsLiveState)
                Sims3.Gameplay.Gameflow.SetGameSpeed((Sims3.SimIFace.Gameflow.GameSpeed)sSpeedBeforeHold, Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
            sSpeedBeforeHold = -1;
            sLastFollowSeq = 0;   // apply the clock's next state at once
            sLastHostSpeed = -1;
        }

        // Every pump: start the job that's due, each in its own task so a dialog or a save never blocks the pump.
        private static void CheckSaveAndJoin()
        {
            if (sJoinQuestion != null && !sAskOpen) { sAskOpen = true; StartTask(new Sims3.UI.Function(AskJoin)); }
            if (sSavePending && !sSaveRunning && DateTime.Now >= sSaveRetryAt) { sSaveRunning = true; StartTask(new Sims3.UI.Function(SaveForJoin)); }
            if (sLoadFile != null) StartTask(new Sims3.UI.Function(LoadFreshSave));
            if (sHouseholdTodo != null && Sims3.UI.UIManager.GetModalWindow() == null) StartTask(new Sims3.UI.Function(SetUpHousehold));

            // New households, one dialog at a time and only in live mode: the host's question, the client's retry question,
            // and (twice a second is plenty) the client looking for the household it made in Edit Town.
            if (sNewHouseholdTaskOpen || Sims3.UI.UIManager.GetModalWindow() != null || !GameStates.IsLiveState) return;
            if (sHouseholdOffer != null) { sNewHouseholdTaskOpen = true; StartTask(new Sims3.UI.Function(AddOfferedHousehold)); }
            else if (sNewHouseholdFailed != null) { sNewHouseholdTaskOpen = true; StartTask(new Sims3.UI.Function(AskRetryHousehold)); }
            else if (sHouseholdsBefore != null && sPumpCount % 5 == 0) FindNewHousehold();
        }

        // Client: the player wants a household of their own. Remember which households exist now, then open Edit Town, where the
        // game's own "Create New Household" makes it. Once it's placed on a free lot and we're back in live mode, FindNewHousehold sees it.
        private static void StartNewHousehold()
        {
            sHouseholdsBefore = new System.Collections.Generic.Dictionary<ulong, bool>();
            foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
                if (h != null) sHouseholdsBefore[h.HouseholdId] = true;
            if (!OpenEditTownWithoutSaving()) { sHouseholdsBefore = null; return; }
            Notify("Edit Town: click Create New Household, make your Sims, and place them on a free lot. Back in live mode, "
                + "TS3Co-Op sends them to the host. Until then you share the current household.");
        }

        // Edit Town without "Save first?". The game's own Edit Town button (OptionsModel.EditTown) checks the three things below, then
        // GameStates.TransitionToEditTown -> InWorldState.GotoEditTown, which in live mode always asks PromptedSave() (Save and continue /
        // Continue / Cancel). "Continue" only calls InWorldState.GotoSubState(EditTown), so we call that directly. It's internal, so by
        // reflection; if that ever fails we fall back to the game's way, with its question. Our save is the host's anyway: never save here.
        // Returns false when Edit Town can't open now (the player was told why).
        private static bool OpenEditTownWithoutSaving()
        {
            if (!Sims3.UI.GameEntry.EditTownController.EditTownEnabled) { Notify("Edit Town isn't available right now."); return false; }
            Sims3.Gameplay.Core.Lot home = null;
            Sims3.Gameplay.Actors.Sim selected = Sims3.Gameplay.Core.PlumbBob.SelectedActor;
            if (selected != null && selected.Household != null) home = selected.Household.LotHome;
            string failReason = null;
            if (!Sims3.Gameplay.InWorldSubState.IsEditTownValid(home, ref failReason))
            {
                Notify("Edit Town can't open right now (" + (failReason == null ? "the game says no" : failReason) + "). Try again in a moment.");
                return false;
            }
            string tnsKey;
            if (Sims3.SimIFace.Gameflow.Singleton != null && Sims3.SimIFace.Gameflow.Singleton.IsSaveDisabled(out tnsKey))
            {
                Notify("Edit Town can't open right now: the game doesn't allow it here.");
                return false;
            }
            try
            {
                System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
                System.Reflection.FieldInfo quitting = typeof(GameStates).GetField("mQuitting", any | System.Reflection.BindingFlags.Static);
                if (quitting != null && (bool)quitting.GetValue(null)) return false;   // the game is closing
                System.Reflection.FieldInfo single = typeof(GameStates).GetField("sSingleton", any | System.Reflection.BindingFlags.Static);
                System.Reflection.FieldInfo inWorldField = typeof(GameStates).GetField("mInWorldState", any | System.Reflection.BindingFlags.Instance);
                System.Reflection.MethodInfo go = typeof(InWorldState).GetMethod("GotoSubState", any | System.Reflection.BindingFlags.Instance,
                    null, new Type[] { typeof(InWorldState.SubState) }, null);
                object states = single != null ? single.GetValue(null) : null;
                object inWorld = states != null && inWorldField != null ? inWorldField.GetValue(states) : null;
                if (inWorld != null && go != null)
                {
                    go.Invoke(inWorld, new object[] { InWorldState.SubState.EditTown });
                    return true;
                }
            }
            catch (Exception) { }
            GameStates.TransitionToEditTown();   // the game's way: it asks about saving. Pick "Continue" (don't save).
            Notify("TS3Co-Op couldn't skip the save question: pick Continue, not Save.");
            return true;
        }

        // Client: a household that wasn't there before, with a home and Sims, is the one the player made. Ask about it in a task.
        private static void FindNewHousehold()
        {
            foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
            {
                if (h == null || sHouseholdsBefore.ContainsKey(h.HouseholdId)) continue;
                if (h.LotHome == null || h.SimDescriptions.Count == 0) continue;   // still being made, or waiting in the bin without a lot
                sHouseholdsBefore = null;   // found it, stop looking
                sNewHousehold = h;
                sNewHouseholdTaskOpen = true;
                StartTask(new Sims3.UI.Function(SendNewHousehold));
                return;
            }
        }

        // Client: ask, then export the household to the game's library; the bridge sends the file to the host.
        private static void SendNewHousehold()
        {
            try
            {
                Sims3.Gameplay.CAS.Household h = sNewHousehold;
                if (h == null || h.LotHome == null) return;
                if (!TwoButtonDialog.Show("Send your new household " + h.Name + " (" + h.SimDescriptions.Count + " Sims) to the host? "
                    + "It moves in on the same lot there, and everyone gets a fresh save.", "Send", "Not now"))
                {
                    Notify(h.Name + " stays on your PC only, and goes away with the next fresh save.");
                    return;
                }
                string error = ExportAndSend(h);
                Notify(error == null ? "Sending " + h.Name + " to the host..." : "Couldn't send " + h.Name + ": " + error);
            }
            catch (Exception ex) { ShowError(ex); }
            finally { sNewHouseholdTaskOpen = false; }
        }

        // "C|NEWHH|lotId|funds|package|name" for our bridge. We send the funds too: the exported copy gets the lot's value added.
        // Returns null when it's on its way, otherwise why not.
        private static string ExportAndSend(Sims3.Gameplay.CAS.Household h)
        {
            int funds = h.FamilyFunds;
            ulong lotId = h.LotHome.LotId;
            string package = Sims3.Gameplay.Core.Bin.Singleton.ExportHousehold(h, false);   // the game's own "save to library"
            if (package == null || package.Length == 0) return "the game couldn't export it";
            string text = "C|NEWHH|" + lotId + "|" + funds + "|" + package + "|" + h.Name.Replace('|', ' ');
            if (text.Length > Mailbox.MaxActionText) return "the file name is too long: " + package;
            Mailbox.QueueAction(text);
            return null;
        }

        // Client: the host couldn't add it. Try again (the household is still here), or undo it with a fresh save from the host.
        private static void AskRetryHousehold()
        {
            try
            {
                string why = sNewHouseholdFailed;
                sNewHouseholdFailed = null;
                if (why == null) return;
                Sims3.Gameplay.CAS.Household h = sNewHousehold;
                if (h == null || h.LotHome == null || !Sims3.Gameplay.CAS.Household.sHouseholdList.Contains(h))
                {
                    Notify("The host couldn't add your household: " + why);
                    return;
                }
                if (TwoButtonDialog.Show("The host couldn't add " + h.Name + ": " + why, "Try again", "Undo it (fresh save)"))
                {
                    string error = ExportAndSend(h);
                    if (error != null) Notify("Couldn't send " + h.Name + ": " + error);
                }
                else Mailbox.QueueAction("C|RESYNC");   // the host's world replaces ours, so we match everyone again
            }
            catch (Exception ex) { ShowError(ex); }
            finally { sNewHouseholdTaskOpen = false; }
        }

        // Host: a player sent a household they made. Ask, then add it. Any failure goes back to them with the reason.
        private static void AddOfferedHousehold()
        {
            string offer = sHouseholdOffer;
            sHouseholdOffer = null;
            string player = null;
            try
            {
                if (offer == null) return;
                string[] p = offer.Split(new char[] { '|' }, 5);   // player|lotId|funds|file|name
                ulong lotId;
                int funds;
                if (p.Length < 5 || !ulong.TryParse(p[1], out lotId) || !int.TryParse(p[2], out funds)) return;   // never trust what comes in from outside
                player = p[0];
                Sims3.Gameplay.Core.Lot lot = Sims3.Gameplay.Core.LotManager.GetLot(lotId);
                string where = lot != null && lot.Name != null && lot.Name.Length > 0 ? " on " + lot.Name : "";
                string error = "the host said no";
                if (TwoButtonDialog.Show(player + " made a new household, " + p[4] + ". Move it in" + where
                    + " and send everyone a fresh save?", "Yes", "No"))
                    error = AddHousehold(lot, funds, p[3], player);
                if (error != null) Mailbox.QueueAction("C|HHFAIL|" + player + "|" + error);
            }
            catch (Exception ex)
            {
                if (player != null) Mailbox.QueueAction("C|HHFAIL|" + player + "|" + ex.GetType().Name);
                ShowError(ex);
            }
            finally { sNewHouseholdTaskOpen = false; }
        }

        // Host: import the file from the library, move the household in on the player's lot, and tell the server "C|HHDONE|player|id|name".
        // The server then saves and sends the fresh save; the player's mod switches to the household after loading it.
        // Returns null when it worked, otherwise why not.
        private static string AddHousehold(Sims3.Gameplay.Core.Lot lot, int funds, string file, string player)
        {
            if (lot == null || !lot.IsResidentialLot || lot.Household != null) return "that lot isn't free on the host";
            Sims3.SimIFace.CustomContent.ExportBin.RefreshExportBin();   // again: the bridge may have written the file after HHASK's refresh
            string[] infos = Sims3.SimIFace.CustomContent.ExportBin.GetPackageNames();
            string info = FindExportPackage(file, infos);
            if (info == null)
            {
                ImportLog("file " + file + " not in the library list. The list (" + (infos == null ? "null" : infos.Length.ToString()) + "): " + LibraryList(infos));
                return "the host's game can't see " + file + " in its library";
            }
            string package = LibraryName(info);   // the game's own name for it, e.g. "TS3CoOp_Testy.package"
            bool hasLot = LibraryHasLot(info);
            Sims3.Gameplay.Core.Bin bin = Sims3.Gameplay.Core.Bin.Singleton;
            int before = bin.Households.Count;
            bool imported = bin.ImportHouseholdFromExportBin(package);   // Bin -> DownloadContent.ImportHouseholdContentsFromExportBin(name)
            int after = bin.Households.Count;
            ImportLog("file " + file + " -> library name " + package + (hasLot ? " (with a lot)" : " (household only)")
                + ", ImportHouseholdFromExportBin=" + imported + ", bin households " + before + "->" + after);
            Sims3.Gameplay.Core.HouseholdContents contents = null;
            if (imported && after > before) contents = bin.Households[after - 1];   // the import adds it at the end
            else if (hasLot) contents = ImportWithLot(info);   // a household saved with its lot: the game's Edit Town way
            if (contents == null || contents.Household == null)
                return "the host's game couldn't read " + package + " (import " + imported + ", " + before + "->" + after + ")";

            Sims3.Gameplay.Actors.Sim hostSim = Sims3.Gameplay.Actors.Sim.ActiveActor;
            Sims3.SimIFace.Vector3 spot = lot.EntryPoint();   // by the front door; a lot without one: its middle
            if (!IsRealPoint(spot)) spot = lot.GetCenterPosition();
            bool placed = bin.PlaceHousehold(contents, lot, spot);
            // Placing selects one of the new Sims. The host keeps playing its own household.
            if (hostSim != null && !hostSim.HasBeenDestroyed) Sims3.Gameplay.Core.PlumbBob.ForceSelectActor(hostSim);
            Sims3.Gameplay.CAS.Household h = contents.Household;
            if (!placed || h == null) return "the host's game couldn't move them in";

            if (funds >= 0) h.SetFamilyFunds(funds);   // what the player had after buying the lot, not the export's padded amount
            bool deleted = Sims3.SimIFace.CustomContent.ExportBin.DeleteExportBinPackage(package);   // our copy in the library isn't needed any more
            ImportLog(h.Name + " moved in (" + h.SimDescriptions.Count + " Sims), library copy deleted=" + deleted);
            Mailbox.QueueAction("C|HHDONE|" + player + "|" + h.HouseholdId + "|" + h.Name.Replace('|', ' '));
            return null;
        }

        // ExportBin.GetPackageNames() doesn't return names: each entry is the game's info line for one library item (BinCommon.GetPackage
        // reads it). Sections split by \u0019: [0] "packageName\u001ddownloadType\u001dmodifiedHex", [1] the lot (a real lot when its first
        // field is longer than 1), [2] the household (contentId, export date, name, Sim count, ...). Only [0][0] is the package name,
        // which is what ImportHouseholdFromExportBin and DeleteExportBinPackage want (with ".package").
        private static string LibraryName(string info)
        {
            if (info == null) return "";
            int end = info.IndexOf('\u0019');
            string first = end >= 0 ? info.Substring(0, end) : info;
            end = first.IndexOf('\u001d');
            return end >= 0 ? first.Substring(0, end) : first;
        }

        private static bool LibraryHasLot(string info)
        {
            string[] sections = info.Split('\u0019');
            return sections.Length == 3 && sections[1].Split('\u001d')[0].Length > 1;
        }

        // "TS3CoOp_Testy.package", "C:\...\TS3CoOp_Testy.package" and "TS3CoOp_Testy" all give "ts3coop_testy".
        private static string LibraryStem(string name)
        {
            int slash = Math.Max(name.LastIndexOf('\\'), name.LastIndexOf('/'));
            if (slash >= 0) name = name.Substring(slash + 1);
            int dot = name.LastIndexOf('.');
            if (dot > 0) name = name.Substring(0, dot);
            return name.ToLower();
        }

        // The library entry for a file the bridge put into the library. The same name first, then a name that contains it. Null if not there.
        private static string FindExportPackage(string file, string[] infos)
        {
            string stem = LibraryStem(file);
            if (stem.Length == 0 || infos == null) return null;
            foreach (string info in infos)
                if (info != null && LibraryStem(LibraryName(info)) == stem) return info;
            foreach (string info in infos)
                if (info != null && LibraryStem(LibraryName(info)).IndexOf(stem) >= 0) return info;
            return null;
        }

        // The package names in the library, for the log (at most 12).
        private static string LibraryList(string[] infos)
        {
            if (infos == null || infos.Length == 0) return "(empty)";
            string list = "";
            for (int i = 0; i < infos.Length && i < 12; i++) list += (i > 0 ? ", " : "") + LibraryName(infos[i]);
            if (infos.Length > 12) list += ", ...";
            return list;
        }

        // A household saved together with its lot: what Edit Town's library does for it (BinCommon.GetPackage, then
        // ExportBinContents.Import). BinCommon is internal, so by reflection. Null when it didn't work.
        private static Sims3.Gameplay.Core.HouseholdContents ImportWithLot(string info)
        {
            try
            {
                Type common = typeof(Sims3.Gameplay.Core.Bin).Assembly.GetType("Sims3.Gameplay.BinCommon");
                System.Reflection.MethodInfo get = common == null ? null : common.GetMethod("GetPackage",
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                Sims3.Gameplay.ExportBinContents entry = get == null ? null : get.Invoke(null, new object[] { info }) as Sims3.Gameplay.ExportBinContents;
                if (entry == null) { ImportLog("lot import: the game couldn't read the library entry"); return null; }
                entry.Import(true);
                Sims3.Gameplay.Core.HouseholdContents contents = entry.HouseholdContents;
                ImportLog("lot import: type " + entry.Type + ", household " + (contents != null && contents.Household != null ? "read" : "not read"));
                return contents;
            }
            catch (Exception ex) { ImportLog("lot import failed: " + ex.GetType().Name + " " + ex.Message); return null; }
        }

        // Host: one step of adding a household, as a notification and as a line our bridge writes to its log ("To the server: HHLOG|...";
        // the server ignores HHLOG).
        private static void ImportLog(string text)
        {
            Notify("TS3Co-Op household import: " + text);
            string line = "C|HHLOG|" + text.Replace('|', '/').Replace('\n', ' ');
            if (line.Length > Mailbox.MaxActionText) line = line.Substring(0, Mailbox.MaxActionText);
            Mailbox.QueueAction(line);
        }

        private static void StartTask(Sims3.UI.Function function)
        {
            Simulator.AddObject(new Sims3.UI.OneShotFunctionTask(function, StopWatch.TickStyles.Milliseconds, 1f));
        }

        // Host: someone wants in. One player: Yes / No / Wait for more. Several, or asked again: Let them in now / Keep waiting / Refuse.
        private static void AskJoin()
        {
            try
            {
                string question = sJoinQuestion;
                sJoinQuestion = null;
                if (question == null) return;
                string[] p = question.Split('|');
                int count;
                if (p.Length < 3 || !int.TryParse(p[0], out count)) return;   // never trust what comes in from outside
                string answer;
                if (count == 1 && p[2] != "1")
                {
                    ThreeButtonDialog.ButtonPressed b = ThreeButtonDialog.Show(p[1] + " wants to join. The game saves, and everyone pauses until they're in.",
                        "Yes", "No", "Wait for more players");
                    answer = b == ThreeButtonDialog.ButtonPressed.FirstButton ? "yes" : b == ThreeButtonDialog.ButtonPressed.SecondButton ? "no" : "wait";
                }
                else
                {
                    ThreeButtonDialog.ButtonPressed b = ThreeButtonDialog.Show(count + " players waiting: " + p[1],
                        "Let them in now", "Keep waiting", "Refuse");
                    answer = b == ThreeButtonDialog.ButtonPressed.FirstButton ? "yes" : b == ThreeButtonDialog.ButtonPressed.SecondButton ? "wait" : "no";
                }
                Mailbox.QueueAction("C|JOIN|" + answer);
            }
            catch (Exception ex) { ShowError(ex); }
            finally { sAskOpen = false; }
        }

        // Host: save quietly under the current name, then tell the server which folder to send. Retries a few times if the game says "not now".
        private static void SaveForJoin()
        {
            string why = null;
            try
            {
                Sims3.UI.IOptionsModel options = Sims3.UI.Responder.Instance.OptionsModel;
                why = SaveBlocker(options);
                if (why == null)
                {
                    if (options.SaveName == null || options.SaveName.Length == 0) options.SaveName = GameStates.LoadFileName;
                    if (options.SaveGame(true, true, false))   // synchronous, under SaveName, no "save as" dialog
                    {
                        sSavePending = false;
                        Mailbox.QueueAction("C|SAVED|" + options.SaveName);
                        return;
                    }
                    why = "the game didn't save";
                }
            }
            catch (Exception ex) { why = ex.GetType().Name; }
            finally { sSaveRunning = false; }

            sSaveTries++;
            if (sSaveTries < kMaxSaveTries) { sSaveRetryAt = DateTime.Now.AddSeconds(5); return; }
            sSavePending = false;
            Mailbox.QueueAction("C|SAVEFAIL|" + why);
            Notify("Couldn't save for the other players: " + why);
        }

        // Why we can't save right now, or null if we can.
        private static string SaveBlocker(Sims3.UI.IOptionsModel options)
        {
            if (options == null) return "no options model";
            if (!GameStates.IsInWorld()) return "not in a world";
            if (GameStates.HasTravelData) return "on vacation";
            if (Sims3.SimIFace.Gameflow.SaveIsDisabled) return "saving is off right now";
            if (options.SaveGameInProgress) return "already saving";
            if (!GameStates.IsLiveState) return "not in live mode";
            if (Sims3.UI.UIManager.GetModalWindow() != null) return "a dialog is open";
            if (Sims3.UI.ScreenGrabController.InProgress) return "taking a picture";
            if (!options.CanSaveGame()) return "the game says not now";
            return null;
        }

        // Client: load the fresh save in game, like the game's own "reload this world" does. If the game doesn't know the folder yet,
        // tell the player to load it from the main menu (the others stay paused until it's loaded, at most 5 minutes).
        private static void LoadFreshSave()
        {
            string file = sLoadFile;
            sLoadFile = null;
            if (file == null) return;
            try
            {
                Sims3.UI.GameEntry.SaveGameMetadata info = new Sims3.UI.GameEntry.SaveGameMetadata();
                info.mSaveFile = file;
                if (!Sims3.UI.Responder.Instance.MainMenuModel.GetSaveFileDetails(ref info))
                {
                    Notify("A fresh save from the host is ready. Save nothing, quit to the main menu and load " + file + ".");
                    return;
                }
                Sims3.UI.Responder.Instance.OptionsModel.SaveName = file;   // so a later save goes into this folder, not the old one
                GameStates.TransitionToGameStateReloadWorld(file, info, InWorldState.SubState.LiveMode, true);
            }
            catch (Exception ex)
            {
                Notify("Couldn't load the fresh save. Quit to the main menu and load " + file + ".");
                ShowError(ex);
            }
        }

        // Tells the server which household we have active (only when it changes), so nobody else can pick it.
        private static void ReportActiveHousehold()
        {
            Sims3.Gameplay.CAS.Household active = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            ulong id = active != null ? active.HouseholdId : 0;
            if (id == 0 || id == sReportedHousehold) return;
            sReportedHousehold = id;
            Mailbox.QueueAction("C|ACTIVE|" + id);
        }

        // Client: make our own household the active one, so the host's Sims become puppets here.
        // "id|name|used=...": switch to it. "||used=...": ask once, in game, without the taken ones, and claim it. The server answers
        // with "id|name" when the claim is OK (and we switch then), or with "||used=..." again when someone else has it.
        // The list ends with "Create a new household", which starts StartNewHousehold instead of a claim.
        private static void SetUpHousehold()
        {
            string todo = sHouseholdTodo;
            sHouseholdTodo = null;
            if (todo == null) return;
            try
            {
                string[] p = todo.Split(new char[] { '|' }, 3);
                string used = p.Length > 2 && p[2].StartsWith("used=", StringComparison.Ordinal) ? "," + p[2].Substring(5) + "," : ",";
                Sims3.Gameplay.CAS.Household active = Sims3.Gameplay.CAS.Household.ActiveHousehold;
                if (p[0].Length > 0)
                {
                    ulong id;
                    string name = p.Length > 1 ? p[1] : p[0];
                    if (!ulong.TryParse(p[0], out id)) return;   // never trust what comes in from outside
                    Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.Find(id);
                    if (mine == active) return;
                    if (mine == null || !MakeActive(mine))
                        Notify("Couldn't switch to your household " + name + ". Use Edit Town > Change Active Household to pick it.");
                    return;
                }

                // Every household with a home and a Sim in the world that nobody else plays.
                System.Collections.Generic.Dictionary<string, object> entries = new System.Collections.Generic.Dictionary<string, object>();
                foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
                {
                    if (h == null || h.LotHome == null || FirstSelectableSim(h) == null) continue;
                    if (used.IndexOf("," + h.HouseholdId + ",") >= 0) continue;   // someone else plays it
                    string label = h == active ? "Current: " + h.Name : h.Name;
                    if (entries.ContainsKey(label)) label += " (" + h.HouseholdId + ")";
                    entries[label] = h.HouseholdId;
                }
                entries["+ Create a new household"] = (ulong)0;   // 0 is never a real household Id
                object picked = Sims3.UI.ComboSelectionDialog.Show("Which household do you want play?", entries, null);
                if (picked == null) { Notify("No household picked, you play the current one for now."); return; }
                if ((ulong)picked == 0) { StartNewHousehold(); return; }
                Sims3.Gameplay.CAS.Household chosen = Sims3.Gameplay.CAS.Household.Find((ulong)picked);
                if (chosen == null) return;
                Mailbox.QueueAction("C|CLAIM|" + chosen.HouseholdId + "|" + chosen.Name.Replace('|', ' '));   // we switch once the server says OK
            }
            catch (Exception ex) { ShowError(ex); }
        }

        // The same call as the game's "select this Sim" cheat: selecting a Sim of another household makes that household the active one.
        private static bool MakeActive(Sims3.Gameplay.CAS.Household household)
        {
            Sims3.Gameplay.Actors.Sim sim = FirstSelectableSim(household);
            return sim != null && Sims3.Gameplay.Core.PlumbBob.ForceSelectActor(sim);
        }

        private static Sims3.Gameplay.Actors.Sim FirstSelectableSim(Sims3.Gameplay.CAS.Household household)
        {
            foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
                if (sd.CreatedSim != null && !sd.IsNeverSelectable) return sd.CreatedSim;
            return null;
        }

        private static void Notify(string text)
        {
            StyledNotification.Show(new StyledNotification.Format(text, StyledNotification.NotificationStyle.kSystemMessage));
        }

        // Did the other player's bridge leave us something? We take it right away (so the bridge can send the next one).
        // Server lines (C|) and cancels (AC|) are handled at once. Interactions wait in line and replay only while our clock is in step.
        private static void CheckIncomingActions()
        {
            try
            {
                // Like chat: only in live mode. We don't take it yet, so it waits in the mailbox until we're back.
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;

                string text = Mailbox.TryReadAction();
                if (text != null && text.StartsWith("C|", StringComparison.Ordinal))
                {
                    HandleControl(text.Substring(2));   // from the server, not an interaction: handle it, never replay it
                    text = null;
                }
                if (text != null && text.StartsWith("P|", StringComparison.Ordinal))
                {
                    if (!sSessionOver) CheckPositions(text);   // never waits in line: an old position is worth nothing
                    text = null;
                }
                if (text != null && text.StartsWith("AC|", StringComparison.Ordinal))
                {
                    CancelReplay(text);   // a cancel never waits for the clock: the sooner the puppet stops, the better
                    text = null;
                }
                if (text != null)
                {
                    if (sReplayQueue.Count >= 32) { sReplayQueue.RemoveAt(0); sReplayQueueTimes.RemoveAt(0); }   // never let it grow without end
                    sReplayQueue.Add(text);
                    sReplayQueueTimes.Add(DateTime.Now);
                }

                // Drop what waited too long: the other Sim has moved on, so replaying it now would only cause confusion.
                while (sReplayQueue.Count > 0 && (DateTime.Now - sReplayQueueTimes[0]).TotalSeconds > kMaxReplayWaitSeconds)
                {
                    ShowReplayProblem("waited too long, our clock was off", sReplayQueue[0]);
                    sReplayQueue.RemoveAt(0);
                    sReplayQueueTimes.RemoveAt(0);
                }

                if (sReplayQueue.Count == 0 || !ReplaySafeNow()) return;
                string next = sReplayQueue[0];
                sReplayQueue.RemoveAt(0);
                sReplayQueueTimes.RemoveAt(0);
                ReplayInteraction(next);   // one per pump, so a burst doesn't all start in the same frame
            }
            catch (Exception ex)
            {
                ShowError(ex);   // our own catch, so a bad message can't stop the pump
            }
        }

        // "AC|actor|sender's interaction Id": the other player cancelled it. Still waiting in our line: drop it there.
        // Already queued on the puppet: cancel it there, the same call as the player clicking it away.
        private static void CancelReplay(string text)
        {
            string[] p = text.Split('|');
            ulong actorId;
            if (p.Length != 3 || !ulong.TryParse(p[1], out actorId)) return;   // never trust what comes in from outside
            string key = p[1] + ":" + p[2];

            for (int i = 0; i < sReplayQueue.Count; i++)
            {
                string[] q = sReplayQueue[i].Split('|');
                if (q.Length >= 8 && q[1] + ":" + q[7] == key)   // A3 has 8 parts, A4 has 9; the Id is part 7 in both
                {
                    sReplayQueue.RemoveAt(i);
                    sReplayQueueTimes.RemoveAt(i);
                    return;
                }
            }

            Sims3.Gameplay.Interactions.InteractionInstance replay;
            if (!sReplayedBySender.TryGetValue(key, out replay)) return;   // already finished, or never replayed
            sReplayedBySender.Remove(key);
            Sims3.Gameplay.Actors.Sim actor = FindSim(actorId);
            if (actor == null || actor.InteractionQueue == null || !actor.InteractionQueue.HasInteraction(replay)) return;
            actor.InteractionQueue.CancelInteraction(replay.Id);
        }

        // Replays only start while our clock matches the host's (or the host is away and we just run).
        // The host follows nobody, so it may always replay.
        private static bool ReplaySafeNow()
        {
            if (Mailbox.ReadInt(Mailbox.FollowSeqOffset) == 0) return true;
            return sSyncMode == Mailbox.SyncInStep || sSyncMode == Mailbox.SyncHostAway;
        }

        private static void ReplayInteraction(string text)
        {
            // Never trust what comes in from outside: check the shape before using any of it.
            // A2 = 7 parts, A3 = A2 plus the sender's interaction Id, A4 = A3 plus a point ("x;y;z" or "").
            string[] parts = text.Split('|');
            bool a4 = parts.Length == 9 && parts[0] == "A4";
            bool a3 = a4 || (parts.Length == 8 && parts[0] == "A3");
            if (!a3 && (parts.Length != 7 || parts[0] != "A2")) { ShowReplayProblem("unknown message", text); return; }
            string senderKey = a3 ? parts[1] + ":" + parts[7] : null;

            ulong actorId;
            ulong targetId;
            if (!ulong.TryParse(parts[1], out actorId) || !ulong.TryParse(parts[3], out targetId))
            {
                ShowReplayProblem("bad ID", text);
                return;
            }
            string kind = parts[2];
            string how = parts[4];
            string definitionName = parts[5];
            string variant = parts[6];
            Sims3.SimIFace.Vector3 point = Sims3.SimIFace.Vector3.Invalid;
            bool hasPoint = a4 && parts[8].Length > 0;
            if (hasPoint && !ParsePoint(parts[8], out point)) { ShowReplayProblem("bad point", text); return; }

            // The actor is the other player's Sim, so on our PC it's a puppet.
            Sims3.Gameplay.Actors.Sim actor = FindSim(actorId);
            if (actor == null) { ShowReplayProblem("Sim isn't in our world right now", text); return; }

            Sims3.Gameplay.Interfaces.IGameObject target;
            if (kind == "s")
            {
                target = FindSim(targetId);
                if (target == null) { ShowReplayProblem("Sim isn't in our world right now", text); return; }
            }
            else if (kind == "o")
            {
                target = FindObject(targetId);
                if (target == null) { ShowReplayProblem("object not found", text); return; }
            }
            else if (kind == "t")
            {
                target = Sims3.Gameplay.Core.Terrain.Singleton;
                if (target == null || !hasPoint) { ShowReplayProblem("no ground or no point", text); return; }
            }
            else if (kind == "l")
            {
                target = Sims3.Gameplay.Core.LotManager.GetLot(targetId);
                if (target == null) { ShowReplayProblem("lot not found", text); return; }
            }
            else
            {
                ShowReplayProblem("unknown target kind", text);
                return;
            }

            // An interaction that opens CAS or a shopping screen would pull us into that screen too. Walk over instead.
            if (OpensMode(definitionName))
            {
                WalkInstead(actor, target);
                return;
            }

            Sims3.Gameplay.Interactions.InteractionDefinition definition;
            if (variant.Length > 0 && definitionName == typeof(Sims3.Gameplay.Socializing.SocialInteractionA.Definition).FullName)
                // The same way the game itself makes a social from code, e.g. "Chat" at the door.
                definition = new Sims3.Gameplay.Socializing.SocialInteractionA.Definition(variant, new string[0], null, false);
            else if (kind == "t" && (definitionName == kGoHereSameLot || definitionName == kGoHereOtherLot))
                // Same-lot or other-lot depends on where OUR puppet stands, which may differ from the sender's Sim. Let the game pick.
                definition = Sims3.Gameplay.Core.Terrain.GoHere.GetSingleton(actor, point);
            else
            {
                definition = FindDefinition(actor, target, definitionName, variant);
                if (definition == null && (kind == "t" || kind == "l") && variant.Length == 0)
                    definition = FindStaticDefinition(definitionName);   // ground menus depend on the click, so ask the type itself
            }
            if (definition == null) { ShowReplayProblem("no matching interaction", text); return; }

            // The game pushed this on the other PC ("2"); ours may well have pushed the same on the puppet already. Don't double it.
            if (how == "2" && actor.InteractionQueue.HasInteractionOfType(definition))
            {
                ShowReplayProblem("the puppet already has this one", text);
                return;
            }

            // Exactly what a click does: user-directed priority, not autonomous, cancellable by the player, plus the clicked point
            // when there is one (Go Here reads its destination from it).
            Sims3.SimIFace.GameObjectHit hit = hasPoint
                ? Sims3.Gameplay.Interactions.InteractionInstance.CreateFakeGameObjectHit(point)
                : Sims3.SimIFace.GameObjectHit.NoHit;
            // The game calls "on failure" whenever it ends without finishing: a failed route, bumped, or cancelled. A cancel from the
            // other player first removes it from sReplayedBySender, so only the unexpected endings show a popup.
            bool[] queued = new bool[1];
            Sims3.Gameplay.Autonomy.IopWithCallbacks pair = new Sims3.Gameplay.Autonomy.IopWithCallbacks(definition, target, null, null,
                delegate(Sims3.Gameplay.Actors.Sim s, float x)
                {
                    if (queued[0] && (senderKey == null || sReplayedBySender.ContainsKey(senderKey)))
                        ShowReplayProblem("the puppet stopped before finishing (no route, or the game ended it)", text);
                });
            Sims3.Gameplay.Interactions.InteractionInstanceParameters parameters = new Sims3.Gameplay.Interactions.InteractionInstanceParameters(
                pair, actor, new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected),
                false, true, hit);
            Sims3.Gameplay.Interactions.InteractionInstance instance = definition.CreateInstanceFromParameters(ref parameters);
            if (instance == null) { ShowReplayProblem("couldn't create it", text); return; }

            sReplayedGroups[instance.GroupId] = true;   // before Add, so CheckSimInteraction never sends it back
            if (!actor.InteractionQueue.Add(instance))
            {
                sReplayedGroups.Remove(instance.GroupId);
                ShowReplayProblem("the game refused it (its test failed)", text);
            }
            else
            {
                queued[0] = true;
                sReplayStartedAt = DateTime.Now;   // no speed corrections for a second while it starts
                if (senderKey != null)
                {
                    if (sReplayedBySender.Count > 128) sReplayedBySender.Clear();   // old ones are long finished; never let it grow without end
                    sReplayedBySender[senderKey] = instance;   // so a cancel from the other player finds it
                }
            }
        }

        // ---- Position sync ----

        // Owner side, every 3 seconds: where each of our Sims stands. "P|simId:x;y;z:m|simId:x;y;z:m..." with m = 1 while it walks
        // or drives (then the other side never corrects it: it's on its way), 0 when it stands, sits or does something in place.
        // About 45 characters per Sim, so 4 fit in one line; a bigger household simply takes two lines.
        private static void SendPositions()
        {
            if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;
            if (Mailbox.PendingCount >= 4) return;   // the bridge is behind (or not running): positions wait, actions go first
            Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            if (household == null) return;
            string line = "P";
            foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
            {
                Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                if (sim == null || sim.HasBeenDestroyed || !sim.InWorld) continue;
                // At work, school or a shop the game hides the Sim inside the building: that position means nothing.
                if (sim.Posture is Sims3.Gameplay.ActorSystems.InRabbitHolePosture) continue;
                string entry = "|" + sd.SimDescriptionId + ":" + PointText(sim.Position) + ":" + (sim.IsRouting ? "1" : "0");
                if (line.Length + entry.Length > Mailbox.MaxActionText)
                {
                    Mailbox.QueueAction(line);
                    line = "P";
                }
                line += entry;
            }
            if (line.Length > 1) Mailbox.QueueAction(line);
        }

        // Puppet side: a "P|..." line from the other player. Each puppet in it gets checked. Never while our clock is being corrected
        // or a save transfer holds everyone, and not in the first 3 seconds after a replay started (it's about to walk somewhere).
        private static void CheckPositions(string text)
        {
            if (sHold || !ReplaySafeNow()) return;
            if ((DateTime.Now - sReplayStartedAt).TotalSeconds < 3.0) return;
            string[] entries = text.Split('|');
            for (int i = 1; i < entries.Length; i++)
            {
                string[] p = entries[i].Split(':');
                ulong simId;
                Sims3.SimIFace.Vector3 spot;
                if (p.Length != 3 || !ulong.TryParse(p[0], out simId) || !ParsePoint(p[1], out spot)) continue;   // never trust what comes in from outside
                CheckPuppetPosition(simId, spot, p[2] == "1");
            }
        }

        // One puppet. Only when it stands idle (nothing queued, not walking, no replay waiting for it) more than kDriftMeters from where
        // its owner's Sim stands still, twice in a row: walk it back, or teleport when it's far, on another lot, or walking didn't work.
        // A busy puppet is never touched: whatever replay it runs will take it where the owner's Sim went.
        private static void CheckPuppetPosition(ulong simId, Sims3.SimIFace.Vector3 spot, bool ownerMoving)
        {
            if (!sPuppets.ContainsKey(simId)) return;   // only puppets: never a Sim we play ourselves
            Sims3.Gameplay.Actors.Sim puppet = FindSim(simId);
            if (puppet == null || !puppet.InWorld || puppet.InteractionQueue == null) return;

            bool busy = ownerMoving || puppet.IsRouting || puppet.InteractionQueue.Count > 0 || ReplayWaiting(simId)
                || puppet.Posture is Sims3.Gameplay.ActorSystems.InRabbitHolePosture;
            float drift = (puppet.Position - spot).Length();
            if (busy || drift <= kDriftMeters)
            {
                sDriftStrikes[simId] = 0;
                if (!busy) sWalksTried[simId] = 0;   // it's where it should be: start fresh
                return;
            }

            // Seen in the wrong place. Once could be the moment before it starts walking; twice, 2+ seconds apart, it really is wrong.
            DateTime now = DateTime.Now;
            DateTime seen;
            if (sDriftSeenAt.TryGetValue(simId, out seen) && (now - seen).TotalSeconds < kStrikeSeconds) return;
            sDriftSeenAt[simId] = now;
            int strikes;
            sDriftStrikes.TryGetValue(simId, out strikes);
            strikes++;
            sDriftStrikes[simId] = strikes;
            if (strikes < 2) return;
            DateTime lastFix;
            if (sLastFixAt.TryGetValue(simId, out lastFix) && (now - lastFix).TotalSeconds < kFixWaitSeconds) return;

            sLastFixAt[simId] = now;
            sDriftStrikes[simId] = 0;
            int walks;
            sWalksTried.TryGetValue(simId, out walks);
            bool otherLot = Sims3.Gameplay.Core.LotManager.GetLotAtPoint(spot) != puppet.LotCurrent;
            bool teleport = drift > kSnapMeters || walks >= kWalkTries || (otherLot && drift > kOtherLotWalkMeters);
            string done;
            if (teleport) done = TeleportPuppet(puppet, spot);
            else
            {
                sWalksTried[simId] = walks + 1;
                done = WalkPuppet(puppet, spot);
            }
            if (kShowDriftPopups)
                Notify("TS3Co-Op: " + puppet.SimDescription.FullName + " was " + drift.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                    + " m off" + (otherLot ? " (another lot)" : "") + ": " + done);
        }

        // Is an interaction for this Sim still waiting in our replay line? "A4|actor|..." (A2 and A3 alike).
        private static bool ReplayWaiting(ulong simId)
        {
            string actor = "|" + simId + "|";
            foreach (string line in sReplayQueue)
                if (line.IndexOf(actor, StringComparison.Ordinal) == 2) return true;
            return false;
        }

        // Go Here, like a click on the ground, picked for where OUR puppet stands (same lot or other lot).
        private static string WalkPuppet(Sims3.Gameplay.Actors.Sim puppet, Sims3.SimIFace.Vector3 spot)
        {
            Sims3.Gameplay.Interactions.InteractionInstance walk = MakeGroundInteraction(Sims3.Gameplay.Core.Terrain.GoHere.GetSingleton(puppet, spot), puppet, spot);
            if (walk != null && puppet.InteractionQueue.Add(walk)) return "walking back";
            if (walk != null) sReplayedGroups.Remove(walk.GroupId);
            return TeleportPuppet(puppet, spot);   // the game won't even try the walk: teleport right away
        }

        // The game's own "Teleport Me Here" (no sparkles, the Sim fades out and in). If the game ever refuses it,
        // set the puppet down there directly: it stands idle, so nothing is interrupted.
        private static string TeleportPuppet(Sims3.Gameplay.Actors.Sim puppet, Sims3.SimIFace.Vector3 spot)
        {
            Sims3.Gameplay.Interactions.InteractionInstance teleport = MakeGroundInteraction(new Sims3.Gameplay.Core.Terrain.TeleportMeHere.Definition(false), puppet, spot);
            if (teleport != null && puppet.InteractionQueue.Add(teleport)) return "teleported";
            if (teleport != null) sReplayedGroups.Remove(teleport.GroupId);
            puppet.SetPosition(spot);
            return "set down there";
        }

        // A ground interaction at a point, built like a click. Low priority (below a click), so any replay that comes in replaces it
        // right away: a correction never stands in the way of the real action. Marked as ours, so it's never sent anywhere.
        private static Sims3.Gameplay.Interactions.InteractionInstance MakeGroundInteraction(Sims3.Gameplay.Interactions.InteractionDefinition definition,
            Sims3.Gameplay.Actors.Sim actor, Sims3.SimIFace.Vector3 spot)
        {
            Sims3.Gameplay.Core.Terrain ground = Sims3.Gameplay.Core.Terrain.Singleton;
            if (definition == null || ground == null) return null;
            Sims3.Gameplay.Autonomy.IopWithCallbacks pair = new Sims3.Gameplay.Autonomy.IopWithCallbacks(definition, ground, null, null, null);
            Sims3.Gameplay.Interactions.InteractionInstanceParameters parameters = new Sims3.Gameplay.Interactions.InteractionInstanceParameters(
                pair, actor, new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.NonCriticalNPCBehavior),
                false, true, Sims3.Gameplay.Interactions.InteractionInstance.CreateFakeGameObjectHit(spot));
            Sims3.Gameplay.Interactions.InteractionInstance instance = definition.CreateInstanceFromParameters(ref parameters);
            if (instance != null) sReplayedGroups[instance.GroupId] = true;
            return instance;
        }

        // The two plain Go Here definitions. OtherLotDefinition is private, so it's named by text.
        private static readonly string kGoHereSameLot = typeof(Sims3.Gameplay.Core.Terrain.GoHere.SameLotDefinition).FullName;
        private const string kGoHereOtherLot = "Sims3.Gameplay.Core.Terrain+GoHere+OtherLotDefinition";

        // Finds a definition by its type name through the static fields of the class around it, where the game keeps its
        // "Singleton"s (Terrain+GoHere+ScubaDefinition -> Terrain+GoHere.ScubaSingleton). Null if there's no such field, or several.
        private static Sims3.Gameplay.Interactions.InteractionDefinition FindStaticDefinition(string definitionName)
        {
            int plus = definitionName.LastIndexOf('+');
            if (plus <= 0) return null;
            string outerName = definitionName.Substring(0, plus);
            Sims3.Gameplay.Interactions.InteractionDefinition found = null;
            foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type outer = assembly.GetType(outerName, false);
                if (outer == null) continue;
                foreach (System.Reflection.FieldInfo field in outer.GetFields(System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                {
                    if (!typeof(Sims3.Gameplay.Interactions.InteractionDefinition).IsAssignableFrom(field.FieldType)) continue;
                    Sims3.Gameplay.Interactions.InteractionDefinition d = field.GetValue(null) as Sims3.Gameplay.Interactions.InteractionDefinition;
                    if (d == null || d.GetType().FullName != definitionName) continue;
                    if (found != null && found != d) return null;   // two different singletons of one type: can't tell which
                    found = d;
                }
            }
            return found;
        }

        // True for interactions that open CAS or a shopping screen (see kModeOpeners).
        private static bool OpensMode(string definitionName)
        {
            foreach (string part in kModeOpeners)
            {
                if (definitionName.IndexOf(part) >= 0) return true;
            }
            return false;
        }

        // Instead of a screen-opening interaction: the puppet walks up to the object, so it doesn't stand around idle
        // while the other player is really at the mirror or dresser. Plan Outfit from the Sim's own menu has no object, so nothing happens.
        private static void WalkInstead(Sims3.Gameplay.Actors.Sim actor, Sims3.Gameplay.Interfaces.IGameObject target)
        {
            Sims3.Gameplay.Abstracts.GameObject obj = target as Sims3.Gameplay.Abstracts.GameObject;
            if (obj == null || target is Sims3.Gameplay.Actors.Sim) return;
            Sims3.Gameplay.Interactions.InteractionInstance walk = WalkToObject.Singleton.CreateInstance(obj, actor,
                new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected),
                false, true);
            if (walk == null) return;
            sReplayedGroups[walk.GroupId] = true;   // so it's never sent back to the other player
            if (actor.InteractionQueue.Add(walk)) sReplayStartedAt = DateTime.Now;
            else sReplayedGroups.Remove(walk.GroupId);
        }

        // Our own tiny interaction: walk to within a couple of metres of an object, then stop.
        public sealed class WalkToObject : Sims3.Gameplay.Interactions.Interaction<Sims3.Gameplay.Actors.Sim, Sims3.Gameplay.Abstracts.GameObject>
        {
            public static readonly Sims3.Gameplay.Interactions.InteractionDefinition Singleton = new Definition();

            protected override bool Run()
            {
                return Actor.RouteToObjectRadialRange(Target, 1f, 2.5f);
            }

            // DoesntRequireTuning: we have no tuning XML for it, and the game would complain without this.
            [Sims3.Gameplay.Autonomy.DoesntRequireTuning]
            public sealed class Definition : Sims3.Gameplay.Interactions.InteractionDefinition<Sims3.Gameplay.Actors.Sim, Sims3.Gameplay.Abstracts.GameObject, WalkToObject>
            {
                protected override string GetInteractionName(Sims3.Gameplay.Actors.Sim actor, Sims3.Gameplay.Abstracts.GameObject target,
                    Sims3.Gameplay.Autonomy.InteractionObjectPair interaction)
                {
                    return "Walk over";
                }

                protected override bool Test(Sims3.Gameplay.Actors.Sim actor, Sims3.Gameplay.Abstracts.GameObject target, bool isAutonomous,
                    ref Sims3.SimIFace.GreyedOutTooltipCallback greyedOutTooltipCallback)
                {
                    return true;
                }
            }
        }

        // ---- Map tags: the other players' homes and Sims, labelled with the player's name ----

        // One of the game's own map tag icons (we only pick the type), with our own hover text.
        public class PlayerMapTag : Sims3.Gameplay.MapTags.MapTag
        {
            private string mText;

            public PlayerMapTag(Sims3.Gameplay.Abstracts.GameObject target, Sims3.Gameplay.Actors.Sim owner, Sims3.UI.MapTagType type, string text)
                : base(target, owner)
            {
                mType = type;
                mText = text;
            }

            public string Text { get { return mText; } }
            public override string HoverText { get { return mText; } }
            public override string HouseholdName { get { return mText; } }
        }

        // Puts our tags on every other player's home lot (the house icon) and Sims (the Sim icon) in the map of the Sim we control.
        // The game keeps one tag per object, so ours replaces the game's own there. When a player is gone, we let the game rebuild its tags.
        private static void RefreshPlayerTags()
        {
            sPlayersChanged = false;
            try
            {
                Sims3.Gameplay.MapTags.MapTagManager manager = Sims3.Gameplay.MapTags.MapTagManager.ActiveMapTagManager;
                if (manager == null || sPlayersText == null) return;
                Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.ActiveHousehold;

                // What should carry a tag: object id -> (object, icon, text).
                System.Collections.Generic.Dictionary<ulong, PlayerMapTag> wanted = new System.Collections.Generic.Dictionary<ulong, PlayerMapTag>();
                foreach (string entry in sPlayersText.Split(','))
                {
                    int eq = entry.LastIndexOf('=');
                    ulong id;
                    if (eq <= 0 || !ulong.TryParse(entry.Substring(eq + 1), out id)) continue;   // never trust what comes in from outside
                    string player = entry.Substring(0, eq);
                    Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.Find(id);
                    if (household == null || household == mine) continue;   // our own home and Sims keep the game's own tags
                    if (household.LotHome != null)
                        wanted[household.LotHome.ObjectId.Value] = new PlayerMapTag(household.LotHome, manager.Actor,
                            Sims3.UI.MapTagType.NeighborLot, player + "'s home (" + household.Name + ")");
                    foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
                        if (sd.CreatedSim != null && !sd.CreatedSim.HasBeenDestroyed)
                            wanted[sd.CreatedSim.ObjectId.Value] = new PlayerMapTag(sd.CreatedSim, manager.Actor,
                                Sims3.UI.MapTagType.NPCSim, player + ": " + sd.FullName);
                }

                // A tag of ours that isn't wanted anymore (player left, Sim gone): rebuild the game's own tags, then add ours again.
                bool stale = false;
                foreach (Sims3.Gameplay.MapTags.MapTag tag in sPlayerTags)
                    if (tag.Target == null || !wanted.ContainsKey(tag.Target.ObjectId.Value)) stale = true;
                if (stale) manager.Reset();
                sPlayerTags.Clear();

                foreach (PlayerMapTag tag in wanted.Values)
                {
                    PlayerMapTag existing = manager.GetTag(tag.Target.ObjectId) as PlayerMapTag;
                    if (existing != null && existing.Text == tag.Text) { sPlayerTags.Add(existing); continue; }   // already there
                    manager.RemoveTag(tag.Target.ObjectId);   // the game's own tag on it, if any (one tag per object)
                    sPlayerTags.Add(manager.AddTag(tag));
                }
            }
            catch (Exception ex) { ShowError(ex); }
        }

        // ---- Puppets: no free will of their own ----

        // Every Sim of another player's household (from the PLAYERS list) that isn't in our own active household is a puppet.
        // Its free will goes off; everyone else keeps theirs. Runs every second and whenever the list changes, so a world load, a
        // household switch, a Sim that was reset, a player who left and the session ending all sort themselves out here.
        private static void RefreshPuppets()
        {
            if (!sPuppetsHealed)
            {
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;   // wait until the Sims are really there
                sPuppetsHealed = true;
                HealPuppetMarks();
            }

            // Who should be a puppet right now. Nobody once the session is over, or before the server told us who plays what.
            System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Actors.Sim> wanted =
                new System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Actors.Sim>();
            Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            if (!sSessionOver && sPlayersText != null && mine != null)
            {
                foreach (string entry in sPlayersText.Split(','))
                {
                    int eq = entry.LastIndexOf('=');
                    ulong id;
                    if (eq <= 0 || !ulong.TryParse(entry.Substring(eq + 1), out id)) continue;   // never trust what comes in from outside
                    Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.Find(id);
                    if (household == null || household == mine) continue;   // never our own Sims
                    foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
                    {
                        Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                        if (sim != null && !sim.HasBeenDestroyed && sim.Autonomy != null) wanted[sd.SimDescriptionId] = sim;
                    }
                }
            }

            // Free will back on for Sims that aren't puppets any more, or that got a new Autonomy (reset): that one starts clean.
            System.Collections.Generic.List<ulong> release = new System.Collections.Generic.List<ulong>();
            foreach (System.Collections.Generic.KeyValuePair<ulong, Sims3.Gameplay.Autonomy.Autonomy> pair in sPuppets)
            {
                Sims3.Gameplay.Actors.Sim sim;
                if (!wanted.TryGetValue(pair.Key, out sim) || sim.Autonomy != pair.Value) release.Add(pair.Key);
            }
            foreach (ulong id in release)
            {
                SetPuppetMark(sPuppets[id], false);
                sPuppets.Remove(id);
            }

            // Free will off for new puppets, and stop whatever it had already started (our replays are never autonomous, so they stay).
            foreach (System.Collections.Generic.KeyValuePair<ulong, Sims3.Gameplay.Actors.Sim> pair in wanted)
            {
                if (sPuppets.ContainsKey(pair.Key)) continue;
                Sims3.Gameplay.Actors.Sim sim = pair.Value;
                SetPuppetMark(sim.Autonomy, true);
                sPuppets[pair.Key] = sim.Autonomy;
                if (sim.InteractionQueue != null) sim.InteractionQueue.CancelAutonomousInteractions();
            }
        }

        // Our mark on the game's own counter: kPuppetMark at once. The game's check is simply "counter above 0".
        private static void SetPuppetMark(Sims3.Gameplay.Autonomy.Autonomy autonomy, bool on)
        {
            if (autonomy == null) return;
            for (int i = 0; i < kPuppetMark; i++)
            {
                if (on) autonomy.IncrementAutonomyDisabled();
                else autonomy.DecrementAutonomyDisabled();
            }
        }

        // Right after a world load nobody is our puppet yet, so any mark of ours in the save is a leftover: the save was made while
        // that Sim was a puppet (on the host that's every fresh save for a join). Take it off. The counter is private, so we read it by name.
        private static void HealPuppetMarks()
        {
            System.Reflection.FieldInfo field = typeof(Sims3.Gameplay.Autonomy.Autonomy).GetField("mAutonomyDisabledCount",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field == null) { Notify("TS3Co-Op: can't read the free will counter, leftover puppet marks stay."); return; }
            int healed = 0;
            foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
            {
                if (h == null) continue;
                foreach (Sims3.Gameplay.CAS.SimDescription sd in h.SimDescriptions)
                {
                    Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                    if (sim == null || sim.HasBeenDestroyed || sim.Autonomy == null) continue;
                    int count = (int)field.GetValue(sim.Autonomy);
                    if (count < kPuppetMark) continue;
                    while (count >= kPuppetMark)
                    {
                        SetPuppetMark(sim.Autonomy, false);
                        count -= kPuppetMark;
                    }
                    healed++;
                }
            }
            if (healed > 0) Notify("TS3Co-Op: " + healed + " Sims in this save were puppets when it was saved. Their free will is back on.");
        }

        // The Sim in our world with this shared ID, or null if it isn't spawned here right now.
        private static Sims3.Gameplay.Actors.Sim FindSim(ulong simDescriptionId)
        {
            Sims3.Gameplay.CAS.SimDescription description = Sims3.Gameplay.CAS.SimDescription.Find(simDescriptionId);
            if (description == null) return null;
            Sims3.Gameplay.Actors.Sim sim = description.CreatedSim;
            if (sim == null || sim.HasBeenDestroyed) return null;
            return sim;
        }

        // Looks through what the target offers this actor (the pie menu list) for the definition with that type name and choice.
        // Returns null if nothing matches, or if we can't tell which of several is meant, so we never replay the wrong one.
        private static Sims3.Gameplay.Interactions.InteractionDefinition FindDefinition(Sims3.Gameplay.Actors.Sim actor,
            Sims3.Gameplay.Interfaces.IGameObject target, string definitionName, string variant)
        {
            Sims3.Gameplay.Interactions.InteractionDefinition found = null;
            int matches = 0;
            foreach (Sims3.Gameplay.Autonomy.InteractionObjectPair pair in target.GetAllInteractionsForActor(actor))
            {
                if (pair.InteractionDefinition == null) continue;
                if (pair.Target != null && pair.Target != target) continue;   // belongs to some other object, like something inside this one
                if (pair.InteractionDefinition.GetType().FullName != definitionName) continue;
                if (VariantKey(pair.InteractionDefinition) != variant) continue;
                if (found == null) found = pair.InteractionDefinition;
                matches++;
            }
            if (variant.Length == 0 && matches > 1) return null;   // several same-type entries and nothing to tell them apart
            return found;
        }

        private static void ShowReplayProblem(string why, string text)
        {
            StyledNotification.Show(new StyledNotification.Format("TS3Co-Op can't replay (" + why + "):\n" + text,
                StyledNotification.NotificationStyle.kSystemMessage));
        }

        // Test: list the active household's Sims with their game IDs, so we can compare both PCs.
        private static void ShowSimIds()
        {
            Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            if (household == null) return;

            System.Text.StringBuilder text = new System.Text.StringBuilder("Sim IDs:");
            foreach (Sims3.Gameplay.CAS.SimDescription sim in household.SimDescriptions)
            {
                text.Append("\n" + sim.FullName + " = " + sim.SimDescriptionId);
            }

            StyledNotification.Show(new StyledNotification.Format(text.ToString(),
                StyledNotification.NotificationStyle.kSystemMessage));
        }

        private static void ShowError(Exception ex)
        {
            StyledNotification.Show(new StyledNotification.Format("TS3Co-Op error: " + ex.Message,
                StyledNotification.NotificationStyle.kSystemMessage));
        }
    }
}