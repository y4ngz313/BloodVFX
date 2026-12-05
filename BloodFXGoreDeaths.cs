using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>The host's 'Gore Deaths' choice.</summary>
    internal enum BloodFXGoreDeathsMode
    {
        Standard,
        ExplosionsOnly,
        Off,
        Custom
    }

    /// <summary>The gore part of <see cref="BloodFXPolicyInputs"/>: what 'Gore Deaths' decides.</summary>
    internal readonly struct BloodFXGoreInputs
    {
        internal readonly bool GibDeathsEnabled;
        internal readonly uint CauseMask;
        internal readonly BloodFXGibRules Rules;
        internal readonly BloodFXGibImpactRules Impact;
        internal readonly BloodFXGibSourceAllowances Allowances;

        internal BloodFXGoreInputs(
            bool gibDeathsEnabled,
            uint causeMask,
            in BloodFXGibRules rules,
            in BloodFXGibImpactRules impact,
            in BloodFXGibSourceAllowances allowances)
        {
            GibDeathsEnabled = gibDeathsEnabled;
            CauseMask = causeMask;
            Rules = rules;
            Impact = impact;
            Allowances = allowances;
        }
    }

    /// <summary>
    /// 'Gore Deaths', the host's one choice of which deaths burst a body or tear off a limb, and
    /// the gore inputs each choice gives the host's policy. Plain BCL.
    ///
    /// <para>Standard is what the settings used only when Gore Deaths is Custom give at their
    /// defaults. Explosions Only bursts Blast deaths alone: no velocity rule, no partial cause,
    /// every killer's own rule Off and no impact tears, while the Stranger chainsaw, the creature
    /// head crush and the creature throw impact keep their default allowances. Off is Standard with
    /// gore deaths off. Custom is what those settings read. Only the host decides; clients follow
    /// the policy it issues, so the choice adds nothing to any message.</para>
    /// </summary>
    internal static class BloodFXGoreDeaths
    {
        internal const string Standard = "Standard";
        internal const string ExplosionsOnly = "Explosions Only";
        internal const string Off = "Off";
        internal const string Custom = "Custom";

        /// <summary>The choices, the default first: BepInEx reads any other value as the first.</summary>
        internal static readonly string[] Choices = { Standard, ExplosionsOnly, Off, Custom };

        /// <summary>The setting that lists the causes of death that burst the body under Custom.</summary>
        internal const string BurstCausesKey = "Deaths That Burst The Body";

        /// <summary><see cref="BurstCausesKey"/> default, and the causes Standard and Explosions Only burst.</summary>
        internal const string DefaultBurstCauses = "Blast";

        /// <summary>The scope sentence that ends every setting only Custom reads.</summary>
        internal const string CustomOnly = " Host decides; used only when Gore Deaths is Custom.";

        // Explosions Only: every killer's own rule Off at 0%. Copied by the rules, never written.
        private static readonly BloodFXGibSourceRule[] NoSourceRules = new BloodFXGibSourceRule[BloodFXGibSourceTable.Count];

        /// <summary>The choice <paramref name="value"/> names exactly; anything else, other case included, reads as Standard.</summary>
        internal static BloodFXGoreDeathsMode Parse(string value)
        {
            switch (value)
            {
                case ExplosionsOnly:
                    return BloodFXGoreDeathsMode.ExplosionsOnly;
                case Off:
                    return BloodFXGoreDeathsMode.Off;
                case Custom:
                    return BloodFXGoreDeathsMode.Custom;
                default:
                    return BloodFXGoreDeathsMode.Standard;
            }
        }

        /// <summary>
        /// The gore part of the host's policy inputs under <paramref name="mode"/>. Custom is
        /// <paramref name="custom"/>, what the settings used only under Custom read with the
        /// master switch; every other mode ignores it, so the host reads those settings only under
        /// Custom. Impact tears are on only when this machine can show them
        /// (<paramref name="hostShowsImpactTears"/>).
        /// </summary>
        internal static BloodFXGoreInputs ForHost(
            BloodFXGoreDeathsMode mode,
            bool bloodEffectsEnabled,
            in BloodFXGoreInputs custom,
            uint roundSalt,
            byte hostKindMask,
            bool hostShowsImpactTears,
            IReadOnlyDictionary<string, int> supportedCauses)
        {
            if (mode == BloodFXGoreDeathsMode.Custom)
                return custom;

            uint blast = BloodFXCauseMask.Parse(DefaultBurstCauses, supportedCauses, null);
            if (mode == BloodFXGoreDeathsMode.ExplosionsOnly)
            {
                var explosions = new BloodFXGibRules(
                    roundSalt, BloodFXGibRules.MaxChance, 0u, 0, BloodFXGibLimbs.All, hostKindMask, 0f, 0f, NoSourceRules);
                return new BloodFXGoreInputs(
                    bloodEffectsEnabled, blast, explosions, BloodFXGibImpactRules.Off, BloodFXGibSourceAllowances.Defaults);
            }

            return new BloodFXGoreInputs(
                bloodEffectsEnabled && mode != BloodFXGoreDeathsMode.Off,
                blast,
                BloodFXGibRules.Defaults(roundSalt, hostKindMask),
                hostShowsImpactTears ? BloodFXGibImpactRules.Defaults : BloodFXGibImpactRules.Off,
                BloodFXGibSourceAllowances.Defaults);
        }
    }
}
