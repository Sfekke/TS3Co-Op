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

        private static void OnWorldLoadFinished(object sender, EventArgs e)
        {
            try
            {
                sCounter = 0;
                sLastCommand = 0;
                sLastFollowSeq = 0;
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
            Simulator.AddObject(new Sims3.Gameplay.OneShotFunctionTask(new Sims3.Gameplay.Function(Pump),
                StopWatch.TickStyles.Seconds, 0.5f));
        }

        private static void Pump()
        {
            if (!sPumping) return;   // the world was closed, so let the timer die
            try
            {
                PublishState();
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
            Simulator.AddObject(new Sims3.Gameplay.OneShotFunctionTask(new Sims3.Gameplay.Function(Pump),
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
        }

        private static void ShowError(Exception ex)
        {
            StyledNotification.Show(new StyledNotification.Format("TS3Co-Op error: " + ex.Message,
                StyledNotification.NotificationStyle.kSystemMessage));
        }
    }
}