using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        [Tunable]
        protected static bool kInstantiator = false;
        static Instantiator()
        {
            World.OnWorldLoadFinishedEventHandler += new EventHandler(OnWorldLoadFinished);
            World.OnWorldQuitEventHandler += new EventHandler(OnWorldQuit);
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
                if (!sSessionOver && sPlayersText != null && sPlayersText.Length > 0) FixSavePrompt();   // the game's own save question: no "Just continue"
                if (!sSessionOver && sPlayersText != null && sPlayersText.Length > 0 && sPumpCount % 10 == 0) EnsureSaveName();   // no "name your save" question
                if (sOurEditTown) WatchOurEditTown(false);   // the Edit Town we opened: "Return to game" asks Save / Back to Edit Town
                if (!sSessionOver && sPlayersText != null && sPlayersText.Length > 0 && sPumpCount % 5 == 0) WatchAnyEditTown();   // client: households made in any Edit Town go to the host
                if (!sSessionOver && sPlayersText != null && sPlayersText.Length > 0) StateSyncPump();   // live world sync: our household's state out
                if (sPlayersChanged || sPumpCount % 10 == 0) RefreshPuppets();      // every second too. Before the tags, which clear sPlayersChanged
                if (sPlayersChanged || sPumpCount % 50 == 0) RefreshPlayerTags();   // every 5 s too: the game rebuilds its tags now and then
                CheckMessages();
                if (sSessionOver) { }   // the session ended: our clock is ours, nobody to follow or wait for
                else if (sHold) EnforceHold(); else ApplyFollow();   // during a save transfer we stay paused instead of following
                CheckSaveAndJoin();
                BuildObjectTableOnce();
                if (!sSessionOver) CheckInteractions();   // nobody to send them to any more
                if (!sSessionOver) CheckInvites();   // players inviting players: the owner says Yes or No
                if (!sSessionOver && sPumpCount % kPositionPumps == 0) SendPositions();   // every 3 seconds: where our Sims stand
                FlushSyncLog();           // diagnostics (round 12b), only when the outbox is quiet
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
    }
}
