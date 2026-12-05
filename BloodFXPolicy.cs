using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The host-authoritative feature policy, wire kinds <c>Y4NGZ.BloodFX.Policy.v1</c> (#1301),
    /// <c>Y4NGZ.BloodFX.Policy.v2</c> (#1414), <c>Y4NGZ.BloodFX.Policy.v3</c> (#1571),
    /// <c>Y4NGZ.BloodFX.Policy.v4</c> (#1571 Track B), <c>Y4NGZ.BloodFX.Policy.v5</c> (#1702),
    /// <c>Y4NGZ.BloodFX.Policy.v6</c>, <c>Y4NGZ.BloodFX.Policy.v7</c> and
    /// <c>Y4NGZ.BloodFX.Policy.v8</c>. Plain BCL.
    ///
    /// <para>v1 layout: schema byte (1) | epoch uint | flags byte (bit 0 gibAllowed, bit 1
    /// hostRelaysFootprints) | cause mask uint (bit n = CauseOfDeath value n) | gib piece lifetime
    /// float seconds. 14 bytes; nothing may follow. v2 layout: the v1 fields, then the v2 gib rules
    /// (<see cref="BloodFXGibRules"/>, 29 bytes, no velocity rules), <see cref="PayloadBytesV2"/>
    /// bytes. v3 layout: the v1 fields, then the v3 gib rules (33 bytes, with the velocity rules),
    /// <see cref="PayloadBytesV3"/> bytes. v4 layout: the v3 fields, then the impact tear rules
    /// (<see cref="BloodFXGibImpactRules"/>, 9 bytes), <see cref="PayloadBytesV4"/> bytes. v5
    /// layout: the v4 fields, then the source allowances (<see cref="BloodFXGibSourceAllowances"/>:
    /// count byte, then per entry source key, kind mask byte, chance byte),
    /// <see cref="PayloadBytesV4"/> + 1 to <see cref="MaxPayloadBytesV5"/> bytes, without the head
    /// crush or throw impact rows. v6 layout: the v5 layout with the head crush row, whose kind
    /// mask must be Off or Partial. v7 layout: the v6 layout with the v7 gib rules (35 bytes,
    /// every source row, the Earth Leviathan's included) in place of the v3 ones,
    /// <see cref="PayloadBytesV7"/> + 1 to <see cref="MaxPayloadBytesV7"/> bytes. v8 layout: the
    /// v7 layout honouring the <c>Creature.ThrowImpact</c> row, whose kind mask must be Off, Full,
    /// Partial or Full | Partial. Nothing may follow any of them. A policy read from v1 has no
    /// rules, and no gib is ever decided without rules.</para>
    ///
    /// <para>Decoding is strict: unknown flag bits, a non-finite or negative lifetime, malformed
    /// rules, truncation and trailing bytes all reject the message, so a client that cannot fully
    /// read a policy stays on the last one it understood (by default: nothing allowed).</para>
    /// </summary>
    internal readonly struct BloodFXPolicy
    {
        internal const int PayloadBytes = 14;
        internal const int PayloadBytesV2 = PayloadBytes + BloodFXGibRules.PayloadBytesV2;
        internal const int PayloadBytesV3 = PayloadBytes + BloodFXGibRules.PayloadBytesV3;
        internal const int PayloadBytesV4 = PayloadBytesV3 + BloodFXGibImpactRules.PayloadBytes;
        internal const int MaxPayloadBytesV5 = PayloadBytesV4 + BloodFXGibSourceAllowances.MaxPayloadBytes;

        /// <summary>The Policy.v7 fields before the source allowances: the v1 fields, the v7 gib rules and the impact tear rules.</summary>
        internal const int PayloadBytesV7 = PayloadBytes + BloodFXGibRules.PayloadBytesV7 + BloodFXGibImpactRules.PayloadBytes;
        internal const int MaxPayloadBytesV7 = PayloadBytesV7 + BloodFXGibSourceAllowances.MaxPayloadBytes;

        private const byte FlagGibAllowed = 1;
        private const byte FlagHostRelaysFootprints = 2;
        private const byte KnownFlags = FlagGibAllowed | FlagHostRelaysFootprints;

        /// <summary>
        /// Host-issued, increases with every policy change in one host session. 0 means no policy
        /// was ever issued (the default). Features stamp it on decisions taken under a grant.
        /// </summary>
        internal readonly uint Epoch;

        /// <summary>
        /// Gib deaths may remove the body: host config on, host has the gib kit, and every
        /// connected non-host client announced protocol 1 with the Gib and GibRules capabilities.
        /// </summary>
        internal readonly bool GibAllowed;

        /// <summary>The host relays footprint contacts (host config "Bloody Footprints Enabled").</summary>
        internal readonly bool HostRelaysFootprints;

        /// <summary>Selected and supported causes, one bit per CauseOfDeath value.</summary>
        internal readonly uint CauseMask;

        /// <summary>Host's "Body Piece Lifetime".</summary>
        internal readonly float GibPieceLifetimeSeconds;

        /// <summary>True when the policy carries the host's gib rules (Policy.v2 or newer, or issued by this host).</summary>
        internal readonly bool HasRules;

        /// <summary>The host's gib rules; meaningful only when <see cref="HasRules"/>.</summary>
        internal readonly BloodFXGibRules Rules;

        /// <summary>True when the policy carries the impact tear rules (Policy.v4, or issued by this host).</summary>
        internal readonly bool HasImpactRules;

        /// <summary>
        /// The host's impact tear rules (#1571 Track B); <see cref="BloodFXGibImpactRules.Off"/>
        /// unless <see cref="HasImpactRules"/>, and also whenever the lobby cannot show the tears.
        /// </summary>
        internal readonly BloodFXGibImpactRules Impact;

        /// <summary>True when the policy carries the source allowances (Policy.v5, or issued by this host with any).</summary>
        internal readonly bool HasAllowances;

        /// <summary>The host's source allowances (#1702); none unless <see cref="HasAllowances"/>.</summary>
        internal readonly BloodFXGibSourceAllowances Allowances;

        /// <summary>
        /// True when the head crush row is honoured: Policy.v6, or issued by this host with that row.
        /// Without it the head crush reads Off (<see cref="TryGetAllowance"/>).
        /// </summary>
        internal readonly bool HasHeadCrush;

        /// <summary>
        /// True when the <c>Creature.ThrowImpact</c> row is honoured: Policy.v8, or issued by this
        /// host with that row. Without it the key has no allowance (<see cref="TryGetAllowance"/>)
        /// and degrades to 'Modded Creature Death Effect'.
        /// </summary>
        internal readonly bool HasThrowImpact;

        /// <summary>A policy without gib rules (Policy.v1 content).</summary>
        internal BloodFXPolicy(
            uint epoch, bool gibAllowed, bool hostRelaysFootprints, uint causeMask, float gibPieceLifetimeSeconds)
            : this(epoch, gibAllowed, hostRelaysFootprints, causeMask, gibPieceLifetimeSeconds, false, default, false, default, false, default, false, false)
        {
        }

        /// <summary>A policy carrying <paramref name="rules"/>, without impact tear rules.</summary>
        internal BloodFXPolicy(
            uint epoch,
            bool gibAllowed,
            bool hostRelaysFootprints,
            uint causeMask,
            float gibPieceLifetimeSeconds,
            in BloodFXGibRules rules)
            : this(epoch, gibAllowed, hostRelaysFootprints, causeMask, gibPieceLifetimeSeconds, true, rules, false, default, false, default, false, false)
        {
        }

        private BloodFXPolicy(
            uint epoch,
            bool gibAllowed,
            bool hostRelaysFootprints,
            uint causeMask,
            float gibPieceLifetimeSeconds,
            bool hasRules,
            in BloodFXGibRules rules,
            bool hasImpactRules,
            in BloodFXGibImpactRules impact,
            bool hasAllowances,
            in BloodFXGibSourceAllowances allowances,
            bool hasHeadCrush,
            bool hasThrowImpact)
        {
            Epoch = epoch;
            GibAllowed = gibAllowed;
            HostRelaysFootprints = hostRelaysFootprints;
            CauseMask = causeMask;
            GibPieceLifetimeSeconds = gibPieceLifetimeSeconds;
            HasRules = hasRules;
            Rules = rules;
            HasImpactRules = hasImpactRules;
            Impact = impact;
            HasAllowances = hasAllowances;
            Allowances = allowances;
            HasHeadCrush = hasHeadCrush;
            HasThrowImpact = hasThrowImpact;
        }

        /// <summary>The policy before any host answered and after a disconnect: nothing allowed.</summary>
        internal static BloodFXPolicy NotAllowed => default;

        /// <summary>True when a gib is allowed now and <paramref name="causeOfDeath"/> is selected.</summary>
        internal bool AllowsGibFor(int causeOfDeath)
        {
            return GibAllowed && BloodFXCauseMask.Contains(CauseMask, causeOfDeath);
        }

        /// <summary>True when gibs are allowed and the impact tear rules are on (#1571 Track B).</summary>
        internal bool AllowsImpactTears => GibAllowed && HasImpactRules && Impact.IsOn;

        /// <summary>
        /// The newest Policy wire version whose content this policy holds: 1 without rules, 2 with
        /// rules but no velocity rules, 3 with the velocity rules, 4 with the impact tear rules too,
        /// 5 with the source allowances too, 6 with the head crush row too, 7 with the Earth
        /// Leviathan rule too, 8 with the throw-impact row too. A client never lets a lower version
        /// replace a higher one under the same epoch (<see cref="BloodFXClientPolicy"/>).
        /// </summary>
        internal int Version =>
            !HasRules ? 1
            : !Rules.HasVelocityRules ? 2
            : !HasImpactRules ? 3
            : !HasAllowances ? 4
            : !HasHeadCrush ? 5
            : !Rules.HasEarthLeviathanRule ? 6
            : !HasThrowImpact ? 7
            : 8;

        /// <summary>
        /// The allowance for <paramref name="sourceKey"/> (#1702), matched ignoring case; false
        /// when the policy carries no allowances or none for that key. A key with a fixed limb
        /// (<see cref="BloodFXGibSourceAllowances.FixedLimb"/>) always has one: its row when
        /// <see cref="HasHeadCrush"/>, otherwise Off, so it never follows a legacy rule.
        /// <see cref="BloodFXGibSourceAllowances.ThrowImpactKey"/> is honoured only when
        /// <see cref="HasThrowImpact"/>; without it this returns false so an older host's policy
        /// degrades symmetrically to 'Modded Creature Death Effect'.
        /// </summary>
        internal bool TryGetAllowance(string sourceKey, out BloodFXGibSourceAllowance allowance)
        {
            if (BloodFXGibSourceAllowances.FixedLimb(sourceKey) != BloodFXGibLimbs.None)
            {
                if (!HasHeadCrush || !Allowances.TryFind(sourceKey, out allowance))
                    allowance = new BloodFXGibSourceAllowance(BloodFXGibSourceAllowances.HeadCrushKey, 0, 0);
                return true;
            }

            if (BloodFXGibSourceAllowances.IsThrowImpactKey(sourceKey) && !HasThrowImpact)
            {
                allowance = default;
                return false;
            }

            if (HasAllowances)
                return Allowances.TryFind(sourceKey, out allowance);

            allowance = default;
            return false;
        }

        internal BloodFXPolicy WithEpoch(uint epoch)
        {
            return new BloodFXPolicy(
                epoch, GibAllowed, HostRelaysFootprints, CauseMask, GibPieceLifetimeSeconds, HasRules, Rules, HasImpactRules, Impact,
                HasAllowances, Allowances, HasHeadCrush, HasThrowImpact);
        }

        /// <summary>The same policy carrying <paramref name="impact"/> as its impact tear rules.</summary>
        internal BloodFXPolicy WithImpact(in BloodFXGibImpactRules impact)
        {
            return new BloodFXPolicy(
                Epoch, GibAllowed, HostRelaysFootprints, CauseMask, GibPieceLifetimeSeconds, HasRules, Rules, true, impact,
                HasAllowances, Allowances, HasHeadCrush, HasThrowImpact);
        }

        /// <summary>
        /// The same policy carrying <paramref name="allowances"/> as its source allowances (#1702),
        /// honouring the head crush and throw-impact rows when they hold them.
        /// </summary>
        internal BloodFXPolicy WithAllowances(in BloodFXGibSourceAllowances allowances)
        {
            return new BloodFXPolicy(
                Epoch, GibAllowed, HostRelaysFootprints, CauseMask, GibPieceLifetimeSeconds, HasRules, Rules, HasImpactRules, Impact,
                true, allowances,
                allowances.TryFind(BloodFXGibSourceAllowances.HeadCrushKey, out _),
                allowances.TryFind(BloodFXGibSourceAllowances.ThrowImpactKey, out _));
        }

        /// <summary>Every field but the epoch is equal: the rules (round salt included), the impact tear rules and the source allowances too.</summary>
        internal bool SameContentAs(in BloodFXPolicy other)
        {
            return GibAllowed == other.GibAllowed
                && HostRelaysFootprints == other.HostRelaysFootprints
                && CauseMask == other.CauseMask
                && GibPieceLifetimeSeconds.Equals(other.GibPieceLifetimeSeconds)
                && HasRules == other.HasRules
                && (!HasRules || Rules.SameContentAs(other.Rules))
                && HasImpactRules == other.HasImpactRules
                && (!HasImpactRules || Impact.SameContentAs(other.Impact))
                && HasAllowances == other.HasAllowances
                && (!HasAllowances || Allowances.SameContentAs(other.Allowances))
                && HasHeadCrush == other.HasHeadCrush
                && HasThrowImpact == other.HasThrowImpact;
        }

        /// <summary>Writes the Policy.v1 payload (no rules).</summary>
        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.Policy.Schema);
            WriteV1Fields(writer);
        }

        /// <summary>Writes the Policy.v2 payload: the v1 fields and the v2 rules (default rules when it has none).</summary>
        internal void WriteV2(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.PolicyV2.Schema);
            WriteV1Fields(writer);
            Rules.WriteV2(writer);
        }

        /// <summary>Writes the Policy.v3 payload: the v1 fields and the v3 rules (default rules when it has none).</summary>
        internal void WriteV3(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.PolicyV3.Schema);
            WriteV1Fields(writer);
            Rules.WriteV3(writer);
        }

        /// <summary>
        /// Writes the Policy.v4 payload: the v1 fields, the v3 rules (default rules when it has
        /// none) and the impact tear rules (off when it has none).
        /// </summary>
        internal void WriteV4(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.PolicyV4.Schema);
            WriteV1Fields(writer);
            Rules.WriteV3(writer);
            (HasImpactRules ? Impact : BloodFXGibImpactRules.Off).Write(writer);
        }

        /// <summary>
        /// Writes the Policy.v5 payload (#1702): the Policy.v4 payload as <see cref="WriteV4"/> lays
        /// it out, then the source allowances without the head crush or throw-impact rows (a count
        /// of 0 when it has none).
        /// </summary>
        internal void WriteV5(BloodFXWireWriter writer)
        {
            WriteAllowancePayload(writer, BloodFXWire.PolicyV5.Schema, false, false, false);
        }

        /// <summary>Writes the Policy.v6 payload: the Policy.v5 layout with the head crush row (no throw-impact row).</summary>
        internal void WriteV6(BloodFXWireWriter writer)
        {
            WriteAllowancePayload(writer, BloodFXWire.PolicyV6.Schema, true, false, false);
        }

        /// <summary>Writes the Policy.v7 payload: the Policy.v6 layout with the v7 gib rules (every source row, no throw-impact row).</summary>
        internal void WriteV7(BloodFXWireWriter writer)
        {
            WriteAllowancePayload(writer, BloodFXWire.PolicyV7.Schema, true, true, false);
        }

        /// <summary>Writes the Policy.v8 payload: the Policy.v7 layout with the <c>Creature.ThrowImpact</c> row.</summary>
        internal void WriteV8(BloodFXWireWriter writer)
        {
            WriteAllowancePayload(writer, BloodFXWire.PolicyV8.Schema, true, true, true);
        }

        /// <summary>Decodes a reader opened on a Policy.v1 payload; the policy has no rules. False on any malformed field.</summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            policy = default;
            if (!TryReadV1Fields(ref reader, out uint epoch, out byte flags, out uint causeMask, out float lifetime)
                || !reader.IsAtEnd)
            {
                return false;
            }

            policy = new BloodFXPolicy(
                epoch,
                (flags & FlagGibAllowed) != 0,
                (flags & FlagHostRelaysFootprints) != 0,
                causeMask,
                lifetime);
            return true;
        }

        /// <summary>Decodes a reader opened on a Policy.v2 payload; the policy has rules without velocity rules. False on any malformed field.</summary>
        internal static bool TryReadV2(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            policy = default;
            if (!TryReadV1Fields(ref reader, out uint epoch, out byte flags, out uint causeMask, out float lifetime)
                || !BloodFXGibRules.TryReadV2(ref reader, out BloodFXGibRules rules)
                || !reader.IsAtEnd)
            {
                return false;
            }

            policy = new BloodFXPolicy(
                epoch,
                (flags & FlagGibAllowed) != 0,
                (flags & FlagHostRelaysFootprints) != 0,
                causeMask,
                lifetime,
                rules);
            return true;
        }

        /// <summary>Decodes a reader opened on a Policy.v3 payload; the policy has rules and velocity rules. False on any malformed field.</summary>
        internal static bool TryReadV3(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            policy = default;
            if (!TryReadV1Fields(ref reader, out uint epoch, out byte flags, out uint causeMask, out float lifetime)
                || !BloodFXGibRules.TryReadV3(ref reader, out BloodFXGibRules rules)
                || !reader.IsAtEnd)
            {
                return false;
            }

            policy = new BloodFXPolicy(
                epoch,
                (flags & FlagGibAllowed) != 0,
                (flags & FlagHostRelaysFootprints) != 0,
                causeMask,
                lifetime,
                rules);
            return true;
        }

        /// <summary>
        /// Decodes a reader opened on a Policy.v4 payload; the policy has rules, velocity rules and
        /// impact tear rules. False on any malformed field.
        /// </summary>
        internal static bool TryReadV4(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            policy = default;
            if (!TryReadV1Fields(ref reader, out uint epoch, out byte flags, out uint causeMask, out float lifetime)
                || !BloodFXGibRules.TryReadV3(ref reader, out BloodFXGibRules rules)
                || !BloodFXGibImpactRules.TryRead(ref reader, out BloodFXGibImpactRules impact)
                || !reader.IsAtEnd)
            {
                return false;
            }

            policy = new BloodFXPolicy(
                epoch,
                (flags & FlagGibAllowed) != 0,
                (flags & FlagHostRelaysFootprints) != 0,
                causeMask,
                lifetime,
                true,
                rules,
                true,
                impact,
                false,
                default,
                false,
                false);
            return true;
        }

        /// <summary>
        /// Decodes a reader opened on a Policy.v5 payload (#1702); the policy has rules, velocity
        /// rules, impact tear rules and source allowances. False on any malformed field.
        /// </summary>
        internal static bool TryReadV5(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            return TryReadAllowancePayload(ref reader, false, false, false, out policy);
        }

        /// <summary>
        /// Decodes a reader opened on a Policy.v6 payload; the policy is a Policy.v5 policy that
        /// honours the head crush row. False on any malformed field, or a head crush row whose
        /// kind mask is neither Off nor Partial.
        /// </summary>
        internal static bool TryReadV6(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            return TryReadAllowancePayload(ref reader, true, false, false, out policy);
        }

        /// <summary>
        /// Decodes a reader opened on a Policy.v7 payload; the policy is a Policy.v6 policy whose
        /// rules carry every source row, the Earth Leviathan's included. False on any malformed
        /// field, or a head crush row whose kind mask is neither Off nor Partial.
        /// </summary>
        internal static bool TryReadV7(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            return TryReadAllowancePayload(ref reader, true, true, false, out policy);
        }

        /// <summary>
        /// Decodes a reader opened on a Policy.v8 payload; the policy is a Policy.v7 policy that
        /// honours the <c>Creature.ThrowImpact</c> row. False on any malformed field, a head crush
        /// row whose kind mask is neither Off nor Partial, or a throw-impact row whose kind mask
        /// carries any kind outside Full and Partial.
        /// </summary>
        internal static bool TryReadV8(ref BloodFXWireReader reader, out BloodFXPolicy policy)
        {
            return TryReadAllowancePayload(ref reader, true, true, true, out policy);
        }

        public override string ToString()
        {
            return FormattableString.Invariant(
                $"epoch={Epoch}, gibAllowed={GibAllowed}, hostRelaysFootprints={HostRelaysFootprints}, causeMask=0x{CauseMask:X}, gibPieceLifetime={GibPieceLifetimeSeconds}s, hasRules={HasRules}, impact={(HasImpactRules ? Impact.Describe() : "none")}, allowances={(HasAllowances ? Allowances.Describe() : "none")}, headCrush={HasHeadCrush}, throwImpact={HasThrowImpact}");
        }

        // rulesV7: the v7 gib rules (every source row) in place of the v3 ones.
        private void WriteAllowancePayload(BloodFXWireWriter writer, byte schema, bool headCrush, bool rulesV7, bool throwImpact)
        {
            writer.Begin(schema);
            WriteV1Fields(writer);
            if (rulesV7)
                Rules.WriteV7(writer);
            else
                Rules.WriteV3(writer);
            (HasImpactRules ? Impact : BloodFXGibImpactRules.Off).Write(writer);
            Allowances.Write(writer, headCrush, throwImpact);
        }

        private static bool TryReadAllowancePayload(
            ref BloodFXWireReader reader, bool headCrush, bool rulesV7, bool throwImpact, out BloodFXPolicy policy)
        {
            policy = default;
            BloodFXGibRules rules;
            if (!TryReadV1Fields(ref reader, out uint epoch, out byte flags, out uint causeMask, out float lifetime)
                || !(rulesV7 ? BloodFXGibRules.TryReadV7(ref reader, out rules) : BloodFXGibRules.TryReadV3(ref reader, out rules))
                || !BloodFXGibImpactRules.TryRead(ref reader, out BloodFXGibImpactRules impact)
                || !BloodFXGibSourceAllowances.TryRead(ref reader, out BloodFXGibSourceAllowances allowances)
                || !reader.IsAtEnd
                || (headCrush
                    && allowances.TryFind(BloodFXGibSourceAllowances.HeadCrushKey, out BloodFXGibSourceAllowance crush)
                    && (crush.KindMask & ~BloodFXGibSourceAllowances.HeadCrushKindMask) != 0)
                || (throwImpact
                    && allowances.TryFind(BloodFXGibSourceAllowances.ThrowImpactKey, out BloodFXGibSourceAllowance impactRow)
                    && (impactRow.KindMask & ~BloodFXGibSourceAllowances.ThrowImpactKindMask) != 0))
            {
                return false;
            }

            policy = new BloodFXPolicy(
                epoch,
                (flags & FlagGibAllowed) != 0,
                (flags & FlagHostRelaysFootprints) != 0,
                causeMask,
                lifetime,
                true,
                rules,
                true,
                impact,
                true,
                allowances,
                headCrush,
                throwImpact);
            return true;
        }

        private void WriteV1Fields(BloodFXWireWriter writer)
        {
            byte flags = 0;
            if (GibAllowed)
                flags |= FlagGibAllowed;
            if (HostRelaysFootprints)
                flags |= FlagHostRelaysFootprints;

            writer.WriteUInt32(Epoch);
            writer.WriteByte(flags);
            writer.WriteUInt32(CauseMask);
            writer.WriteSingle(GibPieceLifetimeSeconds);
        }

        private static bool TryReadV1Fields(
            ref BloodFXWireReader reader, out uint epoch, out byte flags, out uint causeMask, out float lifetime)
        {
            epoch = 0u;
            flags = 0;
            causeMask = 0u;
            lifetime = 0f;
            if (!reader.TryReadUInt32(out epoch)
                || !reader.TryReadByte(out flags)
                || !reader.TryReadUInt32(out causeMask)
                || !reader.TryReadSingle(out lifetime))
            {
                return false;
            }

            return (flags & ~KnownFlags) == 0 && !float.IsNaN(lifetime) && !float.IsInfinity(lifetime) && lifetime >= 0f;
        }
    }
}
