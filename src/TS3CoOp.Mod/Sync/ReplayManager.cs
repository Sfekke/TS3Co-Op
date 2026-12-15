using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // "AC|actor|sender's interaction Id": the other player cancelled it. Still waiting in our line: drop it there.
        // Already queued on the puppet: cancel it there, the same call as the player clicking it away.
        private static void CancelReplay(string text)
        {
            string[] p = text.Split('|');
            ulong actorId;
            if (p.Length != 3 || !ulong.TryParse(p[1], out actorId)) return;   // never trust what comes in from outside
            string key = p[1] + ":" + p[2];

            for (int i = 0; i < sReplayQueue.Count; i++)
            {
                string[] q = sReplayQueue[i].Split('|');
                if (q.Length >= 8 && q[1] + ":" + q[7] == key)   // A3 has 8 parts, A4 has 9; the Id is part 7 in both
                {
                    sReplayQueue.RemoveAt(i);
                    sReplayQueueTimes.RemoveAt(i);
                    return;
                }
            }

            for (int i = 0; i < sRetryLines.Count; i++)
            {
                string[] q = sRetryLines[i].Split('|');
                if (q.Length >= 8 && q[1] + ":" + q[7] == key)   // refused once and waiting for another try: forget it
                {
                    sRetryFirst.Remove(sRetryLines[i]);
                    sRetryLines.RemoveAt(i);
                    sRetryAt.RemoveAt(i);
                    return;
                }
            }

            Sims3.Gameplay.Interactions.InteractionInstance replay;
            if (!sReplayedBySender.TryGetValue(key, out replay)) return;   // already finished, or never replayed
            sReplayedBySender.Remove(key);
            Sims3.Gameplay.Actors.Sim actor = FindSim(actorId);
            if (actor == null || actor.InteractionQueue == null || !actor.InteractionQueue.HasInteraction(replay)) return;
            actor.InteractionQueue.CancelInteraction(replay.Id);
        }

        // Replays only start while our clock matches the host's (or the host is away and we just run).
        // The host follows nobody, so it may always replay.
        private static bool ReplaySafeNow()
        {
            if (Mailbox.ReadInt(Mailbox.FollowSeqOffset) == 0) return true;
            return sSyncMode == Mailbox.SyncInStep || sSyncMode == Mailbox.SyncHostAway;
        }

        private static void ReplayInteraction(string text)
        {
            // Never trust what comes in from outside: check the shape before using any of it.
            // A2 = 7 parts, A3 = A2 plus the sender's interaction Id, A4 = A3 plus a point ("x;y;z" or "").
            string[] parts = text.Split('|');
            bool a6 = parts.Length == 10 && parts[0] == "A6";   // A4 plus the object hint "lot;x;y;z;inst.type.group;TypeName" for "o" targets
            bool a5 = parts.Length == 10 && parts[0] == "A5";   // A4 plus the inventory hint for "i" targets
            bool a4 = a5 || a6 || (parts.Length == 9 && parts[0] == "A4");
            bool a3 = a4 || (parts.Length == 8 && parts[0] == "A3");
            if (!a3 && (parts.Length != 7 || parts[0] != "A2")) { ShowReplayProblem("unknown message", text); return; }
            string senderKey = a3 ? parts[1] + ":" + parts[7] : null;

            ulong actorId;
            ulong targetId;
            if (!ulong.TryParse(parts[1], out actorId) || !ulong.TryParse(parts[3], out targetId))
            {
                ShowReplayProblem("bad ID", text);
                return;
            }
            string kind = parts[2];
            string how = parts[4];
            string definitionName = parts[5];
            string variant = parts[6];
            Sims3.SimIFace.Vector3 point = Sims3.SimIFace.Vector3.Invalid;
            bool hasPoint = a4 && parts[8].Length > 0;
            if (hasPoint && !ParsePoint(parts[8], out point)) { ShowReplayProblem("bad point", text); return; }

            // The actor is the other player's Sim, so on our PC it's a puppet.
            Sims3.Gameplay.Actors.Sim actor = FindSim(actorId);
            if (actor == null) { ShowReplayProblem("Sim isn't in our world right now", text); return; }

            Sims3.Gameplay.Interfaces.IGameObject target;
            if (kind == "s")
            {
                target = FindSim(targetId);
                if (hasPoint) target = BringTownie(targetId, target as Sims3.Gameplay.Actors.Sim, point);   // "Get to Know" a townie that isn't here
                if (target == null) { ShowReplayProblem("Sim isn't in our world right now", text); return; }
            }
            else if (kind == "o")
            {
                target = ResolveObject(targetId, a6 ? parts[9] : null);
                if (target == null) { ShowReplayProblem("object not found", text); return; }
            }
            else if (kind == "i")
            {
                // An item in the actor's inventory: the puppet's own copy (one is made if it has none).
                SyncLog("A5i recv " + (a5 ? parts[9] : "(no hint, not A5)") + " " + definitionName);
                target = a5 ? FindInventoryTarget(actor, parts[9]) : null;
                if (target == null) { SyncLog("A5i apply fail: the puppet has no such item and none could be made"); ShowReplayProblem("the puppet has no such inventory item", text); return; }
                SyncLog("A5i target ok: " + target.GetType().Name + (target.InInventory ? " in inventory" : ""));
            }
            else if (kind == "t")
            {
                target = Sims3.Gameplay.Core.Terrain.Singleton;
                if (target == null || !hasPoint) { ShowReplayProblem("no ground or no point", text); return; }
            }
            else if (kind == "l")
            {
                target = Sims3.Gameplay.Core.LotManager.GetLot(targetId);
                if (target == null) { ShowReplayProblem("lot not found", text); return; }
            }
            else
            {
                ShowReplayProblem("unknown target kind", text);
                return;
            }

            // An interaction that opens CAS or a shopping screen would pull us into that screen too. Walk over instead.
            if (OpensMode(definitionName))
            {
                WalkInstead(actor, target);
                return;
            }

            Sims3.Gameplay.Interactions.InteractionDefinition definition;
            if (variant.Length > 0 && definitionName == typeof(Sims3.Gameplay.Socializing.SocialInteractionA.Definition).FullName)
                // The same way the game itself makes a social from code, e.g. "Chat" at the door.
                definition = new Sims3.Gameplay.Socializing.SocialInteractionA.Definition(variant, new string[0], null, false);
            else if (kind == "t" && (definitionName == kGoHereSameLot || definitionName == kGoHereOtherLot))
                // Same-lot or other-lot depends on where OUR puppet stands, which may differ from the sender's Sim. Let the game pick.
                definition = Sims3.Gameplay.Core.Terrain.GoHere.GetSingleton(actor, point);
            else
            {
                definition = FindDefinition(actor, target, definitionName, variant);
                if (definition == null && (kind == "t" || kind == "l") && variant.Length == 0)
                    definition = FindStaticDefinition(definitionName);   // ground menus depend on the click, so ask the type itself
            }
            // A trip to another lot (Visit, Go To Lot, Go Home...). Visit Lot refuses a Sim already greeted on that lot, and the
            // puppet's greetings can differ from its owner's, so a trip the game won't take as it is becomes a plain Go To Lot.
            Sims3.Gameplay.Core.Lot tripLot = kind == "l" && IsLotTripName(definitionName) ? target as Sims3.Gameplay.Core.Lot : null;
            if (tripLot != null)
            {
                if (actor.LotCurrent == tripLot || HasTripTo(actor, tripLot)) return;   // already there, or already on its way
                if (definition == null || (definition is Sims3.Gameplay.Core.VisitLot.Definition && actor.IsGreetedOnLot(tripLot)))
                    definition = PlainTrip(tripLot);
            }
            if (definition == null) { ShowReplayProblem("no matching interaction", text); return; }

            // The game pushed this on the other PC ("2"); ours may well have pushed the same on the puppet already. Don't double it.
            if (how == "2" && actor.InteractionQueue.HasInteractionOfType(definition))
            {
                ShowReplayProblem("the puppet already has this one", text);
                return;
            }

            // Exactly what a click does: user-directed priority, not autonomous, cancellable by the player, plus the clicked point
            // when there is one (Go Here reads its destination from it).
            Sims3.SimIFace.GameObjectHit hit = hasPoint && kind != "s"   // a Sim's point is only where it stood, not a click
                ? Sims3.Gameplay.Interactions.InteractionInstance.CreateFakeGameObjectHit(point)
                : Sims3.SimIFace.GameObjectHit.NoHit;
            // The game calls "on failure" whenever it ends without finishing: a failed route, bumped, or cancelled. A cancel from the
            // other player first removes it from sReplayedBySender, so only the unexpected endings show a popup.
            bool[] queued = new bool[1];
            Sims3.Gameplay.Autonomy.IopWithCallbacks pair = new Sims3.Gameplay.Autonomy.IopWithCallbacks(definition, target, null, null,
                delegate(Sims3.Gameplay.Actors.Sim s, float x)
                {
                    if (queued[0] && (senderKey == null || sReplayedBySender.ContainsKey(senderKey)))
                        ShowReplayProblem("the puppet stopped before finishing (no route, or the game ended it)", text);
                });
            Sims3.Gameplay.Interactions.InteractionInstanceParameters parameters = new Sims3.Gameplay.Interactions.InteractionInstanceParameters(
                pair, actor, new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected),
                false, true, hit);
            Sims3.Gameplay.Interactions.InteractionInstance instance = definition.CreateInstanceFromParameters(ref parameters);
            if (instance == null) { ShowReplayProblem("couldn't create it", text); return; }

            // The owner's Sim may go where this one does, so the puppet may too: greeted on that lot here, like it is there.
            Sims3.Gameplay.Core.Lot where = kind == "t" ? Sims3.Gameplay.Core.LotManager.GetLotAtPoint(point)
                : (kind == "l" ? target as Sims3.Gameplay.Core.Lot : target.LotCurrent);
            // Not before a trip: greeting it first makes Visit Lot refuse. It's let in once it gets there (CheckPuppetPosition).
            if (tripLot == null) LetPuppetIn(actor, where);
            else sGreetOnArrival[actorId] = tripLot;

            sReplayedGroups[instance.GroupId] = true;   // before Add, so CheckSimInteraction never sends it back
            bool added = actor.InteractionQueue.Add(instance);
            if (!added && tripLot != null && definition != PlainTrip(tripLot))
            {
                // The game refused the trip as it was: try the plain Go To Lot (its test only checks "not there yet").
                sReplayedGroups.Remove(instance.GroupId);
                Sims3.Gameplay.Interactions.InteractionInstance plain = PlainTrip(tripLot).CreateInstance(tripLot, actor,
                    new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected), false, true);
                if (plain != null)
                {
                    instance = plain;
                    sReplayedGroups[instance.GroupId] = true;
                    added = actor.InteractionQueue.Add(instance);
                }
            }
            if (!added)
            {
                sReplayedGroups.Remove(instance.GroupId);
                if (tripLot != null)
                {
                    ShowReplayProblem("the game refused the trip; the puppet is put on that lot when its owner gets there", text);
                    return;
                }
                // Often the puppet just isn't there yet: still getting into the pool, still walking over. Swim Around, for one,
                // tests "already in this pool". Start the way in ourselves when we know one, and try again for a few seconds.
                bool busy = actor.IsRouting || actor.InteractionQueue.Count > 0;
                string entry = PushEntryFirst(actor, target, definitionName);
                if ((busy || entry != null) && ScheduleRetry(text)) return;
                sRetryFirst.Remove(text);
                ShowReplayProblem("the game refused it (its test failed; puppet posture " + PostureName(actor)
                    + (entry != null ? ", tried " + entry + " first" : "") + ")", text);
            }
            else
            {
                sRetryFirst.Remove(text);
                queued[0] = true;
                sReplayStartedFor[actorId] = DateTime.Now;   // position sync leaves this puppet alone for a moment
                sReplayStartedAt = DateTime.Now;   // no speed corrections for a second while it starts
                if (senderKey != null)
                {
                    if (sReplayedBySender.Count > 128) sReplayedBySender.Clear();   // old ones are long finished; never let it grow without end
                    sReplayedBySender[senderKey] = instance;   // so a cancel from the other player finds it
                }
            }
        }

        // ---- Position sync ----

        // A refused replay gets another try in a second, until kRetrySeconds after the first refusal. False = give up now.
        private static bool ScheduleRetry(string text)
        {
            DateTime now = DateTime.Now;
            DateTime first;
            if (!sRetryFirst.TryGetValue(text, out first))
            {
                if (sRetryFirst.Count > 64) sRetryFirst.Clear();   // never let it grow without end
                first = now;
                sRetryFirst[text] = now;
            }
            if ((now - first).TotalSeconds > kRetrySeconds || sRetryLines.Count >= 16) { sRetryFirst.Remove(text); return false; }
            sRetryLines.Add(text);
            sRetryAt.Add(now.AddSeconds(1.0));
            return true;
        }

        // The way into the object an interaction needs to be in. A pool: Get In Pool (Swim Around, Swim Here and friends test
        // "already swimming in this pool"). Anything else: the object's own "GetIn..." interaction, if it offers one.
        // Returns what we started, or null. Marked as a replay, so it's never sent back.
        private static string PushEntryFirst(Sims3.Gameplay.Actors.Sim actor, Sims3.Gameplay.Interfaces.IGameObject target, string definitionName)
        {
            Sims3.Gameplay.Abstracts.GameObject obj = target as Sims3.Gameplay.Abstracts.GameObject;
            if (obj == null || target is Sims3.Gameplay.Actors.Sim || target is Sims3.Gameplay.Core.Terrain || target is Sims3.Gameplay.Core.Lot) return null;
            if (actor.Posture != null && actor.Posture.Container == target) return null;   // already in it: the refusal is something else
            if (definitionName.IndexOf("GetIn", StringComparison.Ordinal) >= 0) return null;   // that IS the way in
            Sims3.Gameplay.Interactions.InteractionDefinition entry = null;
            bool skinny = definitionName.IndexOf("SkinnyDip", StringComparison.Ordinal) >= 0;
            if (obj is Sims3.Gameplay.Pools.Pool) entry = skinny ? Sims3.Gameplay.Pools.GetInPool.SkinnyDipSingleton : Sims3.Gameplay.Pools.GetInPool.Singleton;
            else
            {
                foreach (Sims3.Gameplay.Autonomy.InteractionObjectPair pair in obj.GetAllInteractionsForActor(actor))
                {
                    if (pair.InteractionDefinition == null || (pair.Target != null && pair.Target != target)) continue;
                    string name = pair.InteractionDefinition.GetType().FullName;
                    if ((name.IndexOf(".GetIn", StringComparison.Ordinal) < 0 && name.IndexOf("+GetIn", StringComparison.Ordinal) < 0)
                        || name.IndexOf("GetOut", StringComparison.Ordinal) >= 0) continue;
                    if (!skinny && name.IndexOf("SkinnyDip", StringComparison.Ordinal) >= 0) continue;
                    entry = pair.InteractionDefinition;
                    break;
                }
            }
            if (entry == null) return null;
            if (actor.InteractionQueue.HasInteractionOfType(entry)) return entry.GetType().Name;   // already on its way in
            Sims3.Gameplay.Autonomy.IopWithCallbacks iop = new Sims3.Gameplay.Autonomy.IopWithCallbacks(entry, target, null, null, null);
            Sims3.Gameplay.Interactions.InteractionInstanceParameters parameters = new Sims3.Gameplay.Interactions.InteractionInstanceParameters(
                iop, actor, new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected),
                false, true, Sims3.SimIFace.GameObjectHit.NoHit);
            Sims3.Gameplay.Interactions.InteractionInstance instance = entry.CreateInstanceFromParameters(ref parameters);
            if (instance == null) return null;
            sReplayedGroups[instance.GroupId] = true;
            if (actor.InteractionQueue.Add(instance)) { sReplayStartedAt = DateTime.Now; return entry.GetType().Name; }
            sReplayedGroups.Remove(instance.GroupId);
            return null;
        }

        // A puppet goes where its owner's Sim goes. On a residential lot that isn't its home it needs to be "greeted" there, or
        // the game keeps it out of the house (it recalculates the rooms it may enter). The owner's game already let its Sim in,
        // so we do the same here. It's saved with the household, like a normal greeting.
        private static void LetPuppetIn(Sims3.Gameplay.Actors.Sim puppet, Sims3.Gameplay.Core.Lot lot)
        {
            if (puppet == null || lot == null || puppet.SimDescription == null) return;
            if (!sPuppets.ContainsKey(puppet.SimDescription.SimDescriptionId)) return;
            if (lot == Sims3.Gameplay.Core.LotManager.GetWorldLot() || !lot.IsResidentialLot) return;
            if (puppet.Household == null || puppet.IsGreetedOnLot(lot)) return;
            puppet.GreetSimOnLot(lot);
        }

        // Is an interaction for this Sim still waiting in our replay line? "A4|actor|..." (A2 and A3 alike).
        private static bool ReplayWaiting(ulong simId)
        {
            string actor = "|" + simId + "|";
            foreach (string line in sReplayQueue)
                if (line.IndexOf(actor, StringComparison.Ordinal) == 2) return true;
            return false;
        }

        // A ground interaction at a point, built like a click. Low priority (below a click), so any replay that comes in replaces it
        // right away: a correction never stands in the way of the real action. Marked as ours, so it's never sent anywhere.
        private static Sims3.Gameplay.Interactions.InteractionInstance MakeGroundInteraction(Sims3.Gameplay.Interactions.InteractionDefinition definition,
            Sims3.Gameplay.Actors.Sim actor, Sims3.SimIFace.Vector3 spot)
        {
            Sims3.Gameplay.Core.Terrain ground = Sims3.Gameplay.Core.Terrain.Singleton;
            if (definition == null || ground == null) return null;
            Sims3.Gameplay.Autonomy.IopWithCallbacks pair = new Sims3.Gameplay.Autonomy.IopWithCallbacks(definition, ground, null, null, null);
            Sims3.Gameplay.Interactions.InteractionInstanceParameters parameters = new Sims3.Gameplay.Interactions.InteractionInstanceParameters(
                pair, actor, new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.NonCriticalNPCBehavior),
                false, true, Sims3.Gameplay.Interactions.InteractionInstance.CreateFakeGameObjectHit(spot));
            Sims3.Gameplay.Interactions.InteractionInstance instance = definition.CreateInstanceFromParameters(ref parameters);
            if (instance != null) sReplayedGroups[instance.GroupId] = true;
            return instance;
        }

        // The two plain Go Here definitions. OtherLotDefinition is private, so it's named by text.
        private static readonly string kGoHereSameLot = typeof(Sims3.Gameplay.Core.Terrain.GoHere.SameLotDefinition).FullName;
        private const string kGoHereOtherLot = "Sims3.Gameplay.Core.Terrain+GoHere+OtherLotDefinition";

        // Finds a definition by its type name through the static fields of the class around it, where the game keeps its
        // "Singleton"s (Terrain+GoHere+ScubaDefinition -> Terrain+GoHere.ScubaSingleton). Null if there's no such field, or several.
        private static Sims3.Gameplay.Interactions.InteractionDefinition FindStaticDefinition(string definitionName)
        {
            int plus = definitionName.LastIndexOf('+');
            if (plus <= 0) return null;
            string outerName = definitionName.Substring(0, plus);
            Sims3.Gameplay.Interactions.InteractionDefinition found = null;
            foreach (System.Reflection.Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type outer = assembly.GetType(outerName, false);
                if (outer == null) continue;
                foreach (System.Reflection.FieldInfo field in outer.GetFields(System.Reflection.BindingFlags.Static
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                {
                    if (!typeof(Sims3.Gameplay.Interactions.InteractionDefinition).IsAssignableFrom(field.FieldType)) continue;
                    Sims3.Gameplay.Interactions.InteractionDefinition d = field.GetValue(null) as Sims3.Gameplay.Interactions.InteractionDefinition;
                    if (d == null || d.GetType().FullName != definitionName) continue;
                    if (found != null && found != d) return null;   // two different singletons of one type: can't tell which
                    found = d;
                }
            }
            return found;
        }

        // True for interactions that open CAS or a shopping screen (see kModeOpeners).
        private static bool OpensMode(string definitionName)
        {
            foreach (string part in kModeOpeners)
            {
                if (definitionName.IndexOf(part) >= 0) return true;
            }
            return false;
        }

        // Instead of a screen-opening interaction: the puppet walks up to the object, so it doesn't stand around idle
        // while the other player is really at the mirror or dresser. Plan Outfit from the Sim's own menu has no object, so nothing happens.
        private static void WalkInstead(Sims3.Gameplay.Actors.Sim actor, Sims3.Gameplay.Interfaces.IGameObject target)
        {
            Sims3.Gameplay.Abstracts.GameObject obj = target as Sims3.Gameplay.Abstracts.GameObject;
            if (obj == null || target is Sims3.Gameplay.Actors.Sim) return;
            Sims3.Gameplay.Interactions.InteractionInstance walk = WalkToObject.Singleton.CreateInstance(obj, actor,
                new Sims3.Gameplay.Interactions.InteractionPriority(Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected),
                false, true);
            if (walk == null) return;
            sReplayedGroups[walk.GroupId] = true;   // so it's never sent back to the other player
            if (actor.InteractionQueue.Add(walk)) sReplayStartedAt = DateTime.Now;
            else sReplayedGroups.Remove(walk.GroupId);
        }

        // Looks through what the target offers this actor (the pie menu list) for the definition with that type name and choice.
        // Returns null if nothing matches, or if we can't tell which of several is meant, so we never replay the wrong one.
        private static Sims3.Gameplay.Interactions.InteractionDefinition FindDefinition(Sims3.Gameplay.Actors.Sim actor,
            Sims3.Gameplay.Interfaces.IGameObject target, string definitionName, string variant)
        {
            Sims3.Gameplay.Interactions.InteractionDefinition found = null;
            int matches = 0;
            foreach (Sims3.Gameplay.Autonomy.InteractionObjectPair pair in target.GetAllInteractionsForActor(actor))
            {
                if (pair.InteractionDefinition == null) continue;
                if (pair.Target != null && pair.Target != target) continue;   // belongs to some other object, like something inside this one
                if (pair.InteractionDefinition.GetType().FullName != definitionName) continue;
                if (VariantKey(pair.InteractionDefinition) != variant) continue;
                if (found == null) found = pair.InteractionDefinition;
                matches++;
            }
            if (variant.Length == 0 && matches > 1) return null;   // several same-type entries and nothing to tell them apart
            return found;
        }

        // ---- Trips to another lot (round 8) ----
        private static System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Core.Lot> sGreetOnArrival =
            new System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Core.Lot>();   // puppet -> lot it's travelling to: let it in on arrival
        private static System.Collections.Generic.Dictionary<ulong, DateTime> sReplayStartedFor =
            new System.Collections.Generic.Dictionary<ulong, DateTime>();   // puppet -> when its last replay started

        // Visit Lot (and Visit With, Visit With Date), Go To Lot, Go To Community Lot, Take Food To Lot, Go Home: all travel to a lot.
        private static bool IsLotTripName(string n)
        {
            return n.StartsWith("Sims3.Gameplay.Core.VisitLot", StringComparison.Ordinal)
                || n.StartsWith("Sims3.Gameplay.Core.GoToLot+", StringComparison.Ordinal)
                || n.StartsWith("Sims3.Gameplay.Core.GoToCommunityLot+", StringComparison.Ordinal)
                || n.StartsWith("Sims3.Gameplay.Core.TakeFoodToLot+", StringComparison.Ordinal)
                || n.StartsWith("Sims3.Gameplay.Core.GoHome+", StringComparison.Ordinal);
        }

        private static bool IsLotTrip(Sims3.Gameplay.Interactions.InteractionInstance entry)
        {
            if (entry == null || !(entry.Target is Sims3.Gameplay.Core.Lot) || entry.InteractionDefinition == null) return false;
            return IsLotTripName(entry.InteractionDefinition.GetType().FullName);
        }

        // Already queued (or running) a trip to that lot?
        private static bool HasTripTo(Sims3.Gameplay.Actors.Sim sim, Sims3.Gameplay.Core.Lot lot)
        {
            foreach (Sims3.Gameplay.Interactions.InteractionInstance entry in sim.InteractionQueue.InteractionList)
                if (entry != null && !entry.Cancelled && entry.Target == lot && IsLotTrip(entry)) return true;
            return false;
        }

        // The plain trip: Go To Lot for a home, Go To Community Lot for anything else. Both only test "not there yet".
        private static Sims3.Gameplay.Interactions.InteractionDefinition PlainTrip(Sims3.Gameplay.Core.Lot lot)
        {
            return lot.IsResidentialLot ? Sims3.Gameplay.Core.GoToLot.Singleton : Sims3.Gameplay.Core.GoToCommunityLot.Singleton;
        }
    }
}
