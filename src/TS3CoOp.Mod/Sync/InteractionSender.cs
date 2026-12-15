using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // Test: notice when a Sim in the active household starts a new interaction.
        private static void CheckInteractions()
        {
            try
            {
                // Same rule as chat: no popups during the lot picker, CAS, build/buy or a menu.
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;

                Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.ActiveHousehold;
                if (household == null) return;

                foreach (Sims3.Gameplay.CAS.SimDescription simDescription in household.SimDescriptions)
                {
                    CheckSimQueue(simDescription);
                }
            }
            catch (Exception ex)
            {
                ShowError(ex);   // our own catch, so one bad interaction can't stop the pump
            }
        }

        // Compares the Sim's queue with what we saw last pump. New entries get reported (and sent), and for the ones we sent:
        // cancelled = send a cancel. That counts both "still waiting, removed by the player" and "stopped while running".
        // An entry that simply finished needs nothing: the puppet finishes its copy on its own.
        private static void CheckSimQueue(Sims3.Gameplay.CAS.SimDescription simDescription)
        {
            if (simDescription == null) return;
            Sims3.Gameplay.Actors.Sim sim = simDescription.CreatedSim;
            if (sim == null || sim.HasBeenDestroyed || sim.InteractionQueue == null) return;   // not in the world right now

            ulong simId = simDescription.SimDescriptionId;
            System.Collections.Generic.List<ulong> seen;
            if (!sQueueSeen.TryGetValue(simId, out seen)) seen = new System.Collections.Generic.List<ulong>();
            System.Collections.Generic.List<ulong> now = new System.Collections.Generic.List<ulong>();

            foreach (Sims3.Gameplay.Interactions.InteractionInstance entry in sim.InteractionQueue.InteractionList)
            {
                if (entry == null || entry.Hidden) continue;   // hidden helpers: the queue doesn't show them either
                now.Add(entry.Id);
                if (!seen.Contains(entry.Id)) ReportNewInteraction(simDescription, entry);
                if (entry.Cancelled) SendCancel(simId, entry.Id);   // cancelled, still on its way out: tell the others right away
            }
            foreach (ulong id in seen)
            {
                if (now.Contains(id)) continue;
                Sims3.Gameplay.Interactions.InteractionInstance gone;
                if (!sSentInteractions.TryGetValue(id, out gone)) continue;
                if (gone.Cancelled) SendCancel(simId, id);
                sSentInteractions.Remove(id);
                sCancelsSent.Remove(id);
            }
            sQueueSeen[simId] = now;
        }

        // Only for interactions we sent. Our replays aren't in sSentInteractions, so cancelling one never echoes back.
        private static void SendCancel(ulong simId, ulong interactionId)
        {
            if (!sSentInteractions.ContainsKey(interactionId) || sCancelsSent.ContainsKey(interactionId)) return;
            sCancelsSent[interactionId] = true;
            Mailbox.QueueAction("AC|" + simId + "|" + interactionId);   // "AC|actor|the sender's interaction Id"
        }

        // A new entry in one of our Sims' queues: show it, and send it unless it's one of our replays.
        private static void ReportNewInteraction(Sims3.Gameplay.CAS.SimDescription simDescription, Sims3.Gameplay.Interactions.InteractionInstance interaction)
        {
            if (interaction == null) return;
            ulong simId = simDescription.SimDescriptionId;

            // What the queue shows the player.
            string interactionName = interaction.GetInteractionNameForUI();
            if (interactionName == null || interactionName.Length == 0) interactionName = interaction.GetType().Name;

            // The identity we'd send over the network: the definition's type name.
            Sims3.Gameplay.Interactions.InteractionDefinition definition = interaction.InteractionDefinition;
            string definitionName = definition != null ? definition.GetType().FullName : interaction.GetType().FullName;

            // The target: a Sim gets its SimDescriptionId (shared between PCs), anything else only its ObjectId (local).
            Sims3.Gameplay.Interfaces.IGameObject target = interaction.Target;
            string targetName = "";
            string targetIdText = "none";
            string objectKeyText = "";
            if (target != null && !target.HasBeenDestroyed)
            {
                Sims3.Gameplay.Actors.Sim targetSim = target as Sims3.Gameplay.Actors.Sim;
                if (targetSim != null && targetSim.SimDescription != null)
                {
                    targetName = targetSim.SimDescription.FullName;
                    targetIdText = "sim " + targetSim.SimDescription.SimDescriptionId;
                }
                else
                {
                    targetName = target is Sims3.Gameplay.Core.Terrain ? "terrain" : target.GetLocalizedName();
                    if (targetName == null || targetName.Length == 0) targetName = target.GetType().Name;
                    targetIdText = "obj " + target.ObjectId.Value;
                    if (!(target is Sims3.Gameplay.Core.Terrain)) objectKeyText = ObjectKey(target);
                }
            }

            // Our own replays (and their follow-ups) came from the other player, so never send those back.
            bool replayed = sReplayedGroups.ContainsKey(interaction.GroupId);
            string sendNote = "";
            if (!replayed) sendNote = TrySendInteraction(interaction, simId);
            if (!replayed && sendNote.StartsWith("[not sent") && target != null && !(target is Sims3.Gameplay.Actors.Sim)
                && sendNote.IndexOf("autonomous") < 0)
                SyncLog("ACT not sent " + interaction.GetType().Name + " on " + target.GetType().Name + " " + sendNote);
            if (interaction.Autonomous && !replayed && sendNote.Length == 0 && !kShowAutonomousPopups) return;   // sent fine: no popup every few seconds

            string text = (replayed ? "[replayed] " : "") + simDescription.FullName + ": " + interactionName;
            if (targetName.Length > 0) text += " (" + targetName + ")";
            text += "\n[" + (interaction.Autonomous ? "autonomous" : "user-directed") + "] sim " + simId
                + " | def " + definitionName + " | target " + targetIdText;
            if (objectKeyText.Length > 0) text += "\nkey " + objectKeyText + "\nnet " + NetIdText(target);
            if (sendNote.Length > 0) text += "\n" + sendNote;

            StyledNotification.Show(new StyledNotification.Format(text,
                StyledNotification.NotificationStyle.kSystemMessage));
        }

        // Sends a new interaction to the other player, if we can replay it: the target is a Sim, an object that's in the object table,
        // or a place (the ground, or a lot), which we send as a point in the world.
        // Returns a short "[not sent: why]" note for the popup whenever it does NOT send, so nothing is skipped silently; "" when sent.
        private static string TrySendInteraction(Sims3.Gameplay.Interactions.InteractionInstance interaction, ulong actorId)
        {
            // Autonomous: sent too, unless the outbox is backing up. Then they give way, and the position sync puts the puppet right later.
            if (interaction.Autonomous && Mailbox.PendingCount >= kMaxPendingForAutonomous) return "[not sent: autonomous, the outbox is busy]";
            // A trip to another lot is sent even as a follow-up: Visit from the map or the relationship panel arrives that way, and
            // the puppet may not run the same first step. Doubles are dropped on the other side (HasTripTo).
            if (interaction.PushedAsContinuation && !IsLotTrip(interaction)) return "[not sent: follow-up, the puppet's own copy pushes it]";
            if (interaction is Sims3.Gameplay.Socializing.SocialInteractionB) return "[not sent: reacting side of a social, the other game pushes it]";
            if (IsPhoneCall(interaction)) return "[not sent: phone call, calls to players go through TS3Co-Op invites]";

            Sims3.Gameplay.Interactions.InteractionDefinition definition = interaction.InteractionDefinition;
            if (definition == null) return "[not sent: no definition]";
            Sims3.Gameplay.Interfaces.IGameObject target = interaction.Target;
            if (target == null) return "[not sent: no target]";

            // Who the target is: "s" = a Sim (the SimDescriptionId both games share), "o" = an object (its NetId from the table),
            // "t" = the ground (no id, only the point), "l" = a lot (its LotId, the same in both saves, plus the point if there is one).
            string kind;
            string inventoryHint = null;
            string objectHint = null;
            ulong targetId = 0;
            string point = "";
            Sims3.Gameplay.Actors.Sim targetSim = target as Sims3.Gameplay.Actors.Sim;
            Sims3.Gameplay.Core.Lot targetLot = target as Sims3.Gameplay.Core.Lot;
            if (target is Sims3.Gameplay.Core.Terrain)
            {
                // "Go here" and friends: the clicked spot lives in the interaction, not in the target. Ground interactions keep it as
                // their destination; anything else on the ground that was clicked keeps it in its Hit.
                Sims3.SimIFace.Vector3 spot = interaction is Sims3.Gameplay.Interactions.TerrainInteraction
                    ? interaction.GetTargetPosition() : ClickedPoint(interaction);
                if (!IsRealPoint(spot)) return "[not sent: no destination point]";
                kind = "t";
                point = PointText(spot);
            }
            else if (targetLot != null)
            {
                kind = "l";
                targetId = targetLot.LotId;
                Sims3.SimIFace.Vector3 spot = ClickedPoint(interaction);
                if (IsRealPoint(spot)) point = PointText(spot);   // most lot interactions only need the lot, so no point is fine
            }
            else if (targetSim != null)
            {
                if (targetSim.SimDescription == null) return "[not sent: target Sim has no description]";
                kind = "s";
                targetId = targetSim.SimDescription.SimDescriptionId;
                // Where the target stands here. A townie isn't synced: on the other PC it may be elsewhere or not even spawned,
                // so that side brings it here first (BringTownie). Old receivers ignore it.
                if (IsRealPoint(targetSim.Position)) point = PointText(targetSim.Position);
            }
            else if ((inventoryHint = InventoryHint(target, interaction.InstanceActor)) != null)
            {
                // In the actor's inventory or hands (a guitar, a laptop, a phone...): no NetId, so "i" = "in the actor's inventory",
                // found over there by resource key or type (A5 carries the hint).
                kind = "i";
                targetId = actorId;
            }
            else
            {
                // Objects bought after the join, duplicates and anything else we couldn't pair have no NetId, so we can't point at them.
                kind = "o";
                // Round 12c: always sent. With its NetId if the table has one, else 0; A6 adds where it stands and what it is,
                // so the other PC can find it even when the tables disagree (a guitar put down from the inventory, duplicates...).
                if (!sNetIdByObjectId.TryGetValue(target.ObjectId.Value, out targetId)) targetId = 0;
                objectHint = ObjectHint(target);
            }

            // Which exact choice: the social's name ("Chat"), or for a menu like the fridge's the recipe and serving ("Waffles~1~0~0").
            string variant = "";
            Sims3.Gameplay.Socializing.SocialInteractionA.Definition social = definition as Sims3.Gameplay.Socializing.SocialInteractionA.Definition;
            if (social != null)
            {
                if (social.ActionKey != null) variant = social.ActionKey;
            }
            else
            {
                variant = VariantKey(definition);
            }

            // How it started: "0" = the player clicked it, "1" = autonomous, "2" = the game pushed it (a career, a motive failure...).
            // Both games may push a "2" on their own, so the other side skips it when the puppet already has one of that type.
            string how = interaction.Autonomous ? "1"
                : (interaction.GetPriority().Level == Sims3.Gameplay.Interactions.InteractionPriorityLevel.UserDirected ? "0" : "2");

            // "A4|actor|kind|target|how|definition type|variant|interaction Id|x;y;z". A4 = A3 plus the point ("" if none).
            // A5 = A4 plus the inventory hint "inst.type.group.TypeName", only for "i" targets.
            string text = (inventoryHint != null ? "A5|" : objectHint != null ? "A6|" : "A4|") + actorId + "|" + kind + "|" + targetId + "|" + how + "|" + definition.GetType().FullName
                + "|" + variant + "|" + interaction.Id + "|" + point + (inventoryHint != null ? "|" + inventoryHint : objectHint != null ? "|" + objectHint : "");
            if (objectHint != null && text.Length > Mailbox.MaxActionText)
            {   // no room for the hint: the old way
                objectHint = null;
                if (targetId == 0) { SyncLog("OBJ send fail: not in table and no room for a hint"); return "[not sent: object not in table]"; }
                text = "A4|" + actorId + "|" + kind + "|" + targetId + "|" + how + "|" + definition.GetType().FullName + "|" + variant + "|" + interaction.Id + "|" + point;
            }
            if (kind == "o" && targetId == 0) SyncLog("OBJ send " + target.GetType().Name + " without NetId, with hint");
            if (text.Length > Mailbox.MaxActionText) { if (kind == "i") SyncLog("A5i not sent: too long (" + text.Length + ")"); return "[not sent: message too long]"; }
            if (kind == "i") SyncLog("A5i send " + target.GetType().Name + " " + inventoryHint + " (" + text.Length + " chars)");
            Mailbox.QueueAction(text);
            sSentInteractions[interaction.Id] = interaction;   // so we notice when it gets cancelled
            return "";
        }

        // Places come with a point. Invalid, out-of-world and 0,0,0 all mean "no point".
        private static bool IsRealPoint(Sims3.SimIFace.Vector3 p)
        {
            if (p == Sims3.SimIFace.Vector3.Invalid || p == Sims3.SimIFace.Vector3.OutOfWorld || p == Sims3.SimIFace.Vector3.Empty) return false;
            return !float.IsNaN(p.x) && !float.IsInfinity(p.x) && !float.IsNaN(p.z) && !float.IsInfinity(p.z);
        }

        // "x;y;z" with a dot and 3 decimals (millimetres), the same text on every PC whatever its language.
        private static string PointText(Sims3.SimIFace.Vector3 p)
        {
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
            return p.x.ToString("0.###", c) + ";" + p.y.ToString("0.###", c) + ";" + p.z.ToString("0.###", c);
        }

        // Back from "x;y;z". False if it isn't three plain numbers.
        private static bool ParsePoint(string text, out Sims3.SimIFace.Vector3 p)
        {
            p = Sims3.SimIFace.Vector3.Invalid;
            string[] xyz = text.Split(';');
            if (xyz.Length != 3) return false;
            System.Globalization.CultureInfo c = System.Globalization.CultureInfo.InvariantCulture;
            System.Globalization.NumberStyles s = System.Globalization.NumberStyles.Float;
            float x, y, z;
            if (!float.TryParse(xyz[0], s, c, out x) || !float.TryParse(xyz[1], s, c, out y) || !float.TryParse(xyz[2], s, c, out z)) return false;
            p = new Sims3.SimIFace.Vector3(x, y, z);
            return IsRealPoint(p);
        }

        // Interactions started by clicking the world keep the click in a public "Hit" field. Read by name, it lives on a generic base class.
        private static Sims3.SimIFace.Vector3 ClickedPoint(Sims3.Gameplay.Interactions.InteractionInstance interaction)
        {
            object hit = ReadField(interaction, "Hit");
            if (!(hit is Sims3.SimIFace.GameObjectHit)) return Sims3.SimIFace.Vector3.Invalid;
            return ((Sims3.SimIFace.GameObjectHit)hit).mPoint;
        }

        // Some definitions carry a choice, like which recipe the fridge cooks. This turns it into text, or "" if there is none.
        // The food menus come in many generic flavours (fridge, stove, grill...), so we read their public fields by name.
        private static string VariantKey(Sims3.Gameplay.Interactions.InteractionDefinition definition)
        {
            Sims3.Gameplay.Objects.FoodObjects.Recipe recipe = ReadField(definition, "ChosenRecipe") as Sims3.Gameplay.Objects.FoodObjects.Recipe;
            if (recipe == null || recipe.Key == null) return "";
            return recipe.Key + "~" + FieldNumber(definition, "Quantity") + "~" + FieldNumber(definition, "Destination")
                + "~" + FieldNumber(definition, "Repetition");
        }

        private static object ReadField(object owner, string name)
        {
            System.Reflection.FieldInfo field = owner.GetType().GetField(name);
            if (field == null) return null;
            return field.GetValue(owner);
        }

        private static string FieldNumber(object owner, string name)
        {
            object value = ReadField(owner, name);
            if (value == null) return "0";
            return Convert.ToInt32(value).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        // ---- Save transfer ----
    }
}
