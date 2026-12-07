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
        }

        private static void OnWorldLoadFinished(object sender, EventArgs e)
        {
            AlarmManager.Global.AddAlarm(1f, TimeUnit.Minutes, new AlarmTimerCallback(ShowHello),
                "TS3CoOp hello", AlarmType.NeverPersisted, null);
        }

        private static void ShowHello()
        {
            StyledNotification.Show(new StyledNotification.Format(
                "TS3Co-Op loaded! v2",
                StyledNotification.NotificationStyle.kSystemMessage));
        }
    }
}