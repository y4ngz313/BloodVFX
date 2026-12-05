using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The causes of death a gib death may be selected for (#1301), on the running game's
    /// CauseOfDeath enum. "Deaths That Burst The Body" names outside this set are ignored with one warning
    /// that says why.
    ///
    /// <para>The set is the vetted allow-list in <see cref="BloodFXGibCauseList"/>, which holds the
    /// supported and the refused causes with their evidence: a cause is on it only when every
    /// vanilla path delivering it tolerates a fatal death without a body. It is mapped by name, so
    /// a listed cause the running game does not define is simply absent.</para>
    /// </summary>
    internal static class BloodFXGibCauses
    {
        private static IReadOnlyDictionary<string, int> _allByName;
        private static IReadOnlyDictionary<string, int> _byName;
        private static HashSet<CauseOfDeath> _supported;
        private static uint _supportedMask;
        private static bool _supportedMaskBuilt;

        /// <summary>Causes gib deaths support.</summary>
        internal static HashSet<CauseOfDeath> Supported
        {
            get
            {
                if (_supported == null)
                {
                    var supported = new HashSet<CauseOfDeath>();
                    foreach (KeyValuePair<string, int> cause in SupportedByName)
                        supported.Add((CauseOfDeath)cause.Value);
                    _supported = supported;
                }

                return _supported;
            }
        }

        /// <summary>Every CauseOfDeath member of the running game, name to value.</summary>
        internal static IReadOnlyDictionary<string, int> AllByName
        {
            get
            {
                if (_allByName == null)
                {
                    var all = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    foreach (CauseOfDeath cause in Enum.GetValues(typeof(CauseOfDeath)))
                        all[cause.ToString()] = (int)cause;
                    _allByName = all;
                }

                return _allByName;
            }
        }

        /// <summary>The allow-list as name to enum value, the shape <see cref="BloodFXCauseMask.Parse"/> takes.</summary>
        internal static IReadOnlyDictionary<string, int> SupportedByName
        {
            get
            {
                if (_byName == null)
                    _byName = BloodFXGibCauseList.SelectSupported(AllByName);

                return _byName;
            }
        }

        /// <summary>True when the CauseOfDeath value <paramref name="causeOfDeath"/> is supported.</summary>
        internal static bool IsSupported(int causeOfDeath)
        {
            return Supported.Contains((CauseOfDeath)causeOfDeath);
        }

        /// <summary>
        /// The supported causes as a cause mask (one bit per CauseOfDeath value), built once: the
        /// cause-path filter of <see cref="BloodFXGibResolver"/> (#1414).
        /// </summary>
        internal static uint SupportedCauseMask
        {
            get
            {
                if (!_supportedMaskBuilt)
                {
                    uint mask = 0u;
                    foreach (KeyValuePair<string, int> cause in SupportedByName)
                    {
                        if (cause.Value >= 0 && cause.Value <= BloodFXCauseMask.MaxCauseValue)
                            mask |= 1u << cause.Value;
                    }

                    _supportedMask = mask;
                    _supportedMaskBuilt = true;
                }

                return _supportedMask;
            }
        }

        /// <summary>Comma-separated supported names, for the config description and warnings.</summary>
        internal static string SupportedNames
        {
            get
            {
                var names = new List<string>(Supported.Count);
                foreach (CauseOfDeath cause in Supported)
                    names.Add(cause.ToString());
                names.Sort(StringComparer.Ordinal);
                return string.Join(", ", names);
            }
        }

        /// <summary>"Name (why)" for each cause name the config listed but gib deaths ignore.</summary>
        internal static string ExplainIgnored(IReadOnlyList<string> ignored)
        {
            return BloodFXGibCauseList.ExplainIgnored(ignored, AllByName);
        }

        /// <summary>Names of the causes set in <paramref name="mask"/>, for logs.</summary>
        internal static string Describe(uint mask)
        {
            if (mask == 0u)
                return "none";

            var names = new List<string>();
            for (int value = 0; value <= BloodFXCauseMask.MaxCauseValue; value++)
            {
                if (BloodFXCauseMask.Contains(mask, value))
                    names.Add(Enum.IsDefined(typeof(CauseOfDeath), value) ? ((CauseOfDeath)value).ToString() : value.ToString());
            }

            return string.Join(", ", names);
        }
    }
}
