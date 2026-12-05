namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Which chance a roll decides; each channel draws its own percent from one seed.</summary>
    internal enum BloodFXGibRollChannel
    {
        /// <summary>A source rule's chance ("&lt;Name&gt; Death Chance").</summary>
        Source = 0,

        /// <summary>"Burst Chance".</summary>
        Death = 1,

        /// <summary>"Limb Loss Chance".</summary>
        Partial = 2
    }

    /// <summary>
    /// The deterministic gib chance roll (#1414). Plain BCL.
    ///
    /// <para>The victim rolls on its own machine and the host recomputes the same roll from the
    /// claim, so nothing random travels: the seed mixes the policy's round salt and epoch with the
    /// victim's slot and its death counter. A retried claim carries the same inputs, so it cannot
    /// re-roll; a new death has a new counter, so it rolls afresh.</para>
    /// </summary>
    internal static class BloodFXGibRoll
    {
        /// <summary>
        /// The 32-bit integer mixer (lowbias32) that also seeds <see cref="BloodFXGibRandom"/>:
        /// neighbouring inputs give unrelated outputs.
        /// </summary>
        internal static uint Mix(uint x)
        {
            unchecked
            {
                x ^= x >> 16;
                x *= 0x7FEB352Du;
                x ^= x >> 15;
                x *= 0x846CA68Bu;
                x ^= x >> 16;
                return x;
            }
        }

        /// <summary>The roll seed of one death.</summary>
        internal static uint Seed(uint epoch, int slot, uint deathCounter, uint roundSalt)
        {
            unchecked
            {
                return Mix(Mix(Mix(Mix(roundSalt) ^ epoch) ^ (uint)slot) ^ deathCounter);
            }
        }

        /// <summary>0..99, the percent <paramref name="channel"/> drew from <paramref name="seed"/>.</summary>
        internal static int Percent(uint seed, BloodFXGibRollChannel channel)
        {
            unchecked
            {
                return (int)(Mix(seed ^ (0x9E3779B9u * (uint)((int)channel + 1))) % 100u);
            }
        }

        /// <summary>True when the roll passes <paramref name="chance"/> percent: always at 100 or more, never at 0 or less.</summary>
        internal static bool Passes(uint seed, BloodFXGibRollChannel channel, int chance)
        {
            if (chance >= 100)
                return true;
            if (chance <= 0)
                return false;

            return Percent(seed, channel) < chance;
        }
    }
}
