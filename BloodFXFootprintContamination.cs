namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// How many bloody steps the local owner has left (#1301). Owner only and Unity-free, so
    /// <c>tests/BloodFXFootprintRegression</c> drives it directly.
    ///
    /// <para>Exactly two things add steps, and both only raise the count to their value, never
    /// stack: a canonical wound on the owner ("Steps After A Wound") and a valid contact
    /// inside a wet pool ("Steps After A Blood Pool"). Low health, <c>bleedingHeavily</c> and
    /// prints have no way in. Each print takes one step, and a trail fades as it runs out: the
    /// first print after a refill is full strength, the last one <see cref="LastPrintIntensity"/>.</para>
    /// </summary>
    internal sealed class BloodFXFootprintContamination
    {
        /// <summary>Strength of the last print of a trail; still visible, clearly the faintest.</summary>
        internal const float LastPrintIntensity = 0.2f;

        private int _steps;
        private int _trailLength;

        /// <summary>Bloody steps left.</summary>
        internal int Steps => _steps;

        /// <summary>A wound or a wet pool: steps = max(steps, <paramref name="steps"/>).</summary>
        internal void Raise(int steps)
        {
            if (steps <= _steps)
                return;

            // A refill restarts the trail at full strength.
            _steps = steps;
            _trailLength = steps;
        }

        /// <summary>
        /// Takes one step for a print. False (nothing taken) when the feet are clean. The intensity
        /// falls linearly with the steps left, from 1 to <see cref="LastPrintIntensity"/>.
        /// </summary>
        internal bool TryTakeStep(out float intensity)
        {
            if (_steps <= 0)
            {
                intensity = 0f;
                return false;
            }

            intensity = _trailLength <= 1
                ? 1f
                : LastPrintIntensity + (1f - LastPrintIntensity) * (_steps - 1) / (float)(_trailLength - 1);
            _steps--;
            return true;
        }

        internal void Clear()
        {
            _steps = 0;
            _trailLength = 0;
        }
    }
}
