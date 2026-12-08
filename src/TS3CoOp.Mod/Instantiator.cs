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
        private const float kMaxCatchUpMinutes = 30f;        // behind by more than this: only report it, that's a job for rejoining
        private static int sSyncMode = 0;                    // one of the Mailbox.Sync... values
        private static DateTime sLastFollowAt = DateTime.Now;   // when a new host state last arrived

        // Crash safety: never change speed for a correction more than once a second, or right after a replayed interaction started.
        private static DateTime sLastCorrectionAt = DateTime.MinValue;
        private static DateTime sReplayStartedAt = DateTime.MinValue;
        private static int sLastHostSpeed = -1;   // so a real host pause/unpause is still followed instantly

        // Interactions from the other player wait here while our clock is being corrected, and run once we're in step again.
        private static System.Collections.Generic.List<string> sReplayQueue = new System.Collections.Generic.List<string>();
        private static System.Collections.Generic.List<DateTime> sReplayQueueTimes = new System.Collections.Generic.List<DateTime>();
        private const double kMaxReplayWaitSeconds = 10.0;   // older than this and the moment has passed: drop it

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

        // The object table, built once per world load. NetId = a hash of the object's key, so both PCs get the same number.
        private static System.Collections.Generic.Dictionary<ulong, Sims3.SimIFace.ObjectGuid> sObjectsByNetId =
            new System.Collections.Generic.Dictionary<ulong, Sims3.SimIFace.ObjectGuid>();   // NetId -> the local object's ObjectId
        private static System.Collections.Generic.Dictionary<ulong, ulong> sNetIdByObjectId =
            new System.Collections.Generic.Dictionary<ulong, ulong>();   // local ObjectId.Value -> NetId
        private static bool sObjectTableBuilt = false;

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
                CheckMessages();
                ApplyFollow();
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
            if (seq == 0) return;   // we're not following anyone (we're the host)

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
                else if (drift > tolerance || (sSyncMode == Mailbox.SyncHolding && drift > stop)) mode = Mailbox.SyncHolding;
                else if (drift < -tolerance || (sSyncMode == Mailbox.SyncCatchingUp && drift < -stop)) mode = Mailbox.SyncCatchingUp;

                if (mode == Mailbox.SyncHolding) wanted = 0;   // wait for the host to catch up with us
                else if (mode == Mailbox.SyncCatchingUp) wanted = CatchUpSpeed(hostSpeed);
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

        // Sim minutes per real second at each speed, roughly: the game runs Normal, Double and Triple at 1x, 3x and 10x.
        private static float SpeedRate(int speed)
        {
            if (speed == 2) return 3f;
            if (speed == 3) return 10f;
            return 1f;
        }

        // How fast to run to catch up: 3x, never 10x for now (10x plus replays is our crash suspect). Never slower than the host.
        private static int CatchUpSpeed(int hostSpeed)
        {
            return hostSpeed > 2 ? hostSpeed : 2;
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
                    CheckSimInteraction(simDescription);
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);   // our own catch, so one bad interaction can't stop the pump
            }
        }

        private static void CheckSimInteraction(Sims3.Gameplay.CAS.SimDescription simDescription)
        {
            if (simDescription == null) return;

            Sims3.Gameplay.Actors.Sim sim = simDescription.CreatedSim;
            if (sim == null || sim.HasBeenDestroyed) return;   // not in the world right now (another lot, travelling...)

            Sims3.Gameplay.Interactions.InteractionInstance interaction = sim.CurrentInteraction;

            // 0 means "nothing worth reporting": idle, or a hidden helper interaction the queue doesn't show either.
            ulong interactionId = 0;
            if (interaction != null && !interaction.Hidden) interactionId = interaction.Id;

            ulong simId = simDescription.SimDescriptionId;
            ulong lastId;
            if (!sLastInteractionIds.TryGetValue(simId, out lastId)) lastId = 0;
            if (interactionId == lastId) return;   // same interaction as last check, nothing new

            sLastInteractionIds[simId] = interactionId;
            if (interactionId == 0) return;   // it ended, so don't announce "idle"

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

            // "A2|actor|kind|target|autonomous|definition type|variant". A2 = action message, version 2.
            string text = "A2|" + actorId + "|" + kind + "|" + targetId + "|"
                + (interaction.Autonomous ? "1" : "0") + "|" + definition.GetType().FullName + "|" + variant;
            if (text.Length > Mailbox.MaxActionText) return "[not sent: message too long]";
            Mailbox.QueueAction(text);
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

        // Did the other player's bridge leave us an interaction? We take it right away (so the bridge can send the next one),
        // but only replay it while our clock is in step. While we're pausing, racing or too far off, it waits in line.
        private static void CheckIncomingActions()
        {
            try
            {
                // Like chat: only in live mode. We don't take it yet, so it waits in the mailbox until we're back.
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;

                string text = Mailbox.TryReadAction();
                if (text != null)
                {
                    if (sReplayQueue.Count >= 16) { sReplayQueue.RemoveAt(0); sReplayQueueTimes.RemoveAt(0); }   // never let it grow without end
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
            if (parts.Length != 7 || parts[0] != "A2") { ShowReplayProblem("unknown message", text); return; }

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