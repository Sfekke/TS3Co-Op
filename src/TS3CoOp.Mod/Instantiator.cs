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

        // Autonomous actions stay local for now: both games still run autonomy on the same Sims, so sending them would double everything.
        private static bool kSendAutonomous = false;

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
                sHold = false;
                sSpeedBeforeHold = -1;
                sJoinQuestion = null;
                sAskOpen = false;
                sSavePending = false;
                sSaveRunning = false;
                sLoadFile = null;
                sHouseholdTodo = null;
                sReportedHousehold = 0;
                sPlayersText = null;   // tags don't live in the save; the server sends the list again after the load
                sPlayerTags.Clear();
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
            sLastInteractionIds.Clear();
            sReplayedGroups.Clear();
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
                if (sPlayersChanged || sPumpCount % 50 == 0) RefreshPlayerTags();   // every 5 s too: the game rebuilds its tags now and then
                CheckMessages();
                if (sHold) EnforceHold(); else ApplyFollow();   // during a save transfer we stay paused instead of following
                CheckSaveAndJoin();
                BuildObjectTableOnce();
                CheckInteractions();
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

        // Sends a new interaction to the other player, if we can replay it: the target is a Sim, or an object that's in the object table.
        // Returns a short note for the popup when a user-directed interaction was NOT sent and that's worth knowing, otherwise "".
        private static string TrySendInteraction(Sims3.Gameplay.Interactions.InteractionInstance interaction, ulong actorId)
        {
            if (interaction.Autonomous && !kSendAutonomous) return "";
            if (interaction.PushedAsContinuation) return "";   // a follow-up the game pushed itself; the other game will push its own
            if (interaction is Sims3.Gameplay.Socializing.SocialInteractionB) return "";   // the reacting side of a social, same reason

            Sims3.Gameplay.Interactions.InteractionDefinition definition = interaction.InteractionDefinition;
            if (definition == null) return "";

            // The ground ("Go here") and lots have no NetId and nothing to replay on.
            Sims3.Gameplay.Interfaces.IGameObject target = interaction.Target;
            if (target == null || target is Sims3.Gameplay.Core.Terrain || target is Sims3.Gameplay.Core.Lot) return "";

            // Who the target is: "s" = a Sim (the SimDescriptionId both games share), "o" = an object (its NetId from the table).
            string kind;
            ulong targetId = 0;
            Sims3.Gameplay.Actors.Sim targetSim = target as Sims3.Gameplay.Actors.Sim;
            if (targetSim != null)
            {
                if (targetSim.SimDescription == null) return "";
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

            // "A3|actor|kind|target|autonomous|definition type|variant|interaction Id". A3 = A2 plus our Id, so a cancel can point at it.
            string text = "A3|" + actorId + "|" + kind + "|" + targetId + "|"
                + (interaction.Autonomous ? "1" : "0") + "|" + definition.GetType().FullName + "|" + variant + "|" + interaction.Id;
            if (text.Length > Mailbox.MaxActionText) return "[not sent: message too long]";
            Mailbox.QueueAction(text);
            sSentInteractions[interaction.Id] = interaction;   // so we notice when it gets cancelled
            return "";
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

        // A line from the server: HOLD|1/0, ASK|count|names|again, SAVE (and in Part 2: LOAD|file, HOUSEHOLD|name).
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
                if (entries.Count == 0) { Notify("Every household is taken. You share the current one for now."); return; }
                object picked = Sims3.UI.ComboSelectionDialog.Show("Which household do you want play?", entries, null);
                if (picked == null) { Notify("No household picked, you play the current one for now."); return; }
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
                if (q.Length == 8 && q[1] + ":" + q[7] == key)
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
            string[] parts = text.Split('|');
            bool a3 = parts.Length == 8 && parts[0] == "A3";   // A3 = A2 plus the sender's interaction Id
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
            string definitionName = parts[5];
            string variant = parts[6];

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
            else
                definition = FindDefinition(actor, target, definitionName, variant);
            if (definition == null) { ShowReplayProblem("no matching interaction", text); return; }

            // Exactly what a click does: user-directed priority, not autonomous, cancellable by the player.
            Sims3.Gameplay.Interactions.InteractionInstance instance = definition.CreateInstance(target, actor,
                new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected),
                false, true);
            if (instance == null) { ShowReplayProblem("couldn't create it", text); return; }

            sReplayedGroups[instance.GroupId] = true;   // before Add, so CheckSimInteraction never sends it back
            if (!actor.InteractionQueue.Add(instance))
            {
                sReplayedGroups.Remove(instance.GroupId);
                ShowReplayProblem("the game refused it (its test failed)", text);
            }
            else
            {
                sReplayStartedAt = DateTime.Now;   // no speed corrections for a second while it starts
                if (senderKey != null)
                {
                    if (sReplayedBySender.Count > 128) sReplayedBySender.Clear();   // old ones are long finished; never let it grow without end
                    sReplayedBySender[senderKey] = instance;   // so a cancel from the other player finds it
                }
            }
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