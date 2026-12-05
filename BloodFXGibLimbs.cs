using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>The limbs a partial gib may take (#1414). Travels in Policy.v2; bits are only appended.</summary>
    [Flags]
    internal enum BloodFXGibLimbs : byte
    {
        None = 0,
        Head = 1,
        Arm = 2,
        Leg = 4,
        All = Head | Arm | Leg
    }

    /// <summary>"Limbs That Can Come Off" parsing. Plain BCL.</summary>
    internal static class BloodFXGibLimbList
    {
        private static readonly string[] Names = { "head", "arm", "leg" };
        private static readonly BloodFXGibLimbs[] Limbs = { BloodFXGibLimbs.Head, BloodFXGibLimbs.Arm, BloodFXGibLimbs.Leg };

        /// <summary>
        /// Parses a comma-separated list of limb names (head, arm, leg), ignoring case and
        /// surrounding whitespace; empty entries are skipped. Any other name sets nothing and is
        /// appended once to <paramref name="ignored"/> (when given) so the caller can warn.
        /// </summary>
        internal static BloodFXGibLimbs Parse(string list, List<string> ignored)
        {
            if (string.IsNullOrWhiteSpace(list))
                return BloodFXGibLimbs.None;

            BloodFXGibLimbs limbs = BloodFXGibLimbs.None;
            string[] entries = list.Split(',');
            for (int i = 0; i < entries.Length; i++)
            {
                string name = entries[i].Trim();
                if (name.Length == 0)
                    continue;

                int index = IndexOf(name);
                if (index >= 0)
                {
                    limbs |= Limbs[index];
                    continue;
                }

                if (ignored != null && !ContainsIgnoreCase(ignored, name))
                    ignored.Add(name);
            }

            return limbs;
        }

        /// <summary>The config spelling of <paramref name="limbs"/> ("head,arm,leg"), "none" when empty.</summary>
        internal static string Describe(BloodFXGibLimbs limbs)
        {
            var names = new List<string>(Names.Length);
            for (int i = 0; i < Limbs.Length; i++)
            {
                if ((limbs & Limbs[i]) != 0)
                    names.Add(Names[i]);
            }

            return names.Count == 0 ? "none" : string.Join(",", names);
        }

        private static int IndexOf(string name)
        {
            for (int i = 0; i < Names.Length; i++)
            {
                if (string.Equals(Names[i], name, StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return -1;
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
