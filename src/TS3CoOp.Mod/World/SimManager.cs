using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        private static string PostureName(Sims3.Gameplay.Actors.Sim sim)
        {
            if (sim.Posture == null) return "none";
            string name = sim.Posture.GetType().Name;
            if (sim.Posture.Container != null && !(sim.Posture.Container is Sims3.Gameplay.Actors.Sim)) name += " in " + sim.Posture.Container.GetType().Name;
            return name;
        }

        // Is this one of the players' Sims (ours or a puppet)? Those are never moved or spawned by BringTownie.
        private static bool IsPlayersSim(Sims3.Gameplay.CAS.SimDescription sd)
        {
            if (sd == null) return false;
            if (sPuppets.ContainsKey(sd.SimDescriptionId)) return true;
            Sims3.Gameplay.CAS.Household h = sd.Household;
            if (h == null) return false;
            if (h == Sims3.Gameplay.CAS.Household.ActiveHousehold) return true;
            if (sPlayersText != null)
                foreach (string entry in sPlayersText.Split(','))
                    if (entry.EndsWith("=" + h.HouseholdId, StringComparison.Ordinal)) return true;
            return false;
        }

        // The other player's Sim socializes with a townie ("Get to Know"). Townies aren't synced, so here it may not be spawned at
        // all, or be somewhere else entirely. Spawn it, or bring it over, where it stood on the owner's PC. Players' Sims: never.
        // Returns the Sim to use as the target (null: there's no such Sim in our save).
        private static Sims3.Gameplay.Actors.Sim BringTownie(ulong simId, Sims3.Gameplay.Actors.Sim found, Sims3.SimIFace.Vector3 spot)
        {
            Sims3.Gameplay.CAS.SimDescription sd = found != null ? found.SimDescription : Sims3.Gameplay.CAS.SimDescription.Find(simId);
            if (sd == null || IsPlayersSim(sd) || sd.IsDead) return found;
            try
            {
                if (found == null)
                {
                    found = sd.Instantiate(spot);   // spawned where it stood there; its own free will sends it home later
                    if (found != null && kShowDriftPopups) Notify("TS3Co-Op: spawned " + sd.FullName + " for the other player's social.");
                    return found;
                }
                if (!found.InWorld || found.Posture is Sims3.Gameplay.ActorSystems.InRabbitHolePosture) return found;
                float off = (found.Position - spot).Length();
                if (off <= kTownieFarMeters) return found;
                found.InteractionQueue.CancelAutonomousInteractions();   // whatever its own free will was doing here
                string done = TeleportPuppet(found, spot);
                if (kShowDriftPopups) Notify("TS3Co-Op: " + sd.FullName + " was " + off.ToString("0", System.Globalization.CultureInfo.InvariantCulture)
                    + " m from where the other player sees it: " + done + ".");
            }
            catch (Exception ex) { Notify("TS3Co-Op couldn't bring " + sd.FullName + " over: " + ex.Message); }
            return found;
        }

        // The Sim in our world with this shared ID, or null if it isn't spawned here right now.
        private static Sims3.Gameplay.Actors.Sim FindSim(ulong simDescriptionId)
        {
            Sims3.Gameplay.CAS.SimDescription description = Sims3.Gameplay.CAS.SimDescription.Find(simDescriptionId);
            if (description == null) return null;
            Sims3.Gameplay.Actors.Sim sim = description.CreatedSim;
            if (sim == null || sim.HasBeenDestroyed) return null;
            return sim;
        }
    }
}
