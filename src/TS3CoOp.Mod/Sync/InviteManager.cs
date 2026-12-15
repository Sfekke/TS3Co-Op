using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        private sealed class InviteOut
        {
            public DateTime At;
            public ulong LotId;
            public string ToName;
        }

        private const double kInviteAnswerSeconds = 60;   // the owner's Yes after this counts as no
        private const double kInviteWaitSeconds = 75;     // the inviter stops waiting a bit later (the line has to travel back)
        private const double kInviteRepeatSeconds = 180;  // the game pushing the same puppet again (a party retries): ask only once in this time

        private static System.Collections.Generic.Dictionary<string, InviteOut> sInvitesOut =
            new System.Collections.Generic.Dictionary<string, InviteOut>();   // "kind|fromSim|toSim" -> waiting for the owner's answer
        private static System.Collections.Generic.Dictionary<string, DateTime> sInviteRecent =
            new System.Collections.Generic.Dictionary<string, DateTime>();    // same key -> when we last asked (for the puppet safety net)
        private static System.Collections.Generic.List<string> sInviteOffers = new System.Collections.Generic.List<string>();   // to us: "player|kind|fromSim|toSim|lotId|fromName|toName"
        private static System.Collections.Generic.List<DateTime> sInviteOfferTimes = new System.Collections.Generic.List<DateTime>();
        private static bool sInviteTaskOpen = false;   // the Yes / No dialog is on screen
        private static System.Collections.Generic.Dictionary<string, DateTime> sAllowedCalls =
            new System.Collections.Generic.Dictionary<string, DateTime>();    // "caller|receiver" -> until: phone chats we pushed ourselves after a Yes
        private static System.Collections.Generic.Dictionary<ulong, bool> sInviteHandled =
            new System.Collections.Generic.Dictionary<ulong, bool>();         // queue entries we already dealt with
        private static System.Collections.Generic.Dictionary<ulong, DateTime> sPuppetTripNotes =
            new System.Collections.Generic.Dictionary<ulong, DateTime>();     // puppet -> when we last said we stopped a trip (no spam)

        private static void ClearInvites()
        {
            sInvitesOut.Clear();
            sInviteRecent.Clear();
            sInviteOffers.Clear();
            sInviteOfferTimes.Clear();
            sInviteTaskOpen = false;
            sAllowedCalls.Clear();
            sInviteHandled.Clear();
            sPuppetTripNotes.Clear();
        }

        // Every pump in live mode: our Sims' calls, the puppets' queues, answers that never came, and the Yes / No dialog.
        private static void CheckInvites()
        {
            try
            {
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;
                ExpireInvites();

                if (sPlayersText != null && sPlayersText.Length > 0)
                {
                    Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.ActiveHousehold;
                    if (mine != null)
                        foreach (Sims3.Gameplay.CAS.SimDescription sd in mine.SimDescriptions)
                            if (sd != null) CheckCallsOf(sd.CreatedSim);

                    if (sPumpCount % 2 == 0)
                    {
                        System.Collections.Generic.List<ulong> puppets = new System.Collections.Generic.List<ulong>(sPuppets.Keys);
                        foreach (ulong id in puppets) StopPuppetTrips(FindSim(id));
                    }
                }

                if (sInviteOffers.Count > 0 && !sInviteTaskOpen && !sNewHouseholdTaskOpen && Sims3.UI.UIManager.GetModalWindow() == null)
                {
                    sInviteTaskOpen = true;
                    StartTask(new Sims3.UI.Function(AskInvite));
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);   // our own catch, so a bad entry can't stop the pump
            }
        }

        // Is this Sim played by someone else in the session (not us)? Their household is in the server's player list.
        private static bool IsRemotePlayersSim(Sims3.Gameplay.CAS.SimDescription sd)
        {
            if (sd == null) return false;
            Sims3.Gameplay.CAS.Household h = sd.Household;
            if (h == null || h == Sims3.Gameplay.CAS.Household.ActiveHousehold) return false;
            if (sPuppets.ContainsKey(sd.SimDescriptionId)) return true;
            if (sPlayersText != null)
                foreach (string entry in sPlayersText.Split(','))
                    if (entry.EndsWith("=" + h.HouseholdId, StringComparison.Ordinal)) return true;
            return false;
        }

        // "over" for Invite Over / Invite to lot calls, "chat" for a phone chat, null for anything else.
        private static string PhoneCallKind(Sims3.Gameplay.Interactions.InteractionInstance entry)
        {
            string name = entry.GetType().FullName;
            if (name == "Sims3.Gameplay.Objects.Electronics.Phone+CallInviteOver") return "over";
            if (name == "Sims3.Gameplay.Objects.Electronics.Phone+CallInviteToLot") return "over";
            if (name == "Sims3.Gameplay.Objects.Electronics.Phone+CallChat") return "chat";
            return null;
        }

        // Any phone call: never sent as a replay (the other PC would open its own "who to call" picker). Invites go through us.
        private static bool IsPhoneCall(object entry)
        {
            for (Type t = entry.GetType(); t != null; t = t.BaseType)
                if (t.FullName == "Sims3.Gameplay.Objects.Electronics.Phone+Call") return true;
            return false;
        }

        // Reads a field by name, public or not (the game's own DLLs keep many of these private), from the type or its bases.
        private static object ReadAnyField(object owner, string name)
        {
            if (owner == null) return null;
            for (Type t = owner.GetType(); t != null; t = t.BaseType)
            {
                System.Reflection.FieldInfo field = t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly);
                if (field != null) return field.GetValue(owner);
            }
            return null;
        }

        private static bool HasAnyField(object owner, string name)
        {
            for (Type t = owner.GetType(); t != null; t = t.BaseType)
                if (t.GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly) != null) return true;
            return false;
        }

        // Our Sim's phone calls to other players' Sims: stop them and ask the owner instead.
        private static void CheckCallsOf(Sims3.Gameplay.Actors.Sim sim)
        {
            if (sim == null || sim.HasBeenDestroyed || sim.InteractionQueue == null || sim.SimDescription == null) return;
            System.Collections.Generic.List<Sims3.Gameplay.Interactions.InteractionInstance> toCancel =
                new System.Collections.Generic.List<Sims3.Gameplay.Interactions.InteractionInstance>();

            foreach (Sims3.Gameplay.Interactions.InteractionInstance entry in sim.InteractionQueue.InteractionList)
            {
                if (entry == null || entry.Cancelled || sInviteHandled.ContainsKey(entry.Id)) continue;
                string kind = PhoneCallKind(entry);
                if (kind == null) continue;

                if (kind == "chat")
                {
                    // Who: the picked Sim (mSimToCall, set once dialled) or the one a direct call was made for (the definition's Receiver).
                    Sims3.Gameplay.CAS.SimDescription to = ReadAnyField(entry, "mSimToCall") as Sims3.Gameplay.CAS.SimDescription;
                    if (to == null) to = ReadAnyField(entry.InteractionDefinition, "Receiver") as Sims3.Gameplay.CAS.SimDescription;
                    if (to == null) continue;   // not picked yet: look again next pump
                    sInviteHandled[entry.Id] = true;
                    if (!IsRemotePlayersSim(to) || IsAllowedCall(sim.SimDescription.SimDescriptionId, to.SimDescriptionId)) continue;
                    toCancel.Add(entry);
                    SendInvite("chat", sim, to, sim.LotCurrent, false);
                    continue;
                }

                // Invite Over / Invite to lot: a list of Sims (picked when dialled), or one Receiver for a direct call.
                System.Collections.Generic.List<Sims3.Gameplay.CAS.SimDescription> list =
                    ReadAnyField(entry, "mSimsToCall") as System.Collections.Generic.List<Sims3.Gameplay.CAS.SimDescription>;
                Sims3.Gameplay.CAS.SimDescription receiver = ReadAnyField(entry.InteractionDefinition, "Receiver") as Sims3.Gameplay.CAS.SimDescription;
                System.Collections.Generic.List<Sims3.Gameplay.CAS.SimDescription> remote = new System.Collections.Generic.List<Sims3.Gameplay.CAS.SimDescription>();
                if (receiver != null && IsRemotePlayersSim(receiver)) remote.Add(receiver);
                if (list != null)
                    foreach (Sims3.Gameplay.CAS.SimDescription sd in list)
                        if (IsRemotePlayersSim(sd) && !remote.Contains(sd)) remote.Add(sd);
                if (remote.Count == 0) continue;   // townies only, or nobody picked yet

                // Invite to lot: the lot is picked too. Wait until it is.
                Sims3.Gameplay.Core.Lot lot = sim.LotCurrent;
                if (HasAnyField(entry, "mChosenLot"))
                {
                    Sims3.Gameplay.Core.Lot chosen = ReadAnyField(entry, "mChosenLot") as Sims3.Gameplay.Core.Lot;
                    if (chosen == null) continue;
                    lot = chosen;
                }

                sInviteHandled[entry.Id] = true;
                bool othersLeft = false;
                if (list != null)
                {
                    foreach (Sims3.Gameplay.CAS.SimDescription sd in remote) list.Remove(sd);
                    othersLeft = list.Count > 0;
                }
                if (!othersLeft) toCancel.Add(entry);   // only players were called: the game's call goes away, the owners answer
                foreach (Sims3.Gameplay.CAS.SimDescription sd in remote) SendInvite("over", sim, sd, lot, false);
            }

            foreach (Sims3.Gameplay.Interactions.InteractionInstance entry in toCancel)
                sim.InteractionQueue.CancelInteraction(entry.Id);
        }

        // The safety net: the game here tries to move a puppet to a lot (a party starting, an invite that slipped through, a social).
        // Only its owner moves it. Our own replays are never touched (their group is in sReplayedGroups).
        private static void StopPuppetTrips(Sims3.Gameplay.Actors.Sim puppet)
        {
            if (puppet == null || puppet.InteractionQueue == null || puppet.SimDescription == null) return;
            System.Collections.Generic.List<Sims3.Gameplay.Interactions.InteractionInstance> toCancel =
                new System.Collections.Generic.List<Sims3.Gameplay.Interactions.InteractionInstance>();
            foreach (Sims3.Gameplay.Interactions.InteractionInstance entry in puppet.InteractionQueue.InteractionList)
            {
                if (entry == null || entry.Cancelled || sInviteHandled.ContainsKey(entry.Id)) continue;
                if (sReplayedGroups.ContainsKey(entry.GroupId)) continue;
                if (!(entry is Sims3.Gameplay.Core.VisitLot || entry is Sims3.Gameplay.Core.GoToLot
                    || entry is Sims3.Gameplay.Core.GoToCommunityLot || entry is Sims3.Gameplay.Core.TakeFoodToLot)) continue;
                sInviteHandled[entry.Id] = true;
                toCancel.Add(entry);
            }

            foreach (Sims3.Gameplay.Interactions.InteractionInstance entry in toCancel)
            {
                puppet.InteractionQueue.CancelInteraction(entry.Id);
                Sims3.Gameplay.Core.Lot lot = entry.Target as Sims3.Gameplay.Core.Lot;
                if (lot == null) continue;

                // A party here, at that lot, hosted by one of ours: ask the owner. Otherwise an invite over to one of our Sims.
                Sims3.Gameplay.Situations.Party party = puppet.GetSituationOfType<Sims3.Gameplay.Situations.Party>();
                Sims3.Gameplay.Actors.Sim from = null;
                string kind = null;
                if (party != null && party.Lot == lot)
                {
                    kind = "party";
                    from = party.Host;
                    if (from == null || from.Household != Sims3.Gameplay.CAS.Household.ActiveHousehold) from = OurSimFor(lot);
                }
                else if (puppet.SocialComponent != null && puppet.SocialComponent.IsInvitedOver(lot))
                {
                    kind = "over";
                    from = OurSimFor(lot);
                }

                if (kind == null || from == null)
                {
                    DateTime noted;
                    ulong id = puppet.SimDescription.SimDescriptionId;
                    if (!sPuppetTripNotes.TryGetValue(id, out noted) || (DateTime.Now - noted).TotalSeconds > kInviteRepeatSeconds)
                    {
                        sPuppetTripNotes[id] = DateTime.Now;
                        Notify("TS3Co-Op stopped the game sending " + puppet.SimDescription.FullName + " to " + LotText(lot)
                            + ". Only their own player moves them.");
                    }
                    continue;
                }
                if (WaitingForAnswerAbout(puppet.SimDescription.SimDescriptionId)) continue;   // already asked
                SendInvite(kind, from, puppet.SimDescription, lot, true);
            }
        }

        // One of our Sims that belongs with this lot: on it, else living there, else the one we play.
        private static Sims3.Gameplay.Actors.Sim OurSimFor(Sims3.Gameplay.Core.Lot lot)
        {
            Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            if (mine == null) return null;
            Sims3.Gameplay.Actors.Sim home = null;
            foreach (Sims3.Gameplay.CAS.SimDescription sd in mine.SimDescriptions)
            {
                Sims3.Gameplay.Actors.Sim s = sd != null ? sd.CreatedSim : null;
                if (s == null || s.HasBeenDestroyed) continue;
                if (s.LotCurrent == lot) return s;
                if (home == null && s.LotHome == lot) home = s;
            }
            if (home != null) return home;
            Sims3.Gameplay.Actors.Sim active = Sims3.Gameplay.Actors.Sim.ActiveActor;
            return active != null && active.Household == mine ? active : null;
        }

        private static bool WaitingForAnswerAbout(ulong toSimId)
        {
            foreach (string key in sInvitesOut.Keys)
                if (key.EndsWith("|" + toSimId, StringComparison.Ordinal)) return true;
            return false;
        }

        private static string LotText(Sims3.Gameplay.Core.Lot lot)
        {
            if (lot == null) return "a lot";
            string name = null;
            try { name = lot.Name; } catch { }
            if (name == null || name.Length == 0) try { name = lot.Address; } catch { }
            return name != null && name.Length > 0 ? name : "a lot";
        }

        private static string CleanName(string text)
        {
            if (text == null) return "";
            text = text.Replace('|', ' ').Replace(',', ' ').Replace('\n', ' ').Replace('\r', ' ');
            return text.Length > 30 ? text.Substring(0, 30) : text;
        }

        // "C|INVITE|kind|fromSim|toHousehold|toSim|lotId|fromName|toName" for the server, which hands it to the Sim's owner.
        // safetyNet: the game kept pushing the puppet; ask at most once every few minutes.
        private static void SendInvite(string kind, Sims3.Gameplay.Actors.Sim from, Sims3.Gameplay.CAS.SimDescription to, Sims3.Gameplay.Core.Lot lot, bool safetyNet)
        {
            if (from == null || from.SimDescription == null || to == null || to.Household == null) return;
            string key = kind + "|" + from.SimDescription.SimDescriptionId + "|" + to.SimDescriptionId;
            if (sInvitesOut.ContainsKey(key)) return;   // still waiting for the answer to the same invite
            DateTime last;
            if (safetyNet && sInviteRecent.TryGetValue(key, out last) && (DateTime.Now - last).TotalSeconds < kInviteRepeatSeconds) return;

            InviteOut wait = new InviteOut();
            wait.At = DateTime.Now;
            wait.LotId = lot != null ? lot.LotId : 0;
            wait.ToName = to.FullName;
            sInvitesOut[key] = wait;
            sInviteRecent[key] = DateTime.Now;

            Mailbox.QueueAction("C|INVITE|" + kind + "|" + from.SimDescription.SimDescriptionId + "|" + to.Household.HouseholdId + "|"
                + to.SimDescriptionId + "|" + wait.LotId + "|" + CleanName(from.SimDescription.FullName) + "|" + CleanName(to.FullName));
            string what = kind == "chat" ? "a chat on the phone" : kind == "party" ? "the party" : "coming over";
            Notify(to.FullName + " is another player's Sim: asking their player about " + what + " (Yes / No on their PC).");
        }

        // The inviter waited long enough: no answer counts as no.
        private static void ExpireInvites()
        {
            if (sInvitesOut.Count == 0) return;
            System.Collections.Generic.List<string> late = new System.Collections.Generic.List<string>();
            foreach (System.Collections.Generic.KeyValuePair<string, InviteOut> pair in sInvitesOut)
                if ((DateTime.Now - pair.Value.At).TotalSeconds > kInviteWaitSeconds) late.Add(pair.Key);
            foreach (string key in late)
            {
                Notify("No answer from " + sInvitesOut[key].ToName + "'s player, so that's a no.");
                sInvitesOut.Remove(key);
            }
        }

        private static bool IsAllowedCall(ulong callerId, ulong receiverId)
        {
            string key = callerId + "|" + receiverId;
            DateTime until;
            if (!sAllowedCalls.TryGetValue(key, out until)) return false;
            if (DateTime.Now > until) { sAllowedCalls.Remove(key); return false; }
            return true;
        }

        // Owner's side: "INVITE|player|kind|fromSim|toSim|lotId|fromName|toName" from the server. Asked one at a time.
        private static void OnInvite(string rest)
        {
            if (sInviteOffers.Count >= 6) return;   // nobody needs that many questions at once
            sInviteOffers.Add(rest);
            sInviteOfferTimes.Add(DateTime.Now);
        }

        // Owner's side: the Yes / No question. Yes: our own Sim drops what it's doing and goes (or takes the call).
        private static void AskInvite()
        {
            try
            {
                if (sInviteOffers.Count == 0) return;
                string offer = sInviteOffers[0];
                DateTime came = sInviteOfferTimes[0];
                sInviteOffers.RemoveAt(0);
                sInviteOfferTimes.RemoveAt(0);

                string[] p = offer.Split('|');   // player|kind|fromSim|toSim|lotId|fromName|toName
                if (p.Length < 7) return;
                string player = p[0];
                string kind = p[1];
                ulong fromId, toId, lotId;
                if (!ulong.TryParse(p[2], out fromId) || !ulong.TryParse(p[3], out toId) || !ulong.TryParse(p[4], out lotId)) return;
                string fromName = p[5];

                Sims3.Gameplay.CAS.SimDescription mine = Sims3.Gameplay.CAS.SimDescription.Find(toId);
                if (mine == null || mine.Household != Sims3.Gameplay.CAS.Household.ActiveHousehold)
                {
                    AnswerInvite(player, false, kind, p[2], p[3], p[6]);   // not ours to answer (any more)
                    return;
                }

                Sims3.Gameplay.Core.Lot lot = lotId != 0 ? Sims3.Gameplay.Core.LotManager.GetLot(lotId) : null;
                string question;
                if (kind == "chat")
                    question = fromName + " (" + player + ") is calling " + mine.FullName + " for a chat on the phone. Pick up?\n"
                        + "Yes: " + mine.FirstName + " drops what they're doing and takes the call.";
                else if (kind == "party")
                    question = fromName + " (" + player + ") invites " + mine.FullName + " to a party at " + LotText(lot) + ". Go now?\n"
                        + "Yes: " + mine.FirstName + " drops what they're doing and heads over.";
                else
                    question = fromName + " (" + player + ") invites " + mine.FullName + " to come over to " + LotText(lot) + ". Go now?\n"
                        + "Yes: " + mine.FirstName + " drops what they're doing and heads over.";

                bool yes = TwoButtonDialog.Show(question, "Yes", "No");
                if (yes && (DateTime.Now - came).TotalSeconds > kInviteAnswerSeconds)
                {
                    Notify("Too late: the invite ran out after " + (int)kInviteAnswerSeconds + " seconds. " + fromName + " was told no.");
                    yes = false;
                }
                if (yes)
                {
                    string why = AcceptInvite(kind, mine, fromId, lot);
                    if (why != null) { Notify("Couldn't accept the invite: " + why); yes = false; }
                }
                AnswerInvite(player, yes, kind, p[2], p[3], mine.FullName);
            }
            catch (Exception ex) { ShowError(ex); }
            finally { sInviteTaskOpen = false; }
        }

        // "C|INVITEANS|inviter|yes/no|kind|fromSim|toSim|toName": the server passes it back to the inviter.
        private static void AnswerInvite(string player, bool yes, string kind, string fromSim, string toSim, string toName)
        {
            Mailbox.QueueAction("C|INVITEANS|" + player + "|" + (yes ? "yes" : "no") + "|" + kind + "|" + fromSim + "|" + toSim + "|" + CleanName(toName));
        }

        // Owner's side, after Yes. Returns null when it's done, otherwise why not.
        private static string AcceptInvite(string kind, Sims3.Gameplay.CAS.SimDescription mine, ulong fromId, Sims3.Gameplay.Core.Lot lot)
        {
            Sims3.Gameplay.Actors.Sim sim = mine.CreatedSim;
            if (sim == null || sim.HasBeenDestroyed || sim.InteractionQueue == null) return mine.FirstName + " isn't in the world right now";

            if (kind == "chat")
            {
                Sims3.Gameplay.CAS.SimDescription caller = Sims3.Gameplay.CAS.SimDescription.Find(fromId);
                if (caller == null) return "the caller isn't in this save";
                sim.InteractionQueue.CancelAllInteractions();
                return PushChatCall(sim, caller);
            }

            if (lot == null) return "that lot isn't in this save";
            sim.InteractionQueue.CancelAllInteractions();
            if (sim.LotCurrent == lot) return null;   // already there

            Sims3.Gameplay.Interactions.InteractionDefinition go;
            if (!lot.IsResidentialLot) go = Sims3.Gameplay.Core.GoToCommunityLot.Singleton;
            else if (lot == sim.LotHome) go = Sims3.Gameplay.Core.GoToLot.Singleton;
            else
            {
                // The game's own "invited over": the visit lets them in without knocking and waiting at the door.
                if (sim.SocialComponent != null) sim.SocialComponent.SetInvitedOver(lot);
                go = Sims3.Gameplay.Core.VisitLot.Singleton;
            }
            Sims3.Gameplay.Interactions.InteractionInstance trip = go.CreateInstance(lot, sim,
                new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected), false, true);
            if (trip == null || !sim.InteractionQueue.Add(trip)) return "the game wouldn't send " + mine.FirstName + " there";
            return null;   // our normal sync sends this trip to the other PCs, where the puppet follows
        }

        // Our Sim phones the other one for a chat: the game's own direct call (as from the relationship panel), on the Sim's phone.
        private static string PushChatCall(Sims3.Gameplay.Actors.Sim sim, Sims3.Gameplay.CAS.SimDescription other)
        {
            Sims3.Gameplay.Objects.Electronics.Phone phone = sim.Inventory != null ? sim.Inventory.Find<Sims3.Gameplay.Objects.Electronics.Phone>() : null;
            if (phone == null) return sim.SimDescription.FirstName + " has no phone";

            Type chat = typeof(Sims3.Gameplay.Objects.Electronics.Phone).GetNestedType("CallChat",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
            if (chat == null) return "the game has no phone chat call";
            System.Reflection.MethodInfo create = null;
            foreach (System.Reflection.MethodInfo m in chat.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                if (m.Name == "CreateDirectCall" && m.GetParameters().Length == 1) { create = m; break; }
            if (create == null) return "the game has no direct phone chat";

            Sims3.Gameplay.Interactions.InteractionDefinition definition = create.Invoke(null, new object[] { other }) as Sims3.Gameplay.Interactions.InteractionDefinition;
            if (definition == null) return "the game wouldn't make the call";
            Sims3.Gameplay.Interactions.InteractionInstance call = definition.CreateInstance(phone, sim,
                new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected), false, true);
            if (call == null) return "the game wouldn't make the call";
            sAllowedCalls[sim.SimDescription.SimDescriptionId + "|" + other.SimDescriptionId] = DateTime.Now.AddSeconds(120);   // so our own check lets it through
            if (!sim.InteractionQueue.Add(call)) return "the game wouldn't make the call";
            return null;
        }

        // Inviter's side: "INVITEANS|yes/no/gone|kind|fromSim|toSim|toName|owner" from the server.
        private static void OnInviteAnswer(string rest)
        {
            string[] p = rest.Split('|');
            if (p.Length < 5) return;
            string answer = p[0];
            string kind = p[1];
            string toName = p[4];
            string owner = p.Length > 5 ? p[5] : "";
            string key = kind + "|" + p[2] + "|" + p[3];
            InviteOut wait;
            bool waiting = sInvitesOut.TryGetValue(key, out wait);
            sInvitesOut.Remove(key);
            if (wait != null && wait.ToName != null && wait.ToName.Length > 0) toName = wait.ToName;

            if (answer == "gone") { Notify(toName + "'s player isn't in the game right now, so no."); return; }
            if (answer != "yes")
            {
                Notify(toName + (owner.Length > 0 ? " (" + owner + ")" : "") + " declined"
                    + (kind == "chat" ? " the call." : kind == "party" ? " the party invite." : " the invite."));
                return;
            }

            ulong fromId, toId;
            if (!ulong.TryParse(p[2], out fromId) || !ulong.TryParse(p[3], out toId)) return;
            if (kind == "chat")
            {
                Sims3.Gameplay.Actors.Sim caller = FindSim(fromId);
                Sims3.Gameplay.CAS.SimDescription other = Sims3.Gameplay.CAS.SimDescription.Find(toId);
                string why = caller != null && other != null ? PushChatCall(caller, other) : "the Sims aren't both in the world";
                Notify(why == null ? toName + " picked up: chatting on the phone." : toName + " picked up, but the call couldn't start here: " + why);
                return;
            }

            // Here too, the puppet counts as invited, so the game lets it in when it arrives.
            Sims3.Gameplay.Actors.Sim puppet = FindSim(toId);
            Sims3.Gameplay.Core.Lot lot = waiting && wait.LotId != 0 ? Sims3.Gameplay.Core.LotManager.GetLot(wait.LotId) : null;
            if (puppet != null && lot != null && puppet.SocialComponent != null) puppet.SocialComponent.SetInvitedOver(lot);
            Notify(toName + (kind == "party" ? " is coming to the party." : " is coming over."));
        }
    }
}
