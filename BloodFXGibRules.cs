using System;
using System.Globalization;
using System.Text;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>One killer's rule: the kind its deaths get, and the chance (0-100) they get it.</summary>
    internal readonly struct BloodFXGibSourceRule
    {
        internal readonly BloodFXGibKind Kind;
        internal readonly byte Chance;

        internal BloodFXGibSourceRule(BloodFXGibKind kind, byte chance)
        {
            Kind = kind;
            Chance = chance;
        }
    }

    /// <summary>
    /// The host's gib rules (#1414, #1571), carried in Policy.v3 so every peer decides a death the
    /// way the host does, and without the velocity rules in Policy.v2 for BloodVFX 1.1.0 peers.
    /// Immutable. Plain BCL.
    ///
    /// <para>v2 layout (appended after the Policy.v1 fields, little-endian): round salt uint | death
    /// chance byte | partial cause mask uint | partial chance byte | partial limbs byte | host kind
    /// mask byte | source count byte (= <see cref="BloodFXGibSourceTable.V2SlotCount"/>) | that
    /// many (kind byte, chance byte) pairs in BloodVFX 1.1.0's slot order, a retired source's slot
    /// Off. <see cref="PayloadBytesV2"/> bytes. Rules read from it have no velocity rules.</para>
    ///
    /// <para>v3 layout: the v2 fields up to the host kind mask | source count byte (=
    /// <see cref="BloodFXGibSourceTable.V3SourceCount"/>) | that many pairs in source-table order |
    /// full velocity float m/s | partial velocity float m/s. <see cref="PayloadBytesV3"/> bytes.
    /// v7 layout: the v3 layout with every source row (source count byte =
    /// <see cref="BloodFXGibSourceTable.Count"/>), <see cref="PayloadBytesV7"/> bytes. Rules read
    /// from v2 or v3 have no Earth Leviathan rule: it reads Off.</para>
    ///
    /// <para>Decoding is strict: a chance above 100, another source count, a source kind its
    /// source (or retired slot) does not allow, limb bits outside <see cref="BloodFXGibLimbs.All"/>,
    /// kind-mask bits outside 1..<see cref="BloodFXGibKinds.MaxKindValue"/> and a velocity that is
    /// not a number in 0..<see cref="MaxVelocity"/> reject the rules.</para>
    /// </summary>
    internal readonly struct BloodFXGibRules
    {
        internal const int PayloadBytesV2 = 29;
        internal const int PayloadBytesV3 = 33;
        internal const int PayloadBytesV7 = PayloadBytesV3 + 2;

        /// <summary>The highest chance, in percent.</summary>
        internal const byte MaxChance = 100;

        /// <summary>
        /// The highest velocity threshold, m/s: the fastest body velocity a claim carries
        /// (<c>BloodFXGibClaim.MaxBodySpeed</c>), so a higher one could never be met.
        /// </summary>
        internal const float MaxVelocity = 100f;

        /// <summary>"Burst Speed" default: a shotgun (30 m/s) or faster bursts the body.</summary>
        internal const float DefaultFullVelocity = 30f;

        /// <summary>"Limb Loss Speed" default: the Barber (14 m/s) and the spike trap (17 m/s) take a limb or split.</summary>
        internal const float DefaultPartialVelocity = 12f;

        private const byte DefinedKindMask = 0x3E; // bits 1..5

        /// <summary>Host random, new every session and every round; seeds the chance rolls.</summary>
        internal readonly uint RoundSalt;

        /// <summary>"Burst Chance": the chance a death on the cause path ('Deaths That Burst The Body') bursts.</summary>
        internal readonly byte DeathChance;

        /// <summary>"Limb Loss Deaths", one bit per CauseOfDeath value.</summary>
        internal readonly uint PartialCauseMask;

        /// <summary>"Limb Loss Chance".</summary>
        internal readonly byte PartialChance;

        /// <summary>"Limbs That Can Come Off".</summary>
        internal readonly BloodFXGibLimbs PartialLimbs;

        /// <summary>The kinds the host's build has handlers for (<see cref="BloodFXGibKinds.Bit"/> per kind).</summary>
        internal readonly byte HostKindMask;

        /// <summary>
        /// The rules carry the velocity rules (#1571): issued by a host on this build or read from
        /// Policy.v3. False for rules read from Policy.v2, which decide deaths without them.
        /// </summary>
        internal readonly bool HasVelocityRules;

        /// <summary>
        /// The rules carry the Earth Leviathan rule: issued by a host on this build or read from
        /// Policy.v7. False for rules read from Policy.v2 to Policy.v6, whose Earth Leviathan rule
        /// reads Off.
        /// </summary>
        internal readonly bool HasEarthLeviathanRule;

        /// <summary>"Burst Speed", m/s: a kept-body death at least this fast bursts (Full). 0 is off.</summary>
        internal readonly float FullVelocity;

        /// <summary>"Limb Loss Speed", m/s: a kept-body death at least this fast takes one limb (Partial) or splits. 0 is off.</summary>
        internal readonly float PartialVelocity;

        // Exactly BloodFXGibSourceTable.Count entries, never handed out: the rules stay immutable.
        // Null only in default(BloodFXGibRules), whose every source rule reads as Off.
        private readonly BloodFXGibSourceRule[] _sources;

        /// <summary>
        /// Rules with the velocity rules, the Earth Leviathan rule and every field as given.
        /// <paramref name="sources"/> holds one rule per <see cref="BloodFXGibSourceTable"/> entry,
        /// in table order; it is copied.
        /// </summary>
        internal BloodFXGibRules(
            uint roundSalt,
            byte deathChance,
            uint partialCauseMask,
            byte partialChance,
            BloodFXGibLimbs partialLimbs,
            byte hostKindMask,
            float fullVelocity,
            float partialVelocity,
            BloodFXGibSourceRule[] sources)
            : this(
                roundSalt, deathChance, partialCauseMask, partialChance, partialLimbs, hostKindMask,
                true, true, fullVelocity, partialVelocity, CopySources(sources))
        {
        }

        // Adopts ownedSources without a copy.
        private BloodFXGibRules(
            uint roundSalt,
            byte deathChance,
            uint partialCauseMask,
            byte partialChance,
            BloodFXGibLimbs partialLimbs,
            byte hostKindMask,
            bool hasVelocityRules,
            bool hasEarthLeviathanRule,
            float fullVelocity,
            float partialVelocity,
            BloodFXGibSourceRule[] ownedSources)
        {
            RoundSalt = roundSalt;
            DeathChance = deathChance;
            PartialCauseMask = partialCauseMask;
            PartialChance = partialChance;
            PartialLimbs = partialLimbs;
            HostKindMask = hostKindMask;
            HasVelocityRules = hasVelocityRules;
            HasEarthLeviathanRule = hasEarthLeviathanRule;
            FullVelocity = fullVelocity;
            PartialVelocity = partialVelocity;
            _sources = ownedSources;
        }

        /// <summary>The rule of the source at <paramref name="index"/>; Off at 0% when out of range.</summary>
        internal BloodFXGibSourceRule Source(int index)
        {
            return _sources != null && index >= 0 && index < _sources.Length ? _sources[index] : default;
        }

        /// <summary>
        /// Every config default: death chance 100, no partial causes, partial chance 0, every
        /// limb, each source's default kind at chance 100, and the velocity rules at their defaults.
        /// </summary>
        internal static BloodFXGibRules Defaults(uint roundSalt, byte hostKindMask)
        {
            var sources = new BloodFXGibSourceRule[BloodFXGibSourceTable.Count];
            for (int i = 0; i < sources.Length; i++)
                sources[i] = new BloodFXGibSourceRule(BloodFXGibSourceTable.DefaultKind(i), MaxChance);

            return new BloodFXGibRules(
                roundSalt, MaxChance, 0u, 0, BloodFXGibLimbs.All, hostKindMask,
                true, true, DefaultFullVelocity, DefaultPartialVelocity, sources);
        }

        internal BloodFXGibRules WithSalt(uint roundSalt)
        {
            return new BloodFXGibRules(
                roundSalt, DeathChance, PartialCauseMask, PartialChance, PartialLimbs, HostKindMask,
                HasVelocityRules, HasEarthLeviathanRule, FullVelocity, PartialVelocity, _sources);
        }

        /// <summary>Every field (the salt, the velocity rules and the Earth Leviathan flag included) and every source rule are equal.</summary>
        internal bool SameContentAs(in BloodFXGibRules other)
        {
            if (RoundSalt != other.RoundSalt
                || DeathChance != other.DeathChance
                || PartialCauseMask != other.PartialCauseMask
                || PartialChance != other.PartialChance
                || PartialLimbs != other.PartialLimbs
                || HostKindMask != other.HostKindMask
                || HasVelocityRules != other.HasVelocityRules
                || HasEarthLeviathanRule != other.HasEarthLeviathanRule
                || !FullVelocity.Equals(other.FullVelocity)
                || !PartialVelocity.Equals(other.PartialVelocity))
            {
                return false;
            }

            for (int i = 0; i < BloodFXGibSourceTable.Count; i++)
            {
                BloodFXGibSourceRule mine = Source(i);
                BloodFXGibSourceRule theirs = other.Source(i);
                if (mine.Kind != theirs.Kind || mine.Chance != theirs.Chance)
                    return false;
            }

            return true;
        }

        /// <summary>Appends the v2 rules to a payload already begun (no schema byte): no velocity rules, retired slots Off.</summary>
        internal void WriteV2(BloodFXWireWriter writer)
        {
            WriteHeader(writer);
            writer.WriteByte(BloodFXGibSourceTable.V2SlotCount);
            for (int slot = 0; slot < BloodFXGibSourceTable.V2SlotCount; slot++)
            {
                int index = BloodFXGibSourceTable.V2SlotIndex(slot);
                BloodFXGibSourceRule rule = index >= 0 ? Source(index) : default;
                writer.WriteByte((byte)rule.Kind);
                writer.WriteByte(rule.Chance);
            }
        }

        /// <summary>
        /// Appends the v3 rules to a payload already begun (no schema byte): the first
        /// <see cref="BloodFXGibSourceTable.V3SourceCount"/> source rows; rules without velocity
        /// rules write both thresholds 0 (off).
        /// </summary>
        internal void WriteV3(BloodFXWireWriter writer)
        {
            WriteRows(writer, BloodFXGibSourceTable.V3SourceCount);
        }

        /// <summary>Appends the v7 rules to a payload already begun (no schema byte): the v3 layout with every source row.</summary>
        internal void WriteV7(BloodFXWireWriter writer)
        {
            WriteRows(writer, BloodFXGibSourceTable.Count);
        }

        /// <summary>Reads rules written by <see cref="WriteV2"/>; they have no velocity rules. False on truncation or any value out of range.</summary>
        internal static bool TryReadV2(ref BloodFXWireReader reader, out BloodFXGibRules rules)
        {
            rules = default;
            if (!TryReadHeader(
                    ref reader, out uint roundSalt, out byte deathChance, out uint partialCauseMask, out byte partialChance,
                    out byte partialLimbs, out byte hostKindMask)
                || !reader.TryReadByte(out byte slotCount)
                || slotCount != BloodFXGibSourceTable.V2SlotCount)
            {
                return false;
            }

            var sources = new BloodFXGibSourceRule[BloodFXGibSourceTable.Count];
            for (int slot = 0; slot < BloodFXGibSourceTable.V2SlotCount; slot++)
            {
                if (!reader.TryReadByte(out byte kind) || !reader.TryReadByte(out byte chance))
                    return false;

                if (chance > MaxChance || kind > BloodFXGibKinds.MaxKindValue || !BloodFXGibSourceTable.V2SlotAllows(slot, (BloodFXGibKind)kind))
                    return false;

                int index = BloodFXGibSourceTable.V2SlotIndex(slot);
                if (index >= 0)
                    sources[index] = new BloodFXGibSourceRule((BloodFXGibKind)kind, chance);
            }

            rules = new BloodFXGibRules(
                roundSalt, deathChance, partialCauseMask, partialChance, (BloodFXGibLimbs)partialLimbs, hostKindMask,
                false, false, 0f, 0f, sources);
            return true;
        }

        /// <summary>
        /// Reads rules written by <see cref="WriteV3"/>; they have the velocity rules and no Earth
        /// Leviathan rule (Off). False on truncation or any value out of range.
        /// </summary>
        internal static bool TryReadV3(ref BloodFXWireReader reader, out BloodFXGibRules rules)
        {
            return TryReadRows(ref reader, BloodFXGibSourceTable.V3SourceCount, out rules);
        }

        /// <summary>
        /// Reads rules written by <see cref="WriteV7"/>; they have the velocity rules and the Earth
        /// Leviathan rule. False on truncation or any value out of range.
        /// </summary>
        internal static bool TryReadV7(ref BloodFXWireReader reader, out BloodFXGibRules rules)
        {
            return TryReadRows(ref reader, BloodFXGibSourceTable.Count, out rules);
        }

        /// <summary>A velocity threshold the rules may carry: a number in 0..<see cref="MaxVelocity"/>.</summary>
        internal static bool IsValidVelocity(float velocity)
        {
            return !float.IsNaN(velocity) && velocity >= 0f && velocity <= MaxVelocity;
        }

        /// <summary>"Jester Full 100%, Ghost Girl Off, …" for logs.</summary>
        internal string DescribeSources()
        {
            var text = new StringBuilder(160);
            for (int i = 0; i < BloodFXGibSourceTable.Count; i++)
            {
                if (i > 0)
                    text.Append(", ");

                BloodFXGibSourceRule rule = Source(i);
                text.Append(BloodFXGibSourceTable.ConfigName(i)).Append(' ').Append(BloodFXGibKinds.ConfigName(rule.Kind));
                if (rule.Kind != BloodFXGibKind.None)
                    text.Append(' ').Append(rule.Chance.ToString(CultureInfo.InvariantCulture)).Append('%');
            }

            return text.ToString();
        }

        /// <summary>"Full from 30 m/s, Partial from 12 m/s", "Full off, Partial off", or "none (Policy.v2)" for logs.</summary>
        internal string DescribeVelocity()
        {
            if (!HasVelocityRules)
                return "none (Policy.v2)";

            return "Full " + DescribeThreshold(FullVelocity) + ", Partial " + DescribeThreshold(PartialVelocity);
        }

        private static string DescribeThreshold(float velocity)
        {
            return velocity > 0f ? "from " + velocity.ToString("0.#", CultureInfo.InvariantCulture) + " m/s" : "off";
        }

        // The v3 layout with the first rowCount source rows.
        private void WriteRows(BloodFXWireWriter writer, int rowCount)
        {
            WriteHeader(writer);
            writer.WriteByte((byte)rowCount);
            for (int i = 0; i < rowCount; i++)
            {
                BloodFXGibSourceRule rule = Source(i);
                writer.WriteByte((byte)rule.Kind);
                writer.WriteByte(rule.Chance);
            }

            writer.WriteSingle(HasVelocityRules ? FullVelocity : 0f);
            writer.WriteSingle(HasVelocityRules ? PartialVelocity : 0f);
        }

        // Reads the v3 layout with exactly rowCount source rows; any row past them stays Off.
        private static bool TryReadRows(ref BloodFXWireReader reader, int rowCount, out BloodFXGibRules rules)
        {
            rules = default;
            if (!TryReadHeader(
                    ref reader, out uint roundSalt, out byte deathChance, out uint partialCauseMask, out byte partialChance,
                    out byte partialLimbs, out byte hostKindMask)
                || !reader.TryReadByte(out byte sourceCount)
                || sourceCount != rowCount)
            {
                return false;
            }

            var sources = new BloodFXGibSourceRule[BloodFXGibSourceTable.Count];
            for (int i = 0; i < rowCount; i++)
            {
                if (!reader.TryReadByte(out byte kind) || !reader.TryReadByte(out byte chance))
                    return false;

                if (chance > MaxChance || kind > BloodFXGibKinds.MaxKindValue || !BloodFXGibSourceTable.Allows(i, (BloodFXGibKind)kind))
                    return false;

                sources[i] = new BloodFXGibSourceRule((BloodFXGibKind)kind, chance);
            }

            if (!reader.TryReadSingle(out float fullVelocity)
                || !reader.TryReadSingle(out float partialVelocity)
                || !IsValidVelocity(fullVelocity)
                || !IsValidVelocity(partialVelocity))
            {
                return false;
            }

            rules = new BloodFXGibRules(
                roundSalt, deathChance, partialCauseMask, partialChance, (BloodFXGibLimbs)partialLimbs, hostKindMask,
                true, rowCount == BloodFXGibSourceTable.Count, fullVelocity, partialVelocity, sources);
            return true;
        }

        private void WriteHeader(BloodFXWireWriter writer)
        {
            writer.WriteUInt32(RoundSalt);
            writer.WriteByte(DeathChance);
            writer.WriteUInt32(PartialCauseMask);
            writer.WriteByte(PartialChance);
            writer.WriteByte((byte)PartialLimbs);
            writer.WriteByte(HostKindMask);
        }

        private static bool TryReadHeader(
            ref BloodFXWireReader reader,
            out uint roundSalt,
            out byte deathChance,
            out uint partialCauseMask,
            out byte partialChance,
            out byte partialLimbs,
            out byte hostKindMask)
        {
            partialCauseMask = 0u;
            partialChance = 0;
            partialLimbs = 0;
            hostKindMask = 0;
            deathChance = 0;
            if (!reader.TryReadUInt32(out roundSalt)
                || !reader.TryReadByte(out deathChance)
                || !reader.TryReadUInt32(out partialCauseMask)
                || !reader.TryReadByte(out partialChance)
                || !reader.TryReadByte(out partialLimbs)
                || !reader.TryReadByte(out hostKindMask))
            {
                return false;
            }

            return deathChance <= MaxChance
                && partialChance <= MaxChance
                && (partialLimbs & ~(int)BloodFXGibLimbs.All) == 0
                && (hostKindMask & ~DefinedKindMask) == 0;
        }

        private static BloodFXGibSourceRule[] CopySources(BloodFXGibSourceRule[] sources)
        {
            if (sources == null || sources.Length != BloodFXGibSourceTable.Count)
            {
                throw new ArgumentException(
                    $"Gib rules need exactly {BloodFXGibSourceTable.Count} source rules.", nameof(sources));
            }

            return (BloodFXGibSourceRule[])sources.Clone();
        }
    }

    /// <summary>
    /// One creature source's Policy.v5 allowance (#1702): the kinds a claim under its key may
    /// carry, and the chance a requested one is taken. Plain BCL.
    /// </summary>
    internal readonly struct BloodFXGibSourceAllowance
    {
        /// <summary>The key in the allowance's spelling; never a <see cref="BloodFXGibSourceTable"/> key.</summary>
        internal readonly string SourceKey;

        /// <summary>The kinds a claim may carry, <see cref="BloodFXGibKinds.Bit"/> per kind 1..5; 0 is Off.</summary>
        internal readonly byte KindMask;

        /// <summary>The chance (0-100) that a requested kind in <see cref="KindMask"/> is taken.</summary>
        internal readonly byte Chance;

        internal BloodFXGibSourceAllowance(string sourceKey, byte kindMask, byte chance)
        {
            SourceKey = sourceKey ?? string.Empty;
            KindMask = kindMask;
            Chance = chance;
        }

        /// <summary>True when <paramref name="kind"/> is one of 1..5 and in <see cref="KindMask"/>.</summary>
        internal bool Allows(BloodFXGibKind kind)
        {
            return BloodFXGibKinds.IsDefined((int)kind) && (KindMask & BloodFXGibKinds.Bit(kind)) != 0;
        }
    }

    /// <summary>
    /// The source allowances Policy.v5 appends to the Policy.v4 payload (#1702): a creature source
    /// whose killer picks one of several kinds per death (the Stranger's chainsaw finisher, by its
    /// variant) lists the kinds it may claim and their chance. The API gate and the owner's
    /// resolver use an allowance in place of the key's legacy rule ('Modded Creature Death Effect'); the
    /// host does so only for a claim from a peer that announced
    /// <see cref="BloodFXFeatures.GibSourceAllowances"/>. Immutable. Plain BCL.
    ///
    /// <para><b>Head crush.</b> The row of <see cref="HeadCrushKey"/> fixes its limb in code
    /// (<see cref="FixedLimb"/>): Off or Partial only, honoured only in Policy.v6 content, and
    /// left out of Policy.v5, so an older peer never reads it.</para>
    ///
    /// <para><b>Throw impact.</b> The row of <see cref="ThrowImpactKey"/> allows Full, Partial,
    /// both or Off only, honoured only in Policy.v8 content, and left out of Policy.v5 to
    /// Policy.v7, so an older peer degrades cleanly to 'Modded Creature Death Effect'.</para>
    ///
    /// <para>Layout (after the Policy.v4 fields): count byte (at most <see cref="MaxCount"/>) | per
    /// entry: source key (ushort byte count + 1-<see cref="BloodFXGibSourceTable.MaxKeyBytes"/>
    /// characters of A-Z a-z 0-9 . _ -) | kind mask byte | chance byte.</para>
    ///
    /// <para>Decoding is strict: a count past <see cref="MaxCount"/>, a key that is not valid, that
    /// the source table registers or retires (those keep their own rules) or that is listed twice
    /// (ignoring case), mask bits outside kinds 1..<see cref="BloodFXGibKinds.MaxKindValue"/>, a
    /// chance above 100 and truncation reject the allowances.</para>
    /// </summary>
    internal readonly struct BloodFXGibSourceAllowances
    {
        internal const int MaxCount = 8;

        /// <summary>The longest encoding: the count, then <see cref="MaxCount"/> entries with the longest key.</summary>
        internal const int MaxPayloadBytes = 1 + MaxCount * (2 + BloodFXGibSourceTable.MaxKeyBytes + 2);

        /// <summary>The Stranger's (Bundy's) chainsaw finisher in Y4NGZCompany (#1702).</summary>
        internal const string StrangerChainsawKey = "Bundy.Chainsaw";

        /// <summary>A creature's head-crush kill: Partial on the head, shown as a crush.</summary>
        internal const string HeadCrushKey = "Creature.HeadCrush";

        /// <summary>A creature's throw-into-surface impact kill: Full, Partial, both or Off.</summary>
        internal const string ThrowImpactKey = "Creature.ThrowImpact";

        /// <summary>'Variant': the kinds the finisher's variants ask for, Full, Partial and Split.</summary>
        internal const byte VariantKindMask =
            (1 << (int)BloodFXGibKind.Full) | (1 << (int)BloodFXGibKind.Partial) | (1 << (int)BloodFXGibKind.Split);

        /// <summary>'Crush': the head crush row's only kind, Partial.</summary>
        internal const byte HeadCrushKindMask = 1 << (int)BloodFXGibKind.Partial;

        /// <summary>'Both': the throw-impact row's kinds, Full and Partial.</summary>
        internal const byte ThrowImpactKindMask =
            (1 << (int)BloodFXGibKind.Full) | (1 << (int)BloodFXGibKind.Partial);

        private const byte DefinedKindMask = 0x3E; // bits 1..5

        /// <summary>
        /// What the settings used only when Gore Deaths is Custom allow at their defaults: the
        /// Stranger chainsaw at 'Variant', 100%, the head crush at 'Crush', 100%, and the throw
        /// impact at 'Both' (Full and Partial), 100%.
        /// </summary>
        internal static readonly BloodFXGibSourceAllowances Defaults = From(
            new BloodFXGibSourceAllowance(StrangerChainsawKey, VariantKindMask, BloodFXGibRules.MaxChance),
            new BloodFXGibSourceAllowance(HeadCrushKey, HeadCrushKindMask, BloodFXGibRules.MaxChance),
            new BloodFXGibSourceAllowance(ThrowImpactKey, ThrowImpactKindMask, BloodFXGibRules.MaxChance));

        // Null only in default(BloodFXGibSourceAllowances), which holds none; never handed out.
        private readonly BloodFXGibSourceAllowance[] _entries;

        // Adopts ownedEntries without a copy.
        private BloodFXGibSourceAllowances(BloodFXGibSourceAllowance[] ownedEntries)
        {
            _entries = ownedEntries;
        }

        /// <summary>How many sources have an allowance.</summary>
        internal int Count => _entries != null ? _entries.Length : 0;

        /// <summary>
        /// Allowances holding a copy of <paramref name="entries"/>, in that (wire) order. Throws for
        /// more than <see cref="MaxCount"/> entries or one <see cref="TryRead"/> would reject.
        /// </summary>
        internal static BloodFXGibSourceAllowances From(params BloodFXGibSourceAllowance[] entries)
        {
            if (entries == null || entries.Length > MaxCount)
                throw new ArgumentException($"Source allowances hold at most {MaxCount} entries.", nameof(entries));

            var owned = (BloodFXGibSourceAllowance[])entries.Clone();
            for (int i = 0; i < owned.Length; i++)
            {
                if (!IsValidEntry(owned, i))
                    throw new ArgumentException($"Source allowance {i} ('{owned[i].SourceKey}') is not valid.", nameof(entries));
            }

            return new BloodFXGibSourceAllowances(owned);
        }

        /// <summary>
        /// The limb a source's row fixes, in code rather than on the wire: the head for
        /// <see cref="HeadCrushKey"/> (ignoring case), whose Partial is shown as a crush; None for
        /// every other key. A key with a fixed limb never follows a legacy rule.
        /// </summary>
        internal static BloodFXGibLimbs FixedLimb(string sourceKey)
        {
            return string.Equals(sourceKey, HeadCrushKey, StringComparison.OrdinalIgnoreCase) ? BloodFXGibLimbs.Head : BloodFXGibLimbs.None;
        }

        /// <summary>True when <paramref name="sourceKey"/> names <see cref="ThrowImpactKey"/>, ignoring case.</summary>
        internal static bool IsThrowImpactKey(string sourceKey)
        {
            return string.Equals(sourceKey, ThrowImpactKey, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// These allowances with every fixed-limb row whose limb <paramref name="partialLimbs"/>
        /// lacks set Off: the host's 'Limbs That Can Come Off' without the head turns the head
        /// crush off rather than moving it to another limb.
        /// </summary>
        internal BloodFXGibSourceAllowances WithinLimbs(BloodFXGibLimbs partialLimbs)
        {
            BloodFXGibSourceAllowance[] owned = null;
            for (int i = 0; i < Count; i++)
            {
                BloodFXGibLimbs limb = FixedLimb(_entries[i].SourceKey);
                if (limb == BloodFXGibLimbs.None || (partialLimbs & limb) != 0)
                    continue;

                owned = owned ?? (BloodFXGibSourceAllowance[])_entries.Clone();
                owned[i] = new BloodFXGibSourceAllowance(_entries[i].SourceKey, 0, _entries[i].Chance);
            }

            return owned != null ? new BloodFXGibSourceAllowances(owned) : this;
        }

        /// <summary>The allowance whose key equals <paramref name="sourceKey"/>, ignoring case as source keys are matched.</summary>
        internal bool TryFind(string sourceKey, out BloodFXGibSourceAllowance allowance)
        {
            if (_entries != null && !string.IsNullOrEmpty(sourceKey))
            {
                for (int i = 0; i < _entries.Length; i++)
                {
                    if (string.Equals(_entries[i].SourceKey, sourceKey, StringComparison.OrdinalIgnoreCase))
                    {
                        allowance = _entries[i];
                        return true;
                    }
                }
            }

            allowance = default;
            return false;
        }

        /// <summary>The same entries in the same order: key (ordinal), kind mask and chance.</summary>
        internal bool SameContentAs(in BloodFXGibSourceAllowances other)
        {
            if (Count != other.Count)
                return false;

            for (int i = 0; i < Count; i++)
            {
                BloodFXGibSourceAllowance mine = _entries[i];
                BloodFXGibSourceAllowance theirs = other._entries[i];
                if (!string.Equals(mine.SourceKey, theirs.SourceKey, StringComparison.Ordinal)
                    || mine.KindMask != theirs.KindMask
                    || mine.Chance != theirs.Chance)
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>
        /// Appends the allowances to a payload already begun (no schema byte); none writes a count
        /// of 0. Without <paramref name="fixedLimbRows"/> (Policy.v5) every fixed-limb row is left
        /// out; without <paramref name="throwImpactRows"/> (Policy.v5 to Policy.v7) the
        /// <see cref="ThrowImpactKey"/> row is left out.
        /// </summary>
        internal void Write(BloodFXWireWriter writer, bool fixedLimbRows, bool throwImpactRows = false)
        {
            int count = 0;
            for (int i = 0; i < Count; i++)
            {
                if (IncludesRow(_entries[i].SourceKey, fixedLimbRows, throwImpactRows))
                    count++;
            }

            writer.WriteByte((byte)count);
            for (int i = 0; i < Count; i++)
            {
                if (!IncludesRow(_entries[i].SourceKey, fixedLimbRows, throwImpactRows))
                    continue;

                writer.WriteString(_entries[i].SourceKey, BloodFXGibSourceTable.MaxKeyBytes);
                writer.WriteByte(_entries[i].KindMask);
                writer.WriteByte(_entries[i].Chance);
            }
        }

        private static bool IncludesRow(string sourceKey, bool fixedLimbRows, bool throwImpactRows)
        {
            if (!fixedLimbRows && FixedLimb(sourceKey) != BloodFXGibLimbs.None)
                return false;
            if (!throwImpactRows && IsThrowImpactKey(sourceKey))
                return false;
            return true;
        }

        /// <summary>Reads allowances written by <see cref="Write"/>. False on truncation or any entry the layout rejects.</summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibSourceAllowances allowances)
        {
            allowances = default;
            if (!reader.TryReadByte(out byte count) || count > MaxCount)
                return false;

            var entries = new BloodFXGibSourceAllowance[count];
            for (int i = 0; i < entries.Length; i++)
            {
                if (!reader.TryReadString(BloodFXGibSourceTable.MaxKeyBytes, out string key)
                    || !reader.TryReadByte(out byte kindMask)
                    || !reader.TryReadByte(out byte chance))
                {
                    return false;
                }

                entries[i] = new BloodFXGibSourceAllowance(key, kindMask, chance);
                if (!IsValidEntry(entries, i))
                    return false;
            }

            allowances = new BloodFXGibSourceAllowances(entries);
            return true;
        }

        /// <summary>
        /// A key an allowance may name: a valid source key that the source table neither registers
        /// nor retires (those keep their own rules in the v3 source list).
        /// </summary>
        internal static bool IsAllowanceKey(string key)
        {
            return BloodFXGibSourceTable.IsValidKey(key)
                && !BloodFXGibSourceTable.TryFind(key, out _)
                && string.Equals(BloodFXGibSourceTable.Canonical(key), key, StringComparison.Ordinal);
        }

        /// <summary>"Bundy.Chainsaw Full/Partial/Split 100%", "Bundy.Chainsaw Off", or "none" for logs.</summary>
        internal string Describe()
        {
            if (Count == 0)
                return "none";

            var text = new StringBuilder(48 * Count);
            for (int i = 0; i < Count; i++)
            {
                if (i > 0)
                    text.Append(", ");

                BloodFXGibSourceAllowance entry = _entries[i];
                text.Append(entry.SourceKey).Append(' ');
                if (entry.KindMask == 0)
                {
                    text.Append(BloodFXGibKinds.ConfigName(BloodFXGibKind.None));
                    continue;
                }

                bool first = true;
                for (int kind = 1; kind <= BloodFXGibKinds.MaxKindValue; kind++)
                {
                    if (!entry.Allows((BloodFXGibKind)kind))
                        continue;

                    if (!first)
                        text.Append('/');
                    text.Append(BloodFXGibKinds.ConfigName((BloodFXGibKind)kind));
                    first = false;
                }

                text.Append(' ').Append(entry.Chance.ToString(CultureInfo.InvariantCulture)).Append('%');
            }

            return text.ToString();
        }

        // Entry `index` against the layout's rules and every entry before it.
        private static bool IsValidEntry(BloodFXGibSourceAllowance[] entries, int index)
        {
            BloodFXGibSourceAllowance entry = entries[index];
            if (!IsAllowanceKey(entry.SourceKey)
                || (entry.KindMask & ~DefinedKindMask) != 0
                || entry.Chance > BloodFXGibRules.MaxChance)
            {
                return false;
            }

            for (int i = 0; i < index; i++)
            {
                if (string.Equals(entries[i].SourceKey, entry.SourceKey, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }
    }
}
