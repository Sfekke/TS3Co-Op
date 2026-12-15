using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // Owner side, every 1.5 seconds: where each of our Sims stands. "P|simId:x;y;z:m|simId:x;y;z:m..." with m = 1 while it walks
        // or drives (then the other side never corrects it: it's on its way), 0 when it stands, sits or does something in place.
        // About 45 characters per Sim, so 4 fit in one line; a bigger household simply takes two lines.
        private static void SendPositions()
        {
            if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;
            if (Mailbox.PendingCount >= 4) return;   // the bridge is behind (or not running): positions wait, actions go first
            Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            if (household == null) return;
            string line = "P";
            foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
            {
                Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                if (sim == null || sim.HasBeenDestroyed || !sim.InWorld) continue;
                // At work, school or a shop the game hides the Sim inside the building: that position means nothing.
                if (sim.Posture is Sims3.Gameplay.ActorSystems.InRabbitHolePosture) continue;
                string entry = "|" + sd.SimDescriptionId + ":" + PointText(sim.Position) + ":" + (sim.IsRouting ? "1" : "0");
                if (line.Length + entry.Length > Mailbox.MaxActionText)
                {
                    Mailbox.QueueAction(line);
                    line = "P";
                }
                line += entry;
            }
            if (line.Length > 1) Mailbox.QueueAction(line);
        }

        // Puppet side: a "P|..." line from the other player. Each puppet in it gets checked. Never while our clock is being corrected
        // or a save transfer holds everyone, and not in the first 3 seconds after a replay started (it's about to walk somewhere).
        private static void CheckPositions(string text)
        {
            if (sHold || !ReplaySafeNow()) return;
            string[] entries = text.Split('|');
            for (int i = 1; i < entries.Length; i++)
            {
                string[] p = entries[i].Split(':');
                ulong simId;
                Sims3.SimIFace.Vector3 spot;
                if (p.Length != 3 || !ulong.TryParse(p[0], out simId) || !ParsePoint(p[1], out spot)) continue;   // never trust what comes in from outside
                CheckPuppetPosition(simId, spot, p[2] == "1");
            }
        }

        // One puppet. Only when it stands idle (nothing queued, not walking, no replay waiting for it) more than kDriftMeters from where
        // its owner's Sim stands still, twice in a row: walk it back, or teleport when it's far, on another lot, or walking didn't work.
        // A busy puppet is never touched: whatever replay it runs will take it where the owner's Sim went.
        private static void CheckPuppetPosition(ulong simId, Sims3.SimIFace.Vector3 spot, bool ownerMoving)
        {
            if (!sPuppets.ContainsKey(simId)) return;   // only puppets: never a Sim we play ourselves
            Sims3.Gameplay.Actors.Sim puppet = FindSim(simId);
            if (puppet == null || !puppet.InWorld || puppet.InteractionQueue == null) return;

            // Arrived where a replayed trip took it: let it in now (greeting it before the trip makes Visit Lot refuse).
            Sims3.Gameplay.Core.Lot greetLot;
            if (sGreetOnArrival.TryGetValue(simId, out greetLot) && puppet.LotCurrent == greetLot)
            {
                LetPuppetIn(puppet, greetLot);
                sGreetOnArrival.Remove(simId);
            }

            // A replay just started for this puppet: it's about to move, leave it alone for a moment. (Per puppet: one busy
            // puppet's replays used to block the corrections for everyone.)
            DateTime started;
            if (sReplayStartedFor.TryGetValue(simId, out started) && (DateTime.Now - started).TotalSeconds < 3.0) return;

            // The owner's Sim stands on another lot than the puppet (arrived after a trip, Visit, invite...): put the puppet there
            // promptly instead of slow walk corrections.
            Sims3.Gameplay.Core.Lot ownerLot = Sims3.Gameplay.Core.LotManager.GetLotAtPoint(spot);
            if (!ownerMoving && ownerLot != null && ownerLot != Sims3.Gameplay.Core.LotManager.GetWorldLot() && ownerLot != puppet.LotCurrent
                && !(puppet.Posture is Sims3.Gameplay.ActorSystems.InRabbitHolePosture))
            {
                PutOnOwnersLot(puppet, simId, spot, ownerLot);
                return;
            }
            sOtherLotSince.Remove(simId);

            bool busy = ownerMoving || puppet.IsRouting || puppet.InteractionQueue.Count > 0 || ReplayWaiting(simId)
                || puppet.Posture is Sims3.Gameplay.ActorSystems.InRabbitHolePosture;
            float drift = (puppet.Position - spot).Length();
            if (busy || drift <= kDriftMeters)
            {
                sDriftStrikes[simId] = 0;
                if (!busy) sWalksTried[simId] = 0;   // it's where it should be: start fresh
                return;
            }

            // Seen in the wrong place. Once could be the moment before it starts walking; twice, 2+ seconds apart, it really is wrong.
            DateTime now = DateTime.Now;
            DateTime seen;
            if (sDriftSeenAt.TryGetValue(simId, out seen) && (now - seen).TotalSeconds < kStrikeSeconds) return;
            sDriftSeenAt[simId] = now;
            int strikes;
            sDriftStrikes.TryGetValue(simId, out strikes);
            strikes++;
            sDriftStrikes[simId] = strikes;
            if (strikes < 2) return;
            DateTime lastFix;
            if (sLastFixAt.TryGetValue(simId, out lastFix) && (now - lastFix).TotalSeconds < kFixWaitSeconds) return;

            sLastFixAt[simId] = now;
            sDriftStrikes[simId] = 0;
            int walks;
            sWalksTried.TryGetValue(simId, out walks);
            Sims3.Gameplay.Core.Lot spotLot = Sims3.Gameplay.Core.LotManager.GetLotAtPoint(spot);
            bool otherLot = spotLot != puppet.LotCurrent;
            LetPuppetIn(puppet, spotLot);   // the owner's Sim is in there, so the puppet may go in too
            bool teleport = drift > kSnapMeters || walks >= kWalkTries || (otherLot && drift > kOtherLotWalkMeters);
            string done;
            if (teleport) done = TeleportPuppet(puppet, spot);
            else
            {
                sWalksTried[simId] = walks + 1;
                done = WalkPuppet(puppet, spot);
            }
            if (kShowDriftPopups)
                Notify("TS3Co-Op: " + puppet.SimDescription.FullName + " was " + drift.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)
                    + " m off" + (otherLot ? " (another lot)" : "") + ": " + done);
        }

        // Go Here, like a click on the ground, picked for where OUR puppet stands (same lot or other lot).
        private static string WalkPuppet(Sims3.Gameplay.Actors.Sim puppet, Sims3.SimIFace.Vector3 spot)
        {
            Sims3.Gameplay.Interactions.InteractionInstance walk = MakeGroundInteraction(Sims3.Gameplay.Core.Terrain.GoHere.GetSingleton(puppet, spot), puppet, spot);
            if (walk != null && puppet.InteractionQueue.Add(walk)) return "walking back";
            if (walk != null) sReplayedGroups.Remove(walk.GroupId);
            return TeleportPuppet(puppet, spot);   // the game won't even try the walk: teleport right away
        }

        // The game's own "Teleport Me Here" (no sparkles, the Sim fades out and in). If the game ever refuses it,
        // set the puppet down there directly: it stands idle, so nothing is interrupted.
        private static string TeleportPuppet(Sims3.Gameplay.Actors.Sim puppet, Sims3.SimIFace.Vector3 spot)
        {
            Sims3.Gameplay.Interactions.InteractionInstance teleport = MakeGroundInteraction(new Sims3.Gameplay.Core.Terrain.TeleportMeHere.Definition(false), puppet, spot);
            if (teleport != null && puppet.InteractionQueue.Add(teleport)) return "teleported";
            if (teleport != null) sReplayedGroups.Remove(teleport.GroupId);
            puppet.SetPosition(spot);
            return "set down there";
        }

        private static System.Collections.Generic.Dictionary<ulong, DateTime> sOtherLotSince =
            new System.Collections.Generic.Dictionary<ulong, DateTime>();   // puppet -> since when its owner stands on another lot

        // The owner's Sim stands still on another lot. Seen twice (lines can be old): an idle puppet is teleported there. One
        // that's still busy (on its way, or a replay running) gets kArriveGraceSeconds to get there itself, then it's teleported too.
        private static void PutOnOwnersLot(Sims3.Gameplay.Actors.Sim puppet, ulong simId, Sims3.SimIFace.Vector3 spot, Sims3.Gameplay.Core.Lot ownerLot)
        {
            DateTime now = DateTime.Now;
            DateTime since;
            if (!sOtherLotSince.TryGetValue(simId, out since)) { sOtherLotSince[simId] = now; return; }
            double waited = (now - since).TotalSeconds;
            if (waited < kStrikeSeconds) return;
            bool busy = puppet.IsRouting || puppet.InteractionQueue.Count > 0 || ReplayWaiting(simId);
            if (busy && waited < kArriveGraceSeconds) return;
            DateTime lastFix;
            if (sLastFixAt.TryGetValue(simId, out lastFix) && (now - lastFix).TotalSeconds < kFixWaitSeconds) return;

            sLastFixAt[simId] = now;
            sOtherLotSince.Remove(simId);
            sDriftStrikes[simId] = 0;
            sWalksTried[simId] = 0;
            if (puppet.InteractionQueue.Count > 0) puppet.InteractionQueue.CancelAllInteractions();   // whatever it does over here is stale
            LetPuppetIn(puppet, ownerLot);
            sGreetOnArrival.Remove(simId);
            string done = TeleportPuppet(puppet, spot);
            if (kShowDriftPopups)
                Notify("TS3Co-Op: " + puppet.SimDescription.FullName + "'s owner is on " + LotText(ownerLot) + ": " + done + " there.");
        }
    }
}
