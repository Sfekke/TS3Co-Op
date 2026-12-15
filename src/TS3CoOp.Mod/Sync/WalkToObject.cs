using Sims3.Gameplay;
using Sims3.Gameplay.Utilities;
using Sims3.SimIFace;
using Sims3.UI;
using System;

namespace TS3CoOp
{
    public partial class Instantiator
    {
        // Our own tiny interaction: walk to within a couple of metres of an object, then stop.
        public sealed class WalkToObject : Sims3.Gameplay.Interactions.Interaction<Sims3.Gameplay.Actors.Sim, Sims3.Gameplay.Abstracts.GameObject>
        {
            public static readonly Sims3.Gameplay.Interactions.InteractionDefinition Singleton = new Definition();

            protected override bool Run()
            {
                return Actor.RouteToObjectRadialRange(Target, 1f, 2.5f);
            }

            // DoesntRequireTuning: we have no tuning XML for it, and the game would complain without this.
            [Sims3.Gameplay.Autonomy.DoesntRequireTuning]
            public sealed class Definition : Sims3.Gameplay.Interactions.InteractionDefinition<Sims3.Gameplay.Actors.Sim, Sims3.Gameplay.Abstracts.GameObject, WalkToObject>
            {
                protected override string GetInteractionName(Sims3.Gameplay.Actors.Sim actor, Sims3.Gameplay.Abstracts.GameObject target,
                    Sims3.Gameplay.Autonomy.InteractionObjectPair interaction)
                {
                    return "Walk over";
                }

                protected override bool Test(Sims3.Gameplay.Actors.Sim actor, Sims3.Gameplay.Abstracts.GameObject target, bool isAutonomous,
                    ref Sims3.SimIFace.GreyedOutTooltipCallback greyedOutTooltipCallback)
                {
                    return true;
                }
            }
        }

        // ---- Map tags: the other players' homes and Sims, labelled with the player's name ----
    }
}
