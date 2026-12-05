using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// "Deaths That Burst The Body" parsing: CauseOfDeath names to a bit mask. Plain BCL; the caller
    /// supplies the supported allow-list as name to enum value, so the rule is testable without the
    /// game assembly (the live list is <c>BloodFXGibCauses.Supported</c>).
    /// </summary>
    internal static class BloodFXCauseMask
    {
        /// <summary>Highest CauseOfDeath value a uint mask can carry.</summary>
        internal const int MaxCauseValue = 31;

        /// <summary>
        /// Parses a comma-separated list of cause names. Names match the allow-list
        /// case-insensitively and ignore surrounding whitespace; empty entries are skipped. A name
        /// not on the allow-list, or one whose value does not fit the mask, sets no bit and is
        /// appended once to <paramref name="ignored"/> (when given) so the caller can warn.
        /// </summary>
        internal static uint Parse(string list, IReadOnlyDictionary<string, int> supported, List<string> ignored)
        {
            if (string.IsNullOrWhiteSpace(list))
                return 0u;

            uint mask = 0u;
            string[] entries = list.Split(',');
            for (int i = 0; i < entries.Length; i++)
            {
                string name = entries[i].Trim();
                if (name.Length == 0)
                    continue;

                if (TryFind(supported, name, out int value) && value >= 0 && value <= MaxCauseValue)
                {
                    mask |= 1u << value;
                    continue;
                }

                if (ignored != null && !ContainsIgnoreCase(ignored, name))
                    ignored.Add(name);
            }

            return mask;
        }

        /// <summary>True when <paramref name="causeOfDeath"/>'s bit is set.</summary>
        internal static bool Contains(uint mask, int causeOfDeath)
        {
            return causeOfDeath >= 0 && causeOfDeath <= MaxCauseValue && (mask & (1u << causeOfDeath)) != 0u;
        }

        private static bool TryFind(IReadOnlyDictionary<string, int> supported, string name, out int value)
        {
            value = 0;
            if (supported == null)
                return false;

            foreach (KeyValuePair<string, int> entry in supported)
            {
                if (string.Equals(entry.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = entry.Value;
                    return true;
                }
            }

            return false;
        }

        private static bool ContainsIgnoreCase(List<string> names, string name)
        {
            for (int i = 0; i < names.Count; i++)
            {
                if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
