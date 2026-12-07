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

        private static void OnWorldLoadFinished(object sender, EventArgs e)
        {
            try
            {
                sCounter = 0;
                sLastCommand = 0;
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

                // Has the bridge left us a new message?
                int command = Mailbox.ReadInt(Mailbox.CommandOffset);
                if (command != sLastCommand)
                {
                    sLastCommand = command;
                    int length = Mailbox.ReadInt(Mailbox.LengthOffset);
                    if (length < 0 || length > Mailbox.MaxText) length = 0;   // never trust what comes in from outside
                    StyledNotification.Show(new StyledNotification.Format(Mailbox.ReadText(length),
                        StyledNotification.NotificationStyle.kSystemMessage));
                    Mailbox.WriteInt(Mailbox.AckOffset, command);   // tell the bridge we're ready for the next one
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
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