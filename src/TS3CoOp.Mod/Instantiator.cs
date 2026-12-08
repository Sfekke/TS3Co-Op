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
                StopWatch.TickStyles.Seconds, 0.5f));
        }

        private static void Pump()
        {
            if (!sPumping) return;   // the world was closed, so let the timer die
            try
            {
                PublishState();
                PublishSaveName();
                CheckMessages();
                ApplyFollow();
                BuildObjectTableOnce();
                CheckInteractions();
                Mailbox.FlushActions();   // hand the next queued interaction to the bridge, if the slot is free
                CheckIncomingActions();
            }
            catch (Exception ex)
            {
                sPumping = false;    // stop, or we'd show the same error twice a second
                ShowError(ex);
                return;
            }
            // A one-shot task runs once, so schedule the next one.
            // The UI version: the Gameplay one counts as a running UI task, which blocks the game's own "Let's play" task.
            Simulator.AddObject(new Sims3.UI.OneShotFunctionTask(new Sims3.UI.Function(Pump),
                StopWatch.TickStyles.Seconds, 0.5f));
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

        // On a client, the bridge tells us what the host's game is doing. Copy its speed and pause.
        private static void ApplyFollow()
        {
            int seq = Mailbox.ReadInt(Mailbox.FollowSeqOffset);
            if (seq == 0 || seq == sLastFollowSeq) return;   // nothing new, or we're not following anyone (the host)

            int speed = Mailbox.ReadInt(Mailbox.FollowSpeedOffset);
            if (speed < 0 || speed > 4) { sLastFollowSeq = seq; return; }   // never trust what comes in from outside
            if (speed == 4) speed = 3;   // skip is unstable on clients, so use the fastest normal speed

            // In CAS, build/buy or a menu the speed belongs to the game. Our GameStates call would clear its lock,
            // so wait: we don't remember this seq, so we try again on the next tick and apply it once we're back in live mode.
            if (Sims3.Gameplay.Gameflow.GameSpeedLocked || !GameStates.IsLiveState) return;

            sLastFollowSeq = seq;
            Sims3.SimIFace.Gameflow.GameSpeed wanted = (Sims3.SimIFace.Gameflow.GameSpeed)speed;
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != wanted)
                // GameStates sets the speed exactly. The other contexts would turn "pause while paused" into "play".
                Sims3.Gameplay.Gameflow.SetGameSpeed(wanted, Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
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
        private static void PublishState()
        {
            Sims3.SimIFace.Gameflow.GameSpeed speed = Sims3.Gameplay.Gameflow.CurrentGameSpeed;

            int flags = 0;
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Pause) flags |= Mailbox.FlagClockPaused;
            if (GameUtils.IsPaused()) flags |= Mailbox.FlagGamePaused;
            if (Sims3.Gameplay.Gameflow.GameSpeedLocked) flags |= Mailbox.FlagSpeedLocked;
            if (GameStates.IsLiveState) flags |= Mailbox.FlagLiveMode;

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
            if (!replayed) TrySendInteraction(interaction, simId);

            string text = (replayed ? "[replayed] " : "") + simDescription.FullName + ": " + interactionName;
            if (targetName.Length > 0) text += " (" + targetName + ")";
            text += "\n[" + (interaction.Autonomous ? "autonomous" : "user-directed") + "] sim " + simId
                + " | def " + definitionName + " | target " + targetIdText;
            if (objectKeyText.Length > 0) text += "\nkey " + objectKeyText + "\nnet " + NetIdText(target);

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

        // Sends a new interaction to the other player, if it's one this first slice can replay: Sim to Sim.
        private static void TrySendInteraction(Sims3.Gameplay.Interactions.InteractionInstance interaction, ulong actorId)
        {
            if (interaction.Autonomous && !kSendAutonomous) return;
            if (interaction.PushedAsContinuation) return;   // a follow-up the game pushed itself; the other game will push its own
            if (interaction is Sims3.Gameplay.Socializing.SocialInteractionB) return;   // the reacting side of a social, same reason

            // Only Sim targets for now, because both games already agree on every Sim's ID.
            Sims3.Gameplay.Actors.Sim targetSim = interaction.Target as Sims3.Gameplay.Actors.Sim;
            if (targetSim == null || targetSim.SimDescription == null) return;

            Sims3.Gameplay.Interactions.InteractionDefinition definition = interaction.InteractionDefinition;
            if (definition == null) return;

            // Every social shares one definition type, so the action key ("Chat", "Friendly Hug") says which social it is.
            string actionKey = "";
            Sims3.Gameplay.Socializing.SocialInteractionA.Definition social = definition as Sims3.Gameplay.Socializing.SocialInteractionA.Definition;
            if (social != null && social.ActionKey != null) actionKey = social.ActionKey;

            // "A1|actor|target|autonomous|definition type|action key". A1 = action message, version 1.
            string text = "A1|" + actorId + "|" + targetSim.SimDescription.SimDescriptionId + "|"
                + (interaction.Autonomous ? "1" : "0") + "|" + definition.GetType().FullName + "|" + actionKey;
            Mailbox.QueueAction(text);
        }

        // Did the other player's bridge leave us an interaction? Replay it on our copy of that Sim.
        private static void CheckIncomingActions()
        {
            try
            {
                // Like chat: only in live mode. We don't take it yet, so it waits in the mailbox until we're back.
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;

                string text = Mailbox.TryReadAction();
                if (text != null) ReplayInteraction(text);
            }
            catch (Exception ex)
            {
                ShowError(ex);   // our own catch, so a bad message can't stop the pump
            }
        }

        private static void ReplayInteraction(string text)
        {
            // Never trust what comes in from outside: check the shape before using any of it.
            string[] parts = text.Split('|');
            if (parts.Length != 6 || parts[0] != "A1") { ShowReplayProblem("unknown message", text); return; }

            ulong actorId;
            ulong targetId;
            if (!ulong.TryParse(parts[1], out actorId) || !ulong.TryParse(parts[2], out targetId))
            {
                ShowReplayProblem("bad Sim ID", text);
                return;
            }
            string definitionName = parts[4];
            string actionKey = parts[5];

            Sims3.Gameplay.Actors.Sim actor = FindSim(actorId);
            Sims3.Gameplay.Actors.Sim target = FindSim(targetId);
            if (actor == null || target == null) { ShowReplayProblem("Sim isn't in our world right now", text); return; }

            Sims3.Gameplay.Interactions.InteractionDefinition definition;
            if (actionKey.Length > 0)
                // The same way the game itself makes a social from code, e.g. "Chat" at the door.
                definition = new Sims3.Gameplay.Socializing.SocialInteractionA.Definition(actionKey, new string[0], null, false);
            else
                definition = FindDefinition(actor, target, definitionName);
            if (definition == null) { ShowReplayProblem("target doesn't offer that interaction", text); return; }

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

        // Looks through what the target offers this actor (the pie menu list) for a definition with that type name.
        private static Sims3.Gameplay.Interactions.InteractionDefinition FindDefinition(Sims3.Gameplay.Actors.Sim actor,
            Sims3.Gameplay.Actors.Sim target, string definitionName)
        {
            foreach (Sims3.Gameplay.Autonomy.InteractionObjectPair pair in target.GetAllInteractionsForActor(actor))
            {
                if (pair.InteractionDefinition != null && pair.InteractionDefinition.GetType().FullName == definitionName)
                    return pair.InteractionDefinition;
            }
            return null;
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