using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // One of the game's own map tag icons (we only pick the type), with our own hover text.
        public class PlayerMapTag : Sims3.Gameplay.MapTags.MapTag
        {
            private string mText;

            public PlayerMapTag(Sims3.Gameplay.Abstracts.GameObject target, Sims3.Gameplay.Actors.Sim owner, Sims3.UI.MapTagType type, string text)
                : base(target, owner)
            {
                mType = type;
                mText = text;
            }

            public string Text { get { return mText; } }
            public override string HoverText { get { return mText; } }
            public override string HouseholdName { get { return mText; } }
        }

        // Puts our tags on every other player's home lot (the house icon) and Sims (the Sim icon) in the map of the Sim we control.
        // The game keeps one tag per object, so ours replaces the game's own there. When a player is gone, we let the game rebuild its tags.
        private static void RefreshPlayerTags()
        {
            sPlayersChanged = false;
            try
            {
                Sims3.Gameplay.MapTags.MapTagManager manager = Sims3.Gameplay.MapTags.MapTagManager.ActiveMapTagManager;
                if (manager == null || sPlayersText == null) return;
                Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.ActiveHousehold;

                // What should carry a tag: object id -> (object, icon, text).
                System.Collections.Generic.Dictionary<ulong, PlayerMapTag> wanted = new System.Collections.Generic.Dictionary<ulong, PlayerMapTag>();
                foreach (string entry in sPlayersText.Split(','))
                {
                    int eq = entry.LastIndexOf('=');
                    ulong id;
                    if (eq <= 0 || !ulong.TryParse(entry.Substring(eq + 1), out id)) continue;   // never trust what comes in from outside
                    string player = entry.Substring(0, eq);
                    Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.Find(id);
                    if (household == null || household == mine) continue;   // our own home and Sims keep the game's own tags
                    if (household.LotHome != null)
                        wanted[household.LotHome.ObjectId.Value] = new PlayerMapTag(household.LotHome, manager.Actor,
                            Sims3.UI.MapTagType.NeighborLot, player + "'s home (" + HouseholdLabel(household) + ")");
                    foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
                        if (sd.CreatedSim != null && !sd.CreatedSim.HasBeenDestroyed)
                            wanted[sd.CreatedSim.ObjectId.Value] = new PlayerMapTag(sd.CreatedSim, manager.Actor,
                                Sims3.UI.MapTagType.NPCSim, player + ": " + sd.FullName);
                }

                // A tag of ours that isn't wanted anymore (player left, Sim gone): rebuild the game's own tags, then add ours again.
                bool stale = false;
                foreach (Sims3.Gameplay.MapTags.MapTag tag in sPlayerTags)
                    if (tag.Target == null || !wanted.ContainsKey(tag.Target.ObjectId.Value)) stale = true;
                if (stale) manager.Reset();
                sPlayerTags.Clear();

                foreach (PlayerMapTag tag in wanted.Values)
                {
                    PlayerMapTag existing = manager.GetTag(tag.Target.ObjectId) as PlayerMapTag;
                    if (existing != null && existing.Text == tag.Text) { sPlayerTags.Add(existing); continue; }   // already there
                    manager.RemoveTag(tag.Target.ObjectId);   // the game's own tag on it, if any (one tag per object)
                    sPlayerTags.Add(manager.AddTag(tag));
                }
            }
            catch (Exception ex) { ShowError(ex); }
        }

        // ---- Puppets: no free will of their own ----
    }
}
