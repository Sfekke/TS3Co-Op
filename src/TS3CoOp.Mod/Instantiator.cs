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

        private static void OnWorldLoadFinished(object sender, EventArgs e)
        {
            try
            {
                sCounter = 0;
                sLastCommand = 0;
                sLastFollowSeq = 0;
                sLastSaveName = null;   // so the first pump writes the name into the new mailbox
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