using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        private static void ShowHello()
        {
            StyledNotification.Show(new StyledNotification.Format("TS3Co-Op is running!",
                StyledNotification.NotificationStyle.kSystemMessage));
            ShowSimIds();
        }

        private static void StartTask(Sims3.UI.Function function)
        {
            Simulator.AddObject(new Sims3.UI.OneShotFunctionTask(function, StopWatch.TickStyles.Milliseconds, 1f));
        }

        private static void Notify(string text)
        {
            StyledNotification.Show(new StyledNotification.Format(text, StyledNotification.NotificationStyle.kSystemMessage));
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
