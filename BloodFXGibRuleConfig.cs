using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using BepInEx.Configuration;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The gore rule keys only Custom reads: the cause-path chance and the partial rules (section
    /// 2 - Gore Deaths), the velocity rules (9 - Advanced), and one effect and chance per
    /// <see cref="BloodFXGibSourceTable"/> source plus the Stranger chainsaw's effect and chance,
    /// which issue its Policy.v5 source allowance (3 - Gore By Killer). Every key is the host's:
    /// only the host reads them, and only while 'Gore Deaths' is Custom, into the
    /// <see cref="BloodFXGibRules"/> and <see cref="BloodFXGibSourceAllowances"/> its policy
    /// carries; a client's own values never decide anything.
    /// </summary>
    internal sealed class BloodFXGibRuleConfig
    {
        internal const string DeathChanceKey = "Burst Chance";
        internal const string PartialCausesKey = "Limb Loss Deaths";
        internal const string PartialChanceKey = "Limb Loss Chance";
        internal const string PartialLimbsKey = "Limbs That Can Come Off";
        internal const string FullVelocityKey = "Burst Speed";
        internal const string PartialVelocityKey = "Limb Loss Speed";

        internal const int DefaultDeathChance = 100;
        internal const string DefaultPartialCauses = "";
        internal const int DefaultPartialChance = 0;
        internal const string DefaultPartialLimbs = "head,arm,leg";
        internal const int DefaultSourceChance = 100;

        /// <summary>"Stranger Chainsaw Effect": the allowance of <see cref="BloodFXGibSourceAllowances.StrangerChainsawKey"/>.</summary>
        internal const string StrangerChainsawKindKey = "Stranger Chainsaw Effect";
        internal const string StrangerChainsawChanceKey = "Stranger Chainsaw Chance";

        /// <summary>The finisher's variant picks Full, Partial or Split (<see cref="BloodFXGibSourceAllowances.VariantKindMask"/>).</summary>
        internal const string VariantChoice = "Variant";

        /// <summary>The Stranger chainsaw's choices, the default first.</summary>
        internal static readonly string[] StrangerChainsawChoices = { VariantChoice, "Full", "Partial", "Split", "Off" };

        /// <summary>"Creature Head Crush Effect": the allowance of <see cref="BloodFXGibSourceAllowances.HeadCrushKey"/>.</summary>
        internal const string HeadCrushKindKey = "Creature Head Crush Effect";
        internal const string HeadCrushChanceKey = "Creature Head Crush Chance";

        /// <summary>The head crush's choices, the default first.</summary>
        internal static readonly string[] HeadCrushChoices = { "Crush", "Off" };

        /// <summary>"Creature Throw Impact Effect": the allowance of <see cref="BloodFXGibSourceAllowances.ThrowImpactKey"/>.</summary>
        internal const string ThrowImpactKindKey = "Creature Throw Impact Effect";
        internal const string ThrowImpactChanceKey = "Creature Throw Impact Chance";

        /// <summary>Allows both Full and Partial (<see cref="BloodFXGibSourceAllowances.ThrowImpactKindMask"/>).</summary>
        internal const string ThrowImpactBothChoice = "Both";

        /// <summary>The throw impact's choices, the default first.</summary>
        internal static readonly string[] ThrowImpactChoices = { ThrowImpactBothChoice, "Full", "Partial", "Off" };

        // What each source's effect choices do; same order as BloodFXGibSourceTable.
        private static readonly string[] SourceEffectDescriptions =
        {
            "What a Jester kill does to the body: Full bursts it, Off keeps the normal death.",
            "What a Ghost Girl kill does to the body: Full bursts it, Off keeps the normal death.",
            "What an Eyeless Dog kill does to the body: Tear lets the dog rip off one or two limbs while it shakes the body, "
            + "Off keeps the normal death.",
            "What a Forest Giant kill does: Spill throws flesh and blood from its mouth, Off keeps the normal death; "
            + "the body count stays normal either way.",
            "What a Cadaver Bloom kill does: Spill throws flesh and blood from the bursting bloom, Off keeps the normal death; "
            + "the body count stays normal either way.",
            "What a kill by another mod's creature that asks BloodVFX for gore does: Full bursts the body, Off keeps the normal death.",
            "What an Earth Leviathan kill does: Spill throws flesh and blood from its mouth, Off keeps the normal death; "
            + "the body count stays normal either way."
        };

        // Whose kill each source's chance rolls for; same order as BloodFXGibSourceTable.
        private static readonly string[] SourceKills =
        {
            "a Jester kill",
            "a Ghost Girl kill",
            "an Eyeless Dog kill",
            "a Forest Giant kill",
            "a Cadaver Bloom kill",
            "a kill by another mod's creature",
            "an Earth Leviathan kill"
        };

        internal readonly ConfigEntry<int> DeathChance;
        internal readonly ConfigEntry<string> PartialCauses;
        internal readonly ConfigEntry<int> PartialChance;
        internal readonly ConfigEntry<string> PartialLimbs;
        internal readonly ConfigEntry<float> FullVelocity;
        internal readonly ConfigEntry<float> PartialVelocity;

        /// <summary>"&lt;ConfigName&gt; Death Effect", one per source in table order.</summary>
        internal readonly ConfigEntry<string>[] SourceKinds;

        /// <summary>"&lt;ConfigName&gt; Death Chance", one per source in table order.</summary>
        internal readonly ConfigEntry<int>[] SourceChances;

        /// <summary><see cref="StrangerChainsawKindKey"/>, one of <see cref="StrangerChainsawChoices"/>.</summary>
        internal readonly ConfigEntry<string> StrangerChainsawKind;

        /// <summary><see cref="StrangerChainsawChanceKey"/>, 0-100.</summary>
        internal readonly ConfigEntry<int> StrangerChainsawChance;

        /// <summary><see cref="HeadCrushKindKey"/>, one of <see cref="HeadCrushChoices"/>.</summary>
        internal readonly ConfigEntry<string> HeadCrushKind;

        /// <summary><see cref="HeadCrushChanceKey"/>, 0-100.</summary>
        internal readonly ConfigEntry<int> HeadCrushChance;

        /// <summary><see cref="ThrowImpactKindKey"/>, one of <see cref="ThrowImpactChoices"/>.</summary>
        internal readonly ConfigEntry<string> ThrowImpactKind;

        /// <summary><see cref="ThrowImpactChanceKey"/>, 0-100.</summary>
        internal readonly ConfigEntry<int> ThrowImpactChance;

        private readonly ConfigEntryBase[] _policyEntries;
        private readonly BloodFXGibSourceRule[] _readSources = new BloodFXGibSourceRule[BloodFXGibSourceTable.Count];

        private BloodFXGibRuleConfig(
            ConfigEntry<int> deathChance,
            ConfigEntry<string> partialCauses,
            ConfigEntry<int> partialChance,
            ConfigEntry<string> partialLimbs,
            ConfigEntry<float> fullVelocity,
            ConfigEntry<float> partialVelocity,
            ConfigEntry<string>[] sourceKinds,
            ConfigEntry<int>[] sourceChances,
            ConfigEntry<string> strangerChainsawKind,
            ConfigEntry<int> strangerChainsawChance,
            ConfigEntry<string> headCrushKind,
            ConfigEntry<int> headCrushChance,
            ConfigEntry<string> throwImpactKind,
            ConfigEntry<int> throwImpactChance)
        {
            DeathChance = deathChance;
            PartialCauses = partialCauses;
            PartialChance = partialChance;
            PartialLimbs = partialLimbs;
            FullVelocity = fullVelocity;
            PartialVelocity = partialVelocity;
            SourceKinds = sourceKinds;
            SourceChances = sourceChances;
            StrangerChainsawKind = strangerChainsawKind;
            StrangerChainsawChance = strangerChainsawChance;
            HeadCrushKind = headCrushKind;
            HeadCrushChance = headCrushChance;
            ThrowImpactKind = throwImpactKind;
            ThrowImpactChance = throwImpactChance;

            var entries = new List<ConfigEntryBase> { deathChance, partialCauses, partialChance, partialLimbs, fullVelocity, partialVelocity };
            for (int i = 0; i < sourceKinds.Length; i++)
            {
                entries.Add(sourceKinds[i]);
                entries.Add(sourceChances[i]);
            }

            entries.Add(strangerChainsawKind);
            entries.Add(strangerChainsawChance);
            entries.Add(headCrushKind);
            entries.Add(headCrushChance);
            entries.Add(throwImpactKind);
            entries.Add(throwImpactChance);
            _policyEntries = entries.ToArray();
        }

        /// <summary>Every key above: a change to any of them changes the host's policy.</summary>
        internal IEnumerable<ConfigEntryBase> PolicyEntries => _policyEntries;

        internal static string SourceKindKey(int index)
        {
            return BloodFXGibSourceTable.ConfigName(index) + " Death Effect";
        }

        internal static string SourceChanceKey(int index)
        {
            return BloodFXGibSourceTable.ConfigName(index) + " Death Chance";
        }

        /// <summary>
        /// The config names a source's kind key accepts, the source's default kind first: BepInEx
        /// reads any value not in the list (a typo, another case) as the first entry.
        /// </summary>
        internal static string[] AllowedKindNames(int index)
        {
            BloodFXGibKind defaultKind = BloodFXGibSourceTable.DefaultKind(index);
            var names = new List<string>(BloodFXGibKinds.MaxKindValue + 1) { BloodFXGibKinds.ConfigName(defaultKind) };
            for (int kind = 0; kind <= BloodFXGibKinds.MaxKindValue; kind++)
            {
                if ((BloodFXGibKind)kind != defaultKind && BloodFXGibSourceTable.Allows(index, (BloodFXGibKind)kind))
                    names.Add(BloodFXGibKinds.ConfigName((BloodFXGibKind)kind));
            }

            return names.ToArray();
        }

        internal static BloodFXGibRuleConfig Bind(ConfigFile config)
        {
            ConfigEntry<int> deathChance = config.Bind(BloodFXConfigSections.GoreDeaths, DeathChanceKey, DefaultDeathChance,
                new ConfigDescription(
                    "Percent chance that a death from one of those causes bursts the body." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<int>(0, 100)));

            ConfigEntry<string> partialCauses = config.Bind(BloodFXConfigSections.GoreDeaths, PartialCausesKey, DefaultPartialCauses,
                "Causes of death that tear off one limb and leave the body, comma-separated from the same list; empty for none."
                + BloodFXGoreDeaths.CustomOnly);

            ConfigEntry<int> partialChance = config.Bind(BloodFXConfigSections.GoreDeaths, PartialChanceKey, DefaultPartialChance,
                new ConfigDescription(
                    "Percent chance that a death from one of the causes in Limb Loss Deaths tears off a limb." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<int>(0, 100)));

            ConfigEntry<string> partialLimbs = config.Bind(BloodFXConfigSections.GoreDeaths, PartialLimbsKey, DefaultPartialLimbs,
                "Which limbs limb loss can take: head, arm, leg, comma-separated." + BloodFXGoreDeaths.CustomOnly);

            ConfigEntry<float> fullVelocity = config.Bind(BloodFXConfigSections.Advanced, FullVelocityKey, BloodFXGibRules.DefaultFullVelocity,
                new ConfigDescription(
                    "A death from most causes that throws the body at least this fast, in metres per second, bursts it (a turret "
                    + "throws at 40, a shotgun at 30); 0 turns it off. A killer in Gore By Killer follows its own setting."
                    + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<float>(0f, BloodFXGibRules.MaxVelocity)));

            ConfigEntry<float> partialVelocity = config.Bind(BloodFXConfigSections.Advanced, PartialVelocityKey, BloodFXGibRules.DefaultPartialVelocity,
                new ConfigDescription(
                    "A death that throws the body at least this fast, in metres per second, tears off a limb, or cuts the body "
                    + "in half for the Barber; 0 turns it off." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<float>(0f, BloodFXGibRules.MaxVelocity)));

            var sourceKinds = new ConfigEntry<string>[BloodFXGibSourceTable.Count];
            var sourceChances = new ConfigEntry<int>[BloodFXGibSourceTable.Count];
            for (int i = 0; i < BloodFXGibSourceTable.Count; i++)
            {
                sourceKinds[i] = config.Bind(BloodFXConfigSections.GoreByKiller, SourceKindKey(i),
                    BloodFXGibKinds.ConfigName(BloodFXGibSourceTable.DefaultKind(i)),
                    new ConfigDescription(
                        SourceEffectDescriptions[i] + BloodFXGoreDeaths.CustomOnly, new AcceptableValueList<string>(AllowedKindNames(i))));

                sourceChances[i] = config.Bind(BloodFXConfigSections.GoreByKiller, SourceChanceKey(i), DefaultSourceChance,
                    new ConfigDescription(
                        $"Percent chance that {SourceKills[i]} gets its death effect; otherwise the death stays normal."
                        + BloodFXGoreDeaths.CustomOnly,
                        new AcceptableValueRange<int>(0, 100)));
            }

            ConfigEntry<string> strangerChainsawKind = config.Bind(BloodFXConfigSections.GoreByKiller, StrangerChainsawKindKey, VariantChoice,
                new ConfigDescription(
                    "What the Stranger's chainsaw finisher does to the body. Variant lets each finisher pick (burst, cut in half "
                    + "or one limb), Full, Split or Partial (one limb) allows only that, and Off keeps the normal death."
                    + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueList<string>(StrangerChainsawChoices)));

            ConfigEntry<int> strangerChainsawChance = config.Bind(BloodFXConfigSections.GoreByKiller, StrangerChainsawChanceKey, DefaultSourceChance,
                new ConfigDescription(
                    "Percent chance that a chainsaw finisher gets its effect; otherwise the death stays normal. Standard and "
                    + "Explosions Only use 100." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<int>(0, 100)));

            ConfigEntry<string> headCrushKind = config.Bind(BloodFXConfigSections.GoreByKiller, HeadCrushKindKey, HeadCrushChoices[0],
                new ConfigDescription(
                    "What a creature's head-crush kill does to the body. Crush destroys the head and leaves the rest of the body "
                    + "whole, with a burst of blood at the neck; Off keeps the normal death. It is off when head is not in Limbs "
                    + "That Can Come Off." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueList<string>(HeadCrushChoices)));

            ConfigEntry<int> headCrushChance = config.Bind(BloodFXConfigSections.GoreByKiller, HeadCrushChanceKey, DefaultSourceChance,
                new ConfigDescription(
                    "Percent chance that a creature's head-crush kill crushes the head; otherwise the death stays normal. "
                    + "Standard and Explosions Only use 100." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<int>(0, 100)));

            ConfigEntry<string> throwImpactKind = config.Bind(BloodFXConfigSections.GoreByKiller, ThrowImpactKindKey, ThrowImpactBothChoice,
                new ConfigDescription(
                    "What a creature's throw-into-surface kill does to the body. Both lets the kill pick Full (burst) or Partial "
                    + "(one limb), Full or Partial allows only that, and Off keeps the normal death."
                    + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueList<string>(ThrowImpactChoices)));

            ConfigEntry<int> throwImpactChance = config.Bind(BloodFXConfigSections.GoreByKiller, ThrowImpactChanceKey, DefaultSourceChance,
                new ConfigDescription(
                    "Percent chance that a creature's throw-into-surface kill gets its effect; otherwise the death stays normal. "
                    + "Standard and Explosions Only use 100." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<int>(0, 100)));

            return new BloodFXGibRuleConfig(
                deathChance, partialCauses, partialChance, partialLimbs, fullVelocity, partialVelocity, sourceKinds, sourceChances,
                strangerChainsawKind, strangerChainsawChance, headCrushKind, headCrushChance, throwImpactKind, throwImpactChance);
        }

        /// <summary>Raises <paramref name="handler"/> whenever any key above changes.</summary>
        internal void SubscribeSettingChanged(EventHandler handler)
        {
            DeathChance.SettingChanged += handler;
            PartialCauses.SettingChanged += handler;
            PartialChance.SettingChanged += handler;
            PartialLimbs.SettingChanged += handler;
            FullVelocity.SettingChanged += handler;
            PartialVelocity.SettingChanged += handler;
            for (int i = 0; i < SourceKinds.Length; i++)
            {
                SourceKinds[i].SettingChanged += handler;
                SourceChances[i].SettingChanged += handler;
            }

            StrangerChainsawKind.SettingChanged += handler;
            StrangerChainsawChance.SettingChanged += handler;
            HeadCrushKind.SettingChanged += handler;
            HeadCrushChance.SettingChanged += handler;
            ThrowImpactKind.SettingChanged += handler;
            ThrowImpactChance.SettingChanged += handler;
        }

        /// <summary>
        /// The rules these values describe. Chances are clamped to 0-100 and velocities to
        /// 0-<see cref="BloodFXGibRules.MaxVelocity"/> (not a number reads as 0, off); a source kind
        /// that does not parse or that its source does not allow reads as the source's default
        /// kind. Partial causes go through the 'Deaths That Burst The Body' parser and vetted list
        /// (<paramref name="supportedCauses"/>); names it ignores land in
        /// <paramref name="ignoredCauses"/>, unknown limbs in <paramref name="ignoredLimbs"/>.
        /// </summary>
        internal BloodFXGibRules Read(
            uint roundSalt,
            byte hostKindMask,
            IReadOnlyDictionary<string, int> supportedCauses,
            List<string> ignoredCauses,
            List<string> ignoredLimbs)
        {
            for (int i = 0; i < _readSources.Length; i++)
            {
                BloodFXGibKind kind = BloodFXGibKinds.TryParseConfigName(SourceKinds[i].Value, out BloodFXGibKind parsed)
                    && BloodFXGibSourceTable.Allows(i, parsed)
                        ? parsed
                        : BloodFXGibSourceTable.DefaultKind(i);
                _readSources[i] = new BloodFXGibSourceRule(kind, ClampChance(SourceChances[i].Value));
            }

            return new BloodFXGibRules(
                roundSalt,
                ClampChance(DeathChance.Value),
                BloodFXCauseMask.Parse(PartialCauses.Value, supportedCauses, ignoredCauses),
                ClampChance(PartialChance.Value),
                BloodFXGibLimbList.Parse(PartialLimbs.Value, ignoredLimbs),
                hostKindMask,
                ClampVelocity(FullVelocity.Value),
                ClampVelocity(PartialVelocity.Value),
                _readSources);
        }

        /// <summary>
        /// The source allowances these values describe (#1702): the Stranger chainsaw's, with the
        /// kinds <see cref="StrangerChainsawKindMask"/> reads, the head crush's, with the kind
        /// <see cref="HeadCrushKindMask"/> reads, and the throw impact's, with the kinds
        /// <see cref="ThrowImpactKindMask"/> reads; chances clamped to 0-100.
        /// </summary>
        internal BloodFXGibSourceAllowances ReadAllowances()
        {
            return BloodFXGibSourceAllowances.From(
                new BloodFXGibSourceAllowance(
                    BloodFXGibSourceAllowances.StrangerChainsawKey,
                    StrangerChainsawKindMask(StrangerChainsawKind.Value),
                    ClampChance(StrangerChainsawChance.Value)),
                new BloodFXGibSourceAllowance(
                    BloodFXGibSourceAllowances.HeadCrushKey, HeadCrushKindMask(HeadCrushKind.Value), ClampChance(HeadCrushChance.Value)),
                new BloodFXGibSourceAllowance(
                    BloodFXGibSourceAllowances.ThrowImpactKey,
                    ThrowImpactKindMask(ThrowImpactKind.Value),
                    ClampChance(ThrowImpactChance.Value)));
        }

        /// <summary>
        /// The kinds a throw-impact choice allows: Both Full and Partial; Full or Partial that kind
        /// alone; Off none. Any other value (ignoring case and surrounding whitespace) reads as
        /// Both, the default.
        /// </summary>
        internal static byte ThrowImpactKindMask(string value)
        {
            if (!BloodFXGibKinds.TryParseConfigName(value, out BloodFXGibKind kind))
                return BloodFXGibSourceAllowances.ThrowImpactKindMask;

            if (kind == BloodFXGibKind.None)
                return 0;

            byte bit = BloodFXGibKinds.Bit(kind);
            return (BloodFXGibSourceAllowances.ThrowImpactKindMask & bit) != 0 ? bit : BloodFXGibSourceAllowances.ThrowImpactKindMask;
        }

        /// <summary>
        /// The kinds a head crush choice allows: Off none (ignoring case and surrounding
        /// whitespace); any other value reads as Crush, the default, which allows Partial.
        /// </summary>
        internal static byte HeadCrushKindMask(string value)
        {
            return BloodFXGibKinds.TryParseConfigName(value, out BloodFXGibKind kind) && kind == BloodFXGibKind.None
                ? (byte)0
                : BloodFXGibSourceAllowances.HeadCrushKindMask;
        }

        /// <summary>
        /// The kinds a Stranger chainsaw choice allows: Variant Full, Partial and Split; Full,
        /// Partial or Split that kind alone; Off none. Any other value (ignoring case and
        /// surrounding whitespace) reads as Variant, the default.
        /// </summary>
        internal static byte StrangerChainsawKindMask(string value)
        {
            if (!BloodFXGibKinds.TryParseConfigName(value, out BloodFXGibKind kind))
                return BloodFXGibSourceAllowances.VariantKindMask;

            if (kind == BloodFXGibKind.None)
                return 0;

            byte bit = BloodFXGibKinds.Bit(kind);
            return (BloodFXGibSourceAllowances.VariantKindMask & bit) != 0 ? bit : BloodFXGibSourceAllowances.VariantKindMask;
        }

        /// <summary>The raw values, for the startup log line.</summary>
        internal string Describe()
        {
            var text = new StringBuilder(256);
            text.Append("gibDeathChance=").Append(DeathChance.Value.ToString(CultureInfo.InvariantCulture))
                .Append(", gibPartialCauses='").Append(PartialCauses.Value).Append('\'')
                .Append(", gibPartialChance=").Append(PartialChance.Value.ToString(CultureInfo.InvariantCulture))
                .Append(", gibPartialLimbs='").Append(PartialLimbs.Value).Append('\'')
                .Append(", gibFullVelocity=").Append(FullVelocity.Value.ToString(CultureInfo.InvariantCulture))
                .Append(", gibPartialVelocity=").Append(PartialVelocity.Value.ToString(CultureInfo.InvariantCulture))
                .Append(", gibSources=[");
            for (int i = 0; i < SourceKinds.Length; i++)
            {
                if (i > 0)
                    text.Append(", ");

                text.Append(BloodFXGibSourceTable.ConfigName(i)).Append(": ").Append(SourceKinds[i].Value)
                    .Append(' ').Append(SourceChances[i].Value.ToString(CultureInfo.InvariantCulture)).Append('%');
            }

            text.Append("], strangerChainsaw=").Append(StrangerChainsawKind.Value).Append(' ')
                .Append(StrangerChainsawChance.Value.ToString(CultureInfo.InvariantCulture)).Append('%')
                .Append(", headCrush=").Append(HeadCrushKind.Value).Append(' ')
                .Append(HeadCrushChance.Value.ToString(CultureInfo.InvariantCulture)).Append('%')
                .Append(", throwImpact=").Append(ThrowImpactKind.Value).Append(' ')
                .Append(ThrowImpactChance.Value.ToString(CultureInfo.InvariantCulture)).Append('%');
            return text.ToString();
        }

        private static byte ClampChance(int chance)
        {
            return (byte)(chance < 0 ? 0 : chance > BloodFXGibRules.MaxChance ? BloodFXGibRules.MaxChance : chance);
        }

        private static float ClampVelocity(float velocity)
        {
            return float.IsNaN(velocity) || velocity < 0f ? 0f : velocity > BloodFXGibRules.MaxVelocity ? BloodFXGibRules.MaxVelocity : velocity;
        }
    }
}
