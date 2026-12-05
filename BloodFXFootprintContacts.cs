namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What one owner footstep came to. Only <see cref="Printed"/> leaves a print.</summary>
    internal enum BloodFXStepResult
    {
        Printed,

        /// <summary>A valid contact, but the feet are clean (or there was nothing to probe for).</summary>
        Clean,

        /// <summary>Dead, or not a player-controlled body.</summary>
        NotPlaying,
        Ladder,
        SpecialAnimation,
        Underwater,

        /// <summary>Not grounded, jumping, or falling.</summary>
        Airborne,

        /// <summary>Under the minimum spacing since the last print.</summary>
        TooSoon,

        /// <summary>The ray under the foot hit nothing.</summary>
        Miss,

        /// <summary>The surface is a wall or a slope steeper than the floor limit.</summary>
        Steep,

        /// <summary>The surface belongs to a player, an enemy or a grabbable item.</summary>
        Actor
    }

    /// <summary>
    /// The owner's own movement state at a footstep, read from <c>PlayerControllerB</c> on the owner
    /// (the only machine where grounded, jump and fall state are real).
    /// </summary>
    internal readonly struct BloodFXOwnerStepState
    {
        internal readonly bool Controlled;
        internal readonly bool Dead;
        internal readonly bool Grounded;
        internal readonly bool Jumping;
        internal readonly bool FallingFromJump;
        internal readonly bool FallingNoJump;
        internal readonly bool ClimbingLadder;
        internal readonly bool SpecialAnimation;
        internal readonly bool Underwater;

        internal BloodFXOwnerStepState(
            bool controlled,
            bool dead,
            bool grounded,
            bool jumping,
            bool fallingFromJump,
            bool fallingNoJump,
            bool climbingLadder,
            bool specialAnimation,
            bool underwater)
        {
            Controlled = controlled;
            Dead = dead;
            Grounded = grounded;
            Jumping = jumping;
            FallingFromJump = fallingFromJump;
            FallingNoJump = fallingNoJump;
            ClimbingLadder = climbingLadder;
            SpecialAnimation = specialAnimation;
            Underwater = underwater;
        }
    }

    /// <summary>What the ray under one foot found, in world space and, when a ship exists, ship space.</summary>
    internal readonly struct BloodFXFootHit
    {
        internal readonly float NormalY;
        internal readonly bool OnActor;
        internal readonly float WorldX;
        internal readonly float WorldY;
        internal readonly float WorldZ;
        internal readonly bool HasShipFrame;
        internal readonly float ShipX;
        internal readonly float ShipY;
        internal readonly float ShipZ;

        internal BloodFXFootHit(
            float normalY,
            bool onActor,
            float worldX,
            float worldY,
            float worldZ,
            bool hasShipFrame,
            float shipX,
            float shipY,
            float shipZ)
        {
            NormalY = normalY;
            OnActor = onActor;
            WorldX = worldX;
            WorldY = worldY;
            WorldZ = worldZ;
            HasShipFrame = hasShipFrame;
            ShipX = shipX;
            ShipY = shipY;
            ShipZ = shipZ;
        }
    }

    /// <summary>Casts under one of the owner's feet. The Unity side raycasts at the actual foot bone.</summary>
    internal interface IBloodFXFootSurface
    {
        /// <summary>False when the ray under <paramref name="foot"/> hit nothing.</summary>
        bool TryProbe(BloodFXFoot foot, out BloodFXFootHit hit);
    }

    /// <summary>
    /// The owner's footstep rules (#1301), Unity-free so <c>tests/BloodFXFootprintRegression</c>
    /// drives them with a scripted surface.
    ///
    /// <para>A footstep becomes a print only when: the body is alive and player-controlled, off
    /// ladders, out of special animations and out of water, grounded and neither jumping nor falling;
    /// at least <see cref="MinimumSpacingSeconds"/> passed since the last print; the ray under the
    /// next foot hit a floor (normal y at least <see cref="MinimumFloorNormalY"/>) that is not a
    /// player, enemy or item; and the feet still carry a step. A valid contact inside a wet pool
    /// first raises the steps to "Steps After A Blood Pool". Prints alternate strictly left, right,
    /// left, whatever was rejected in between.</para>
    /// </summary>
    internal sealed class BloodFXFootprintGait
    {
        internal const double MinimumSpacingSeconds = 0.22;

        /// <summary>Walls and slopes steeper than about 45 degrees take no print.</summary>
        internal const float MinimumFloorNormalY = 0.7f;

        private BloodFXFoot _nextFoot = BloodFXFoot.Left;
        private double _lastPrintAt = double.NegativeInfinity;

        /// <summary>The foot the next print uses (and the next probe casts under).</summary>
        internal BloodFXFoot NextFoot => _nextFoot;

        /// <summary>
        /// Runs one owner footstep through every rule. On <see cref="BloodFXStepResult.Printed"/>,
        /// <paramref name="foot"/> and <paramref name="intensity"/> describe the print and the probe's
        /// last hit is where it goes. Probes only when a print or a pickup is possible.
        /// </summary>
        internal BloodFXStepResult TryStep<TVisual>(
            in BloodFXOwnerStepState state,
            double now,
            BloodFXFootprintContamination contamination,
            BloodFXPoolRegistry<TVisual> pools,
            int stepsFromPool,
            IBloodFXFootSurface surface,
            out BloodFXFoot foot,
            out float intensity)
            where TVisual : class
        {
            foot = _nextFoot;
            intensity = 0f;

            BloodFXStepResult gate = CheckState(state);
            if (gate != BloodFXStepResult.Printed)
                return gate;

            if (now - _lastPrintAt < MinimumSpacingSeconds)
                return BloodFXStepResult.TooSoon;

            bool anyWet = stepsFromPool > 0 && pools.AnyWet(now);
            if (contamination.Steps <= 0 && !anyWet)
                return BloodFXStepResult.Clean;

            if (!surface.TryProbe(_nextFoot, out BloodFXFootHit hit))
                return BloodFXStepResult.Miss;

            BloodFXStepResult floor = CheckSurface(hit);
            if (floor != BloodFXStepResult.Printed)
                return floor;

            if (anyWet
                && (pools.IsInsideWetPool(BloodFXPoolParent.World, hit.WorldX, hit.WorldY, hit.WorldZ, now)
                    || (hit.HasShipFrame
                        && pools.IsInsideWetPool(BloodFXPoolParent.Ship, hit.ShipX, hit.ShipY, hit.ShipZ, now))))
            {
                contamination.Raise(stepsFromPool);
            }

            if (!contamination.TryTakeStep(out intensity))
                return BloodFXStepResult.Clean;

            _nextFoot = _nextFoot == BloodFXFoot.Left ? BloodFXFoot.Right : BloodFXFoot.Left;
            _lastPrintAt = now;
            return BloodFXStepResult.Printed;
        }

        /// <summary>Round boundary: next print is a left one and no spacing is owed.</summary>
        internal void Reset()
        {
            _nextFoot = BloodFXFoot.Left;
            _lastPrintAt = double.NegativeInfinity;
        }

        /// <summary><see cref="BloodFXStepResult.Printed"/> when the movement state allows a print.</summary>
        internal static BloodFXStepResult CheckState(in BloodFXOwnerStepState state)
        {
            if (!state.Controlled || state.Dead)
                return BloodFXStepResult.NotPlaying;
            if (state.ClimbingLadder)
                return BloodFXStepResult.Ladder;
            if (state.SpecialAnimation)
                return BloodFXStepResult.SpecialAnimation;
            if (state.Underwater)
                return BloodFXStepResult.Underwater;
            if (!state.Grounded || state.Jumping || state.FallingFromJump || state.FallingNoJump)
                return BloodFXStepResult.Airborne;

            return BloodFXStepResult.Printed;
        }

        /// <summary><see cref="BloodFXStepResult.Printed"/> when the surface under the foot takes a print.</summary>
        internal static BloodFXStepResult CheckSurface(in BloodFXFootHit hit)
        {
            if (!(hit.NormalY >= MinimumFloorNormalY))
                return BloodFXStepResult.Steep;
            if (hit.OnActor)
                return BloodFXStepResult.Actor;

            return BloodFXStepResult.Printed;
        }
    }
}
