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

        private static void OnWorldQuit(object sender, EventArgs e)
        {
            Mailbox.Retire();
        }

        private static int sCounter = 0;
        private static int sLastCommand = 0;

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
            }
            catch (Exception ex)
            {
                ShowError(ex);
            }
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