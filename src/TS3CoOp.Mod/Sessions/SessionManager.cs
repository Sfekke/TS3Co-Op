using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // "END|text": the host left, the session is over. Stop syncing and leave the world exactly as it is: puppets stay where
        // they are, our clock is ours again, nothing waits for anyone. Our bridge closes after this. A world load starts fresh.
        private static void EndSession(string text)
        {
            sSessionOver = true;
            if (sHold) EndHold();
            StopFollowing();   // back to the speed we followed, if we were pausing or racing to catch up
            sReplayQueue.Clear();
            sReplayQueueTimes.Clear();
            sRetryLines.Clear();
            sRetryAt.Clear();
            sRetryFirst.Clear();
            sReplayedBySender.Clear();
            sJoinQuestion = null;
            sSavePending = false;
            sLoadFile = null;
            sHouseholdTodo = null;
            sHouseholdsBefore = null;
            sHouseholdOffer = null;
            sNewHouseholdFailed = null;
            ClearInvites();
            sPlayersText = "";   // the others' map tags go away
            sPlayersChanged = true;
            RefreshPuppets();    // nobody is a puppet any more: everyone gets their own free will back right now
            Notify(text + "\nTS3Co-Op stopped syncing. Play on alone, or save and quit.");
        }

        // Stay paused. Not while the game owns the speed (CAS, build/buy, a dialog): our GameStates call would clear its lock.
        private static void EnforceHold()
        {
            // The server always ends a hold (timeouts, a joiner leaving). If its HOLD|0 never comes, we stop waiting ourselves.
            if (sHoldSince != DateTime.MinValue && DateTime.Now > sHoldSince.AddMinutes(kMaxJoinHoldMinutes))
            {
                EndHold();
                Notify("The join took too long, playing on.");
                return;
            }
            if (Sims3.Gameplay.Gameflow.GameSpeedLocked || !GameStates.IsLiveState) return;
            if (Sims3.Gameplay.Gameflow.CurrentGameSpeed != Sims3.SimIFace.Gameflow.GameSpeed.Pause)
                Sims3.Gameplay.Gameflow.SetGameSpeed(Sims3.SimIFace.Gameflow.GameSpeed.Pause, Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
        }

        // The hold is over. The clock goes back to its old speed, a follower simply follows the clock again.
        private static void EndHold()
        {
            sHold = false;
            bool clock = Mailbox.ReadInt(Mailbox.FollowSeqOffset) == 0;
            if (clock && sSpeedBeforeHold > 0 && !Sims3.Gameplay.Gameflow.GameSpeedLocked && GameStates.IsLiveState)
                Sims3.Gameplay.Gameflow.SetGameSpeed((Sims3.SimIFace.Gameflow.GameSpeed)sSpeedBeforeHold, Sims3.Gameplay.Gameflow.SetGameSpeedContext.GameStates);
            sSpeedBeforeHold = -1;
            sLastFollowSeq = 0;   // apply the clock's next state at once
            sLastHostSpeed = -1;
        }

        // Every pump: start the job that's due, each in its own task so a dialog or a save never blocks the pump.
        private static void CheckSaveAndJoin()
        {
            if (sJoinQuestion != null && !sAskOpen) { sAskOpen = true; StartTask(new Sims3.UI.Function(AskJoin)); }
            if (sSavePending && !sSaveRunning && DateTime.Now >= sSaveRetryAt) { sSaveRunning = true; StartTask(new Sims3.UI.Function(SaveForJoin)); }
            if (sLoadFile != null) StartTask(new Sims3.UI.Function(LoadFreshSave));
            if (sHouseholdTodo != null && Sims3.UI.UIManager.GetModalWindow() == null) StartTask(new Sims3.UI.Function(SetUpHousehold));

            // New households, one dialog at a time and only in live mode: the host's question, the client's retry question,
            // and (twice a second is plenty) the client looking for the household it made in Edit Town.
            if (sNewHouseholdTaskOpen || Sims3.UI.UIManager.GetModalWindow() != null || !GameStates.IsLiveState) return;
            if (sHouseholdOffer != null) { sNewHouseholdTaskOpen = true; StartTask(new Sims3.UI.Function(AddOfferedHousehold)); }
            else if (sNewHouseholdFailed != null) { sNewHouseholdTaskOpen = true; StartTask(new Sims3.UI.Function(AskRetryHousehold)); }
            else if (sHouseholdsBefore != null && sPumpCount % 5 == 0) FindNewHousehold();
        }

        // Host: someone wants in. One player: Yes / No / Wait for more. Several, or asked again: Let them in now / Keep waiting / Refuse.
        private static void AskJoin()
        {
            try
            {
                string question = sJoinQuestion;
                sJoinQuestion = null;
                if (question == null) return;
                string[] p = question.Split('|');
                int count;
                if (p.Length < 3 || !int.TryParse(p[0], out count)) return;   // never trust what comes in from outside
                string answer;
                if (count == 1 && p[2] != "1")
                {
                    ThreeButtonDialog.ButtonPressed b = ThreeButtonDialog.Show(p[1] + " wants to join. The game saves, and everyone pauses until they're in.",
                        "Yes", "No", "Wait for more players");
                    answer = b == ThreeButtonDialog.ButtonPressed.FirstButton ? "yes" : b == ThreeButtonDialog.ButtonPressed.SecondButton ? "no" : "wait";
                }
                else
                {
                    ThreeButtonDialog.ButtonPressed b = ThreeButtonDialog.Show(count + " players waiting: " + p[1],
                        "Let them in now", "Keep waiting", "Refuse");
                    answer = b == ThreeButtonDialog.ButtonPressed.FirstButton ? "yes" : b == ThreeButtonDialog.ButtonPressed.SecondButton ? "wait" : "no";
                }
                Mailbox.QueueAction("C|JOIN|" + answer);
            }
            catch (Exception ex) { ShowError(ex); }
            finally { sAskOpen = false; }
        }

        // Tells the server which household we have active (only when it changes), so nobody else can pick it.
        private static void ReportActiveHousehold()
        {
            Sims3.Gameplay.CAS.Household active = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            ulong id = active != null ? active.HouseholdId : 0;
            if (id == 0 || id == sReportedHousehold) return;
            sReportedHousehold = id;
            // With a name: on a client the server takes a switch (Change Active Household) as a claim, so everyone's tags and puppets follow.
            Mailbox.QueueAction("C|ACTIVE|" + id + "|" + HouseholdLabel(active).Replace("|", " "));
        }

        // Client: make our own household the active one, so the host's Sims become puppets here.
        // "id|name|used=...": switch to it. "||used=...": ask once, in game, without the taken ones, and claim it. The server answers
        // with "id|name" when the claim is OK (and we switch then), or with "||used=..." again when someone else has it.
        // The list ends with "Create a new household", which starts StartNewHousehold instead of a claim.
        private static void SetUpHousehold()
        {
            string todo = sHouseholdTodo;
            sHouseholdTodo = null;
            if (todo == null) return;
            try
            {
                string[] p = todo.Split(new char[] { '|' }, 3);
                string used = p.Length > 2 && p[2].StartsWith("used=", StringComparison.Ordinal) ? "," + p[2].Substring(5) + "," : ",";
                Sims3.Gameplay.CAS.Household active = Sims3.Gameplay.CAS.Household.ActiveHousehold;
                if (p[0].Length > 0)
                {
                    ulong id;
                    string name = p.Length > 1 ? p[1] : p[0];
                    if (!ulong.TryParse(p[0], out id)) return;   // never trust what comes in from outside
                    Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.Find(id);
                    if (mine == active) return;
                    if (mine == null || !MakeActive(mine))
                        Notify("Couldn't switch to your household " + name + ". Use Edit Town > Change Active Household to pick it.");
                    return;
                }

                // Every household with a home and a Sim in the world that nobody else plays.
                System.Collections.Generic.Dictionary<string, object> entries = new System.Collections.Generic.Dictionary<string, object>();
                foreach (Sims3.Gameplay.CAS.Household h in Sims3.Gameplay.CAS.Household.sHouseholdList)
                {
                    if (h == null || h.LotHome == null || FirstSelectableSim(h) == null) continue;
                    if (used.IndexOf("," + h.HouseholdId + ",") >= 0) continue;   // someone else plays it
                    string label = h == active ? "Current: " + HouseholdLabel(h) : HouseholdLabel(h);
                    if (entries.ContainsKey(label)) label += " (" + h.HouseholdId + ")";
                    entries[label] = h.HouseholdId;
                }
                entries["+ Create a new household"] = (ulong)0;   // 0 is never a real household Id
                object picked = Sims3.UI.ComboSelectionDialog.Show("Which household do you want play?", entries, null);
                if (picked == null) { Notify("No household picked, you play the current one for now."); return; }
                if ((ulong)picked == 0) { StartNewHousehold(); return; }
                Sims3.Gameplay.CAS.Household chosen = Sims3.Gameplay.CAS.Household.Find((ulong)picked);
                if (chosen == null) return;
                Mailbox.QueueAction("C|CLAIM|" + chosen.HouseholdId + "|" + HouseholdLabel(chosen).Replace('|', ' '));   // we switch once the server says OK
            }
            catch (Exception ex) { ShowError(ex); }
        }

        // The same call as the game's "select this Sim" cheat: selecting a Sim of another household makes that household the active one.
        private static bool MakeActive(Sims3.Gameplay.CAS.Household household)
        {
            Sims3.Gameplay.Actors.Sim sim = FirstSelectableSim(household);
            return sim != null && Sims3.Gameplay.Core.PlumbBob.ForceSelectActor(sim);
        }

        private static Sims3.Gameplay.Actors.Sim FirstSelectableSim(Sims3.Gameplay.CAS.Household household)
        {
            foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
                if (sd.CreatedSim != null && !sd.IsNeverSelectable) return sd.CreatedSim;
            return null;
        }

        // ---- Invites between players (round 6) ----
        // One player's Sim invites another player's Sim (Invite Over, Invite to lot, a party, or a chat on the phone). The game would
        // decide the answer itself and move the PUPPET here, while the real Sim stays home on its owner's PC. So for players' Sims we
        // stop the call (or take them off its list), and ask the owner instead: "C|INVITE|..." goes through the server to their PC,
        // they get Yes / No, and on Yes their own game sends their own Sim over, which our normal sync then shows here.
        // Townies and other NPCs: untouched, the game handles them as it always did.

        // What the game's own screens show for a household: the family name of its Sims (Household.Name is only the world's internal
        // name for premade families, like "Drama on TV"). Most common last name, then up to three first names to tell them apart.
        private static string HouseholdLabel(Sims3.Gameplay.CAS.Household h)
        {
            string family = null;
            int best = 0;
            string names = "";
            int shown = 0;
            System.Collections.Generic.Dictionary<string, int> counts = new System.Collections.Generic.Dictionary<string, int>();
            foreach (Sims3.Gameplay.CAS.SimDescription sd in h.SimDescriptions)
            {
                if (sd == null) continue;
                string last = sd.LastName;
                if (last != null && last.Length > 0)
                {
                    int n;
                    counts.TryGetValue(last, out n);
                    counts[last] = ++n;
                    if (n > best) { best = n; family = last; }
                }
                if (shown < 3 && sd.FirstName != null && sd.FirstName.Length > 0) { names += (shown > 0 ? ", " : "") + sd.FirstName; shown++; }
            }
            if (family == null) return h.Name;
            return names.Length > 0 ? family + " (" + names + ")" : family;
        }
    }
}
