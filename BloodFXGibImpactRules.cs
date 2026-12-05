using System;
using System.Globalization;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The host's impact tear rules (#1571 Track B), carried in Policy.v4 after the v3 gib rules.
    /// Immutable. Plain BCL.
    ///
    /// <para>Layout (appended to a payload already begun, little-endian): velocity float m/s |
    /// window float seconds | max limbs byte. <see cref="PayloadBytes"/> bytes. Decoding is strict:
    /// a velocity outside 0..<see cref="MaxVelocity"/>, a window outside
    /// 0..<see cref="MaxWindowSeconds"/> (either not a number) or more than
    /// <see cref="MaxLimbCount"/> limbs reject the rules.</para>
    ///
    /// <para>The policy decision issues <see cref="Off"/> (every field 0) whenever the lobby cannot
    /// show the tears, so "on" always means the same thing on every peer.</para>
    /// </summary>
    internal readonly struct BloodFXGibImpactRules
    {
        internal const int PayloadBytes = 9;

        /// <summary>The highest velocity threshold a host may set, m/s.</summary>
        internal const float MaxVelocity = 100f;

        /// <summary>The longest arming window a host may set, seconds.</summary>
        internal const float MaxWindowSeconds = 10f;

        /// <summary>Every limb a ragdoll has (<c>BloodFXGibPartialLimbs.LimbCount</c>).</summary>
        internal const int MaxLimbCount = 5;

        /// <summary>"Hard Hit Limb Tear Speed" default: well above the 1.32 m spawn drop's ~5 m/s floor contact.</summary>
        internal const float DefaultVelocity = 14f;

        /// <summary>"Limb Tear Window" default.</summary>
        internal const float DefaultWindowSeconds = 2f;

        /// <summary>"Max Limbs Torn" default.</summary>
        internal const int DefaultMaxLimbs = 2;

        /// <summary>"Hard Hit Limb Tear Speed", m/s: the contact speed along the contact normal that tears a limb. 0 is off.</summary>
        internal readonly float Velocity;

        /// <summary>"Limb Tear Window": how long after the corpse spawns its limbs can tear. 0 is off.</summary>
        internal readonly float WindowSeconds;

        /// <summary>"Max Limbs Torn": the most limbs one corpse loses to impacts. 0 is off.</summary>
        internal readonly byte MaxLimbs;

        internal BloodFXGibImpactRules(float velocity, float windowSeconds, byte maxLimbs)
        {
            Velocity = velocity;
            WindowSeconds = windowSeconds;
            MaxLimbs = maxLimbs;
        }

        /// <summary>No impact tears: every field 0.</summary>
        internal static BloodFXGibImpactRules Off => default;

        /// <summary>Every config default.</summary>
        internal static BloodFXGibImpactRules Defaults => new BloodFXGibImpactRules(DefaultVelocity, DefaultWindowSeconds, DefaultMaxLimbs);

        /// <summary>A limb can tear: a velocity, a window and at least one limb.</summary>
        internal bool IsOn => Velocity > 0f && WindowSeconds > 0f && MaxLimbs > 0;

        internal bool SameContentAs(in BloodFXGibImpactRules other)
        {
            return Velocity.Equals(other.Velocity) && WindowSeconds.Equals(other.WindowSeconds) && MaxLimbs == other.MaxLimbs;
        }

        /// <summary>Appends the rules to a payload already begun (no schema byte).</summary>
        internal void Write(BloodFXWireWriter writer)
        {
            writer.WriteSingle(Velocity);
            writer.WriteSingle(WindowSeconds);
            writer.WriteByte(MaxLimbs);
        }

        /// <summary>Reads rules written by <see cref="Write"/>. False on truncation or any value out of range.</summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibImpactRules rules)
        {
            rules = default;
            if (!reader.TryReadSingle(out float velocity)
                || !reader.TryReadSingle(out float windowSeconds)
                || !reader.TryReadByte(out byte maxLimbs))
            {
                return false;
            }

            if (!InRange(velocity, MaxVelocity) || !InRange(windowSeconds, MaxWindowSeconds) || maxLimbs > MaxLimbCount)
                return false;

            rules = new BloodFXGibImpactRules(velocity, windowSeconds, maxLimbs);
            return true;
        }

        /// <summary>
        /// The rules these raw config values describe: each clamped to its range, not a number
        /// read as 0 (off).
        /// </summary>
        internal static BloodFXGibImpactRules Clamped(float velocity, float windowSeconds, int maxLimbs)
        {
            return new BloodFXGibImpactRules(
                Clamp(velocity, MaxVelocity),
                Clamp(windowSeconds, MaxWindowSeconds),
                (byte)(maxLimbs < 0 ? 0 : maxLimbs > MaxLimbCount ? MaxLimbCount : maxLimbs));
        }

        /// <summary>"from 14 m/s within 2 s, at most 2 limbs" or "off", for logs.</summary>
        internal string Describe()
        {
            if (!IsOn)
                return "off";

            return "from " + Velocity.ToString("0.#", CultureInfo.InvariantCulture) + " m/s within "
                + WindowSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s, at most "
                + MaxLimbs.ToString(CultureInfo.InvariantCulture) + (MaxLimbs == 1 ? " limb" : " limbs");
        }

        public override string ToString()
        {
            return FormattableString.Invariant($"velocity={Velocity}, window={WindowSeconds}s, maxLimbs={MaxLimbs}");
        }

        private static bool InRange(float value, float max)
        {
            return !float.IsNaN(value) && value >= 0f && value <= max;
        }

        private static float Clamp(float value, float max)
        {
            return float.IsNaN(value) || value < 0f ? 0f : value > max ? max : value;
        }
    }
}
