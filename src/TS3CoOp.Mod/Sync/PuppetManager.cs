using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // Every Sim of another player's household (from the PLAYERS list) that isn't in our own active household is a puppet.
        // Its free will goes off; everyone else keeps theirs. Runs every second and whenever the list changes, so a world load, a
        // household switch, a Sim that was reset, a player who left and the session ending all sort themselves out here.
        private static void RefreshPuppets()
        {
            if (!sPuppetsHealed)
            {
                if (!(Sims3.Gameplay.GameStates.GetInWorldSubState() is Sims3.Gameplay.LiveModeState)) return;   // wait until the Sims are really there
                sPuppetsHealed = true;
                HealPuppetMarks();
            }

            // Who should be a puppet right now. Nobody once the session is over, or before the server told us who plays what.
            System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Actors.Sim> wanted =
                new System.Collections.Generic.Dictionary<ulong, Sims3.Gameplay.Actors.Sim>();
            Sims3.Gameplay.CAS.Household mine = Sims3.Gameplay.CAS.Household.ActiveHousehold;
            if (!sSessionOver && sPlayersText != null && mine != null)
            {
                foreach (string entry in sPlayersText.Split(','))
                {
                    int eq = entry.LastIndexOf('=');
                    ulong id;
                    if (eq <= 0 || !ulong.TryParse(entry.Substring(eq + 1), out id)) continue;   // never trust what comes in from outside
                    Sims3.Gameplay.CAS.Household household = Sims3.Gameplay.CAS.Household.Find(id);
                    if (household == null || household == mine) continue;   // never our own Sims
                    foreach (Sims3.Gameplay.CAS.SimDescription sd in household.SimDescriptions)
                    {
                        Sims3.Gameplay.Actors.Sim sim = sd.CreatedSim;
                        if (sim != null && !sim.HasBeenDestroyed && sim.Autonomy != null) wanted[sd.SimDescriptionId] = sim;
                    }
                }
            }

            // Free will back on for Sims that aren't puppets any more, or that got a new Autonomy (reset): that one starts clean.
            System.Collections.Generic.List<ulong> release = new System.Collections.Generic.List<ulong>();
            foreach (System.Collections.Generic.KeyValuePair<ulong, Sims3.Gameplay.Autonomy.Autonomy> pair in sPuppets)
            {
                Sims3.Gameplay.Actors.Sim sim;
                if (!wanted.TryGetValue(pair.Key, out sim) || sim.Autonomy != pair.Value) release.Add(pair.Key);
            }
            foreach (ulong id in release)
            {
                SetPuppetMark(sPuppets[id], false);
                sPuppets.Remove(id);
            }

            // Free will off for new puppets, and stop whatever it had already started (our replays are never autonomous, so they stay).
            foreach (System.Collections.Generic.KeyValuePair<ulong, Sims3.Gameplay.Actors.Sim> pair in wanted)
            {
                if (sPuppets.ContainsKey(pair.Key)) continue;
                Sims3.Gameplay.Actors.Sim sim = pair.Value;
                SetPuppetMark(sim.Autonomy, true);
                sPuppets[pair.Key] = sim.Autonomy;
                if (sim.InteractionQueue != null) sim.InteractionQueue.CancelAutonomousInteractions();
            }
        }

        // Our mark on the game's own counter: kPuppetMark at once. The game's check is simply "counter above 0".
        private static void SetPuppetMark(Sims3.Gameplay.Autonomy.Autonomy autonomy, bool on)
        {
            if (autonomy == null) return;
            for (int i = 0; i < kPuppetMark; i++)
            {
                if (on) autonomy.IncrementAutonomyDisabled();
                else autonomy.DecrementAutonomyDisabled();
            }
        }
    }
}
