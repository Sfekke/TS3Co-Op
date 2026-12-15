using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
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
                sRetryLines.Clear();
                sRetryAt.Clear();
                sRetryFirst.Clear();
                sLastInteractionIds.Clear();   // new world, start watching interactions from scratch
                sReplayedGroups.Clear();
                sQueueSeen.Clear();
                sSentInteractions.Clear();
                sCancelsSent.Clear();
                sReplayedBySender.Clear();
                sDriftStrikes.Clear();   // new world, no puppet has drifted yet
                sOtherLotSince.Clear();
                sGreetOnArrival.Clear();
                sReplayStartedFor.Clear();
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
                ResetStateSync();
                sAnyEditTownSnapshot = false;
                sAnyEditTownStopAt = DateTime.MaxValue;
                sHouseholdsBefore = null;   // a new world: no household transfer is going on any more
                sNewHousehold = null;
                sNewHouseholdFailed = null;
                sHouseholdOffer = null;
                sNewHouseholdTaskOpen = false;
                ClearInvites();   // no invites carry over into a new world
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
    }
}
