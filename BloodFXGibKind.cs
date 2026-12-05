using System;
using System.Globalization;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// What a gib death does to the body (#1414). The values travel on the wire (GibClaim.v2,
    /// GibOutcome.v2, Policy.v2) and as the <c>kind</c> argument of
    /// <c>BloodFXGibApi.RequestGib</c>, so they never change and new kinds are only appended.
    /// Plain BCL.
    /// </summary>
    internal enum BloodFXGibKind : byte
    {
        /// <summary>No gib: the vanilla death. Config name "Off".</summary>
        None = 0,

        /// <summary>The body bursts into pieces and no body is left.</summary>
        Full = 1,

        Partial = 2,
        Split = 3,
        Tear = 4,
        Spill = 5
    }

    /// <summary>What a gib kind needs the host to have seen of the body (#1414 S2).</summary>
    internal enum BloodFXGibBodyRule : byte
    {
        /// <summary>The death left no body (the kind removed it).</summary>
        Removed,

        /// <summary>The death kept its body (the kind marks or cuts it).</summary>
        Kept,

        /// <summary>Either; the kind does not depend on the body.</summary>
        Either
    }

    /// <summary>Names and bits of <see cref="BloodFXGibKind"/>. Plain BCL.</summary>
    internal static class BloodFXGibKinds
    {
        /// <summary>The highest defined kind value.</summary>
        internal const int MaxKindValue = 5;

        // Index = kind value. "Off" stands for None in the config.
        private static readonly string[] ConfigNames = { "Off", "Full", "Partial", "Split", "Tear", "Spill" };

        /// <summary>True for a kind a gib can have (1..<see cref="MaxKindValue"/>); None is not one.</summary>
        internal static bool IsDefined(int kind)
        {
            return kind >= 1 && kind <= MaxKindValue;
        }

        /// <summary>The config spelling: "Off" for None, otherwise the member name.</summary>
        internal static string ConfigName(BloodFXGibKind kind)
        {
            int value = (int)kind;
            return value >= 0 && value <= MaxKindValue
                ? ConfigNames[value]
                : value.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Parses a config name, ignoring case and surrounding whitespace. "Off" is None.</summary>
        internal static bool TryParseConfigName(string name, out BloodFXGibKind kind)
        {
            kind = BloodFXGibKind.None;
            if (name == null)
                return false;

            string trimmed = name.Trim();
            for (int value = 0; value < ConfigNames.Length; value++)
            {
                if (string.Equals(ConfigNames[value], trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    kind = (BloodFXGibKind)value;
                    return true;
                }
            }

            return false;
        }

        /// <summary><c>1 &lt;&lt; kind</c>, the kind's bit in a kind mask; 0 for a value past the byte.</summary>
        internal static byte Bit(BloodFXGibKind kind)
        {
            int value = (int)kind;
            return value < 8 ? (byte)(1 << value) : (byte)0;
        }

        /// <summary>
        /// Whether a death of <paramref name="kind"/> has a body on the host: Full removes it;
        /// Partial, Split and Tear keep it; Spill and anything else may have either.
        /// </summary>
        internal static BloodFXGibBodyRule BodyRule(BloodFXGibKind kind)
        {
            switch (kind)
            {
                case BloodFXGibKind.Full:
                    return BloodFXGibBodyRule.Removed;
                case BloodFXGibKind.Partial:
                case BloodFXGibKind.Split:
                case BloodFXGibKind.Tear:
                    return BloodFXGibBodyRule.Kept;
                default:
                    return BloodFXGibBodyRule.Either;
            }
        }
    }
}
