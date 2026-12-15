using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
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
        // Build/buy and CAS stop the clock on their own: the game locks the speed to "pause", or pauses the simulator itself.
        // That must not reach the other players as "the host paused". So while we're away we keep sending the last real speed
        // and set the Away flag: the others keep running, and they know our time isn't moving.
        private static void PublishState()
        {
            bool live = GameStates.IsLiveState;
            bool locked = Sims3.Gameplay.Gameflow.GameSpeedLocked;
            bool away = !live || locked;

            Sims3.SimIFace.Gameflow.GameSpeed speed = Sims3.Gameplay.Gameflow.CurrentGameSpeed;
            if (!away) sLastLiveSpeed = speed;   // a real choice by the player, remember it
            else speed = sLastLiveSpeed;         // the game's own pause: send the last real one instead

            int flags = 0;
            if (speed == Sims3.SimIFace.Gameflow.GameSpeed.Pause) flags |= Mailbox.FlagClockPaused;
            if (GameUtils.IsPaused()) flags |= Mailbox.FlagGamePaused;
            if (locked) flags |= Mailbox.FlagSpeedLocked;
            if (live) flags |= Mailbox.FlagLiveMode;
            if (away)
            {
                flags |= Mailbox.FlagAway;
                if (GameStates.IsBuildBuyLikeState) flags |= Mailbox.FlagBuildBuy;
                if (GameStates.IsCasState) flags |= Mailbox.FlagCas;
            }

            Mailbox.WriteState(SimClock.CurrentTicks, (int)speed, flags);
        }

        // A line from the server: HOLD|1/0, ASK|count|names|again, SAVE, LOAD|file, HOUSEHOLD|id|name|used=..., PLAYERS|...
        // New households: HHASK|player|lotId|funds|file|name and HHERR|player|why (host, from our bridge), HHFAIL|why (client).
        private static void HandleControl(string text)
        {
            string[] parts = text.Split(new char[] { '|' }, 2);
            string kind = parts[0];
            string rest = parts.Length > 1 ? parts[1] : "";
            if (kind == "HOLD")
            {
                if (rest == "1" && !sHold) { sHold = true; sHoldSince = DateTime.Now; sSpeedBeforeHold = (int)sLastLiveSpeed; }
                else if (rest == "0" && sHold) EndHold();
            }
            else if (kind == "ASK") sJoinQuestion = rest;
            else if (kind == "SAVE") { sSavePending = true; sSaveTries = 0; sSaveRetryAt = DateTime.MinValue; }
            else if (kind == "LOAD" && (rest == "TS3CoOp_Session.sims3" || rest == "TS3CoOp_Resync.sims3")) sLoadFile = rest;   // only our own two folders
            else if (kind == "HOUSEHOLD") sHouseholdTodo = rest;
            else if (kind == "PLAYERS") { sPlayersText = rest; sPlayersChanged = true; }
            else if (kind == "HHASK")
            {
                sHouseholdOffer = rest;
                Sims3.SimIFace.CustomContent.ExportBin.RefreshExportBin();   // the bridge just put the file into the library: let the game look again
            }
            else if (kind == "HHERR") Mailbox.QueueAction("C|HHFAIL|" + rest);   // our bridge couldn't store the file: pass "player|why" on
            else if (kind == "HHFAIL") sNewHouseholdFailed = rest.Length > 0 ? rest : "no reason given";
            else if (kind == "INVITE") OnInvite(rest);          // another player invites one of our Sims
            else if (kind == "INVITEANS") OnInviteAnswer(rest); // the answer to our invite
            else if (kind == "S") OnStateLine(rest);          // live world sync: another player's household state
            else if (kind == "H") OnFingerprint(rest);        // its fingerprint, to check ours against
            else if (kind == "R") OnRepairRequest(rest);      // someone's copy of our household is off: send it all again
            else if (kind == "END") EndSession(rest);   // from our bridge: the host left
        }

        // Did the other player's bridge leave us something? We take it right away (so the bridge can send the next one).
        // Server lines (C|) and cancels (AC|) are handled at once. Interactions wait in line and replay only while our clock is in step.
        private static void CheckIncomingActions()
        {
            try
            {
                // Like chat: only in live mode. We don't take it yet, so it waits in the mailbox until we're back.
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;

                string text = Mailbox.TryReadAction();
                if (text != null && text.StartsWith("C|", StringComparison.Ordinal))
                {
                    HandleControl(text.Substring(2));   // from the server, not an interaction: handle it, never replay it
                    text = null;
                }
                if (text != null && text.StartsWith("P|", StringComparison.Ordinal))
                {
                    if (!sSessionOver) CheckPositions(text);   // never waits in line: an old position is worth nothing
                    text = null;
                }
                if (text != null && text.StartsWith("AC|", StringComparison.Ordinal))
                {
                    CancelReplay(text);   // a cancel never waits for the clock: the sooner the puppet stops, the better
                    text = null;
                }
                if (text != null)
                {
                    if (sReplayQueue.Count >= 32) { sReplayQueue.RemoveAt(0); sReplayQueueTimes.RemoveAt(0); }   // never let it grow without end
                    sReplayQueue.Add(text);
                    sReplayQueueTimes.Add(DateTime.Now);
                }

                // Drop what waited too long: the other Sim has moved on, so replaying it now would only cause confusion.
                while (sReplayQueue.Count > 0 && (DateTime.Now - sReplayQueueTimes[0]).TotalSeconds > kMaxReplayWaitSeconds)
                {
                    ShowReplayProblem("waited too long, our clock was off", sReplayQueue[0]);
                    sReplayQueue.RemoveAt(0);
                    sReplayQueueTimes.RemoveAt(0);
                }

                if (!ReplaySafeNow()) return;
                if (sReplayQueue.Count == 0)
                {
                    // Nothing new: a refused replay whose next try is due goes now.
                    for (int i = 0; i < sRetryLines.Count; i++)
                    {
                        if (sRetryAt[i] > DateTime.Now) continue;
                        string again = sRetryLines[i];
                        sRetryLines.RemoveAt(i);
                        sRetryAt.RemoveAt(i);
                        ReplayInteraction(again);
                        break;
                    }
                    return;
                }
                string next = sReplayQueue[0];
                sReplayQueue.RemoveAt(0);
                sReplayQueueTimes.RemoveAt(0);
                ReplayInteraction(next);   // one per pump, so a burst doesn't all start in the same frame
            }
            catch (Exception ex)
            {
                ShowError(ex);   // our own catch, so a bad message can't stop the pump
            }
        }
    }
}
