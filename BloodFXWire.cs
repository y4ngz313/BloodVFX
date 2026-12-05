using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Which way a wire kind may travel. The receiver drops a message that arrives the other way.</summary>
    [Flags]
    internal enum BloodFXWireDirection : byte
    {
        /// <summary>Client (or the host itself, dispatched locally) to the host.</summary>
        ToServer = 1,

        /// <summary>Host to clients. The host never sends to itself.</summary>
        ToClients = 2,

        Both = ToServer | ToClients
    }

    /// <summary>
    /// One named-message kind: its wire name, the schema byte every payload starts with, the hard
    /// payload ceiling both sides enforce, and whether it travels fragmented.
    /// </summary>
    internal readonly struct BloodFXWireKind
    {
        /// <summary>Position in <see cref="BloodFXWire.All"/>; indexes per-kind handler tables.</summary>
        internal readonly int Index;

        /// <summary>
        /// Named-message ID on the wire. The version lives in the name: a shape change gets a new
        /// name so a peer on the old build never reads the new buffer.
        /// </summary>
        internal readonly string Name;

        /// <summary>First byte of every payload of this kind. A payload with another value is rejected.</summary>
        internal readonly byte Schema;

        /// <summary>
        /// Hard payload ceiling in bytes, schema byte included. The sender refuses a larger payload
        /// and the receiver drops one before reading it.
        /// </summary>
        internal readonly int MaxPayloadBytes;

        /// <summary>
        /// True for kinds that may exceed one packet (join snapshots). They are sent
        /// <c>ReliableFragmentedSequenced</c>; every other kind is sent <c>ReliableSequenced</c>.
        /// </summary>
        internal readonly bool Fragmented;

        internal readonly BloodFXWireDirection Direction;

        internal BloodFXWireKind(
            int index, string name, byte schema, int maxPayloadBytes, bool fragmented, BloodFXWireDirection direction)
        {
            Index = index;
            Name = name;
            Schema = schema;
            MaxPayloadBytes = maxPayloadBytes;
            Fragmented = fragmented;
            Direction = direction;
        }

        internal bool Allows(BloodFXWireDirection direction) => (Direction & direction) != 0;
    }

    /// <summary>
    /// Wire names and per-kind limits for every BloodFX named message (#1301). Plain BCL so the
    /// regression suite links it; the transport that uses it is <c>BloodFXNet</c>.
    ///
    /// <para>Payload framing for every kind: one schema byte, then little-endian primitives written
    /// by <see cref="BloodFXWireWriter"/> and read back by <see cref="BloodFXWireReader"/>. The gib
    /// and footprint payload layouts belong to the features that send them; this table only fixes
    /// their names, direction, schema byte and ceiling.</para>
    /// </summary>
    internal static class BloodFXWire
    {
        /// <summary>Schema byte of every payload (the version lives in the wire name, not here).</summary>
        internal const byte SchemaV1 = 1;

        /// <summary>
        /// Ceiling for kinds sent as one packet. NGO refuses a non-fragmented message past its
        /// packet budget (about 1300 bytes with its own headers), so stay well under it.
        /// </summary>
        internal const int UnfragmentedMaxPayloadBytes = 1024;

        /// <summary>
        /// Ceiling for join snapshots, which travel fragmented. UnityTransport refuses a message past
        /// its MaxPayloadSize (6144 bytes by default) even on the fragmented pipeline, so both
        /// snapshot kinds stay under it. The gib snapshot's largest payload
        /// (<c>BloodFXGibSnapshot.MaxPayloadBytes</c>) fits; the footprint writer keeps the newest
        /// prints that fit.
        /// </summary>
        internal const int SnapshotMaxPayloadBytes = 6000;

        internal const string HelloName = "Y4NGZ.BloodFX.Hello.v1";
        internal const string PolicyName = "Y4NGZ.BloodFX.Policy.v1";
        internal const string GibClaimName = "Y4NGZ.BloodFX.GibClaim.v2";
        internal const string GibOutcomeName = "Y4NGZ.BloodFX.GibOutcome.v2";
        internal const string GibSnapshotName = "Y4NGZ.BloodFX.GibSnapshot.v1";
        internal const string FootprintName = "Y4NGZ.BloodFX.Footprint.v1";
        internal const string FootprintSnapshotName = "Y4NGZ.BloodFX.FootprintSnapshot.v1";
        internal const string PolicyV2Name = "Y4NGZ.BloodFX.Policy.v2";
        internal const string GibPartialName = "Y4NGZ.BloodFX.GibPartial.v1";
        internal const string GibSpillName = "Y4NGZ.BloodFX.GibSpill.v1";
        internal const string PolicyV3Name = "Y4NGZ.BloodFX.Policy.v3";
        internal const string GibClaimV3Name = "Y4NGZ.BloodFX.GibClaim.v3";
        internal const string GibTearName = "Y4NGZ.BloodFX.GibTear.v1";
        internal const string PolicyV4Name = "Y4NGZ.BloodFX.Policy.v4";
        internal const string HelloFeaturesName = "Y4NGZ.BloodFX.HelloFeatures.v1";
        internal const string PolicyV5Name = "Y4NGZ.BloodFX.Policy.v5";
        internal const string PolicyV6Name = "Y4NGZ.BloodFX.Policy.v6";
        internal const string GibPartialV2Name = "Y4NGZ.BloodFX.GibPartial.v2";
        internal const string PolicyV7Name = "Y4NGZ.BloodFX.Policy.v7";
        internal const string PolicyV8Name = "Y4NGZ.BloodFX.Policy.v8";
        internal const string GibCorpseName = "Y4NGZ.BloodFX.GibCorpse.v1";

        /// <summary>Client to host: protocol, capability bits, plugin version.</summary>
        internal static readonly BloodFXWireKind Hello =
            new BloodFXWireKind(0, HelloName, SchemaV1, 64, false, BloodFXWireDirection.ToServer);

        /// <summary>
        /// Host to clients that did not announce <see cref="BloodFXCapabilities.GibRules"/>: the
        /// feature policy without gib rules, so an older peer keeps its footprint relay.
        /// </summary>
        internal static readonly BloodFXWireKind Policy =
            new BloodFXWireKind(1, PolicyName, SchemaV1, 32, false, BloodFXWireDirection.ToClients);

        /// <summary>Dying owner to host (#1414 v2: kind, death counter, source key): claims a gib outcome for its own death.</summary>
        internal static readonly BloodFXWireKind GibClaim =
            new BloodFXWireKind(2, GibClaimName, SchemaV1, 256, false, BloodFXWireDirection.ToServer);

        /// <summary>Host to capable clients (#1414 v2: kind, source key): one validated gib outcome.</summary>
        internal static readonly BloodFXWireKind GibOutcome =
            new BloodFXWireKind(3, GibOutcomeName, SchemaV1, UnfragmentedMaxPayloadBytes, false, BloodFXWireDirection.ToClients);

        /// <summary>Host to one joiner: the live gib pieces.</summary>
        internal static readonly BloodFXWireKind GibSnapshot =
            new BloodFXWireKind(4, GibSnapshotName, SchemaV1, SnapshotMaxPayloadBytes, true, BloodFXWireDirection.ToClients);

        /// <summary>Owner to host, and host relay to capable clients: one print contact.</summary>
        internal static readonly BloodFXWireKind Footprint =
            new BloodFXWireKind(5, FootprintName, SchemaV1, 256, false, BloodFXWireDirection.Both);

        /// <summary>Host to one joiner: pools and recent prints.</summary>
        internal static readonly BloodFXWireKind FootprintSnapshot =
            new BloodFXWireKind(6, FootprintSnapshotName, SchemaV1, SnapshotMaxPayloadBytes, true, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced <see cref="BloodFXCapabilities.GibRules"/> (#1414): the
        /// Policy.v1 fields plus the host's gib rules.
        /// </summary>
        internal static readonly BloodFXWireKind PolicyV2 =
            new BloodFXWireKind(7, PolicyV2Name, SchemaV1, 64, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced the gib kit, the v2 gib messages and the death's kind
        /// (#1414 S2): one Partial, Split or Tear death, and the late-join replay of one.
        /// </summary>
        internal static readonly BloodFXWireKind GibPartial =
            new BloodFXWireKind(8, GibPartialName, SchemaV1, 64, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced the gib kit, the v2 gib messages and Spill (#1414 S3): one
        /// certified Spill death. The ceiling is a literal so this table does not depend on the codec
        /// (the fixed payload, <c>BloodFXGibSpill.PayloadBytes</c>, fits it).
        /// </summary>
        internal static readonly BloodFXWireKind GibSpill =
            new BloodFXWireKind(9, GibSpillName, SchemaV1, 96, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced <see cref="BloodFXCapabilities.GibRules"/> (#1571), sent
        /// before the same epoch's Policy.v2: the Policy.v1 fields plus the gib rules with the
        /// velocity rules. A BloodVFX 1.1.0 peer has no handler for it and keeps the Policy.v2.
        /// </summary>
        internal static readonly BloodFXWireKind PolicyV3 =
            new BloodFXWireKind(10, PolicyV3Name, SchemaV1, 64, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Dying owner to host (#1571): a GibClaim.v2 plus the death facts the velocity rules read,
        /// sent by an owner that decided under Policy.v3 rules.
        /// </summary>
        internal static readonly BloodFXWireKind GibClaimV3 =
            new BloodFXWireKind(11, GibClaimV3Name, SchemaV1, 256, false, BloodFXWireDirection.ToServer);

        /// <summary>
        /// Host to clients that announced the gib kit, the v2 gib messages and
        /// <see cref="BloodFXFeatures.GibImpactTear"/> (#1571 Track B): one limb an impact tore off
        /// a ragdoll. The ceiling is a literal so this table does not depend on the codec (the
        /// fixed payload, <c>BloodFXGibTear.PayloadBytes</c>, fits it).
        /// </summary>
        internal static readonly BloodFXWireKind GibTear =
            new BloodFXWireKind(12, GibTearName, SchemaV1, 64, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced <see cref="BloodFXCapabilities.GibRules"/> (#1571 Track B),
        /// sent before the same epoch's Policy.v3 and Policy.v2: the Policy.v3 content plus the
        /// impact tear rules. A peer without a handler for it keeps the Policy.v3 or Policy.v2.
        /// </summary>
        internal static readonly BloodFXWireKind PolicyV4 =
            new BloodFXWireKind(13, PolicyV4Name, SchemaV1, 64, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Client to host (#1571 Track B): the feature bits the Hello's full capability byte has no
        /// room for, sent right before every Hello.
        /// </summary>
        internal static readonly BloodFXWireKind HelloFeatures =
            new BloodFXWireKind(14, HelloFeaturesName, SchemaV1, 16, false, BloodFXWireDirection.ToServer);

        /// <summary>
        /// Host to clients that announced <see cref="BloodFXCapabilities.GibRules"/> (#1702), sent
        /// before the same epoch's Policy.v4, Policy.v3 and Policy.v2: the Policy.v4 content plus
        /// the source allowances. A peer without a handler for it keeps the older copies. The
        /// ceiling is a literal so this table does not depend on the codec (the longest payload,
        /// <c>BloodFXPolicy.MaxPayloadBytesV5</c>, fits it).
        /// </summary>
        internal static readonly BloodFXWireKind PolicyV5 =
            new BloodFXWireKind(15, PolicyV5Name, SchemaV1, 384, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced <see cref="BloodFXCapabilities.GibRules"/>, sent before
        /// the same epoch's Policy.v5, Policy.v4, Policy.v3 and Policy.v2: the Policy.v5 content
        /// plus the head crush row. A peer without a handler for it keeps the older copies, in
        /// which the head crush is Off. The ceiling is the Policy.v5 one, as the layout is too.
        /// </summary>
        internal static readonly BloodFXWireKind PolicyV6 =
            new BloodFXWireKind(16, PolicyV6Name, SchemaV1, 384, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced the gib kit, the v2 gib messages, Partial and
        /// <see cref="BloodFXFeatures.GibHeadCrush"/>: one live head crush, the GibPartial.v1
        /// layout with the crush flag. Every other GibPartial message, the join replay of a crush
        /// included, stays on GibPartial.v1.
        /// </summary>
        internal static readonly BloodFXWireKind GibPartialV2 =
            new BloodFXWireKind(17, GibPartialV2Name, SchemaV1, 64, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced <see cref="BloodFXCapabilities.GibRules"/>, sent before
        /// the same epoch's Policy.v6, Policy.v5, Policy.v4, Policy.v3 and Policy.v2 (after
        /// Policy.v8): the Policy.v6 content plus the Earth Leviathan row. A peer without a handler
        /// for it keeps the older copies, in which that rule is Off. The ceiling is the Policy.v6
        /// one (the longest payload, <c>BloodFXPolicy.MaxPayloadBytesV7</c>, fits it).
        /// </summary>
        internal static readonly BloodFXWireKind PolicyV7 =
            new BloodFXWireKind(18, PolicyV7Name, SchemaV1, 384, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced <see cref="BloodFXCapabilities.GibRules"/>, sent before
        /// the same epoch's Policy.v7..Policy.v2: the Policy.v7 layout honouring the generic
        /// <c>Creature.ThrowImpact</c> source allowance row. A peer without a handler for it keeps
        /// the older copies, in which that row is omitted so it degrades to 'Modded Creature Death
        /// Effect'. The ceiling is the Policy.v7 one, as the layout is too.
        /// </summary>
        internal static readonly BloodFXWireKind PolicyV8 =
            new BloodFXWireKind(19, PolicyV8Name, SchemaV1, 384, false, BloodFXWireDirection.ToClients);

        /// <summary>
        /// Host to clients that announced the gib kit, the v2 gib messages and
        /// <see cref="BloodFXFeatures.GibCorpseDetonate"/>: one post-death Full corpse detonation on
        /// a hard surface impact (and its late-join hide replay). The ceiling is a literal so this
        /// table does not depend on the codec (<c>BloodFXGibCorpseDetonation.PayloadBytes</c> fits).
        /// </summary>
        internal static readonly BloodFXWireKind GibCorpse =
            new BloodFXWireKind(20, GibCorpseName, SchemaV1, 96, false, BloodFXWireDirection.ToClients);

        /// <summary>Every kind, in <see cref="BloodFXWireKind.Index"/> order.</summary>
        internal static readonly BloodFXWireKind[] All =
        {
            Hello,
            Policy,
            GibClaim,
            GibOutcome,
            GibSnapshot,
            Footprint,
            FootprintSnapshot,
            PolicyV2,
            GibPartial,
            GibSpill,
            PolicyV3,
            GibClaimV3,
            GibTear,
            PolicyV4,
            HelloFeatures,
            PolicyV5,
            PolicyV6,
            GibPartialV2,
            PolicyV7,
            PolicyV8,
            GibCorpse
        };

        /// <summary>Largest ceiling of any kind; sizes the shared receive buffer.</summary>
        internal static int LargestMaxPayloadBytes
        {
            get
            {
                int largest = 0;
                for (int i = 0; i < All.Length; i++)
                    largest = Math.Max(largest, All[i].MaxPayloadBytes);
                return largest;
            }
        }

        /// <summary>Finds a kind by its exact (ordinal) wire name.</summary>
        internal static bool TryGetKind(string name, out BloodFXWireKind kind)
        {
            for (int i = 0; i < All.Length; i++)
            {
                if (string.Equals(All[i].Name, name, StringComparison.Ordinal))
                {
                    kind = All[i];
                    return true;
                }
            }

            kind = default;
            return false;
        }

        /// <summary>
        /// True for the control kinds the transport answers itself (Hello, HelloFeatures and every
        /// Policy version). Features cannot register handlers for them or send them.
        /// </summary>
        internal static bool IsControl(in BloodFXWireKind kind)
        {
            return kind.Index == Hello.Index || kind.Index == HelloFeatures.Index
                || kind.Index == Policy.Index || kind.Index == PolicyV2.Index || kind.Index == PolicyV3.Index || kind.Index == PolicyV4.Index
                || kind.Index == PolicyV5.Index || kind.Index == PolicyV6.Index || kind.Index == PolicyV7.Index || kind.Index == PolicyV8.Index;
        }

        /// <summary>
        /// The outgoing-payload rule the receiver applies too: at least the schema byte, within the
        /// buffer, within the kind's ceiling, and starting with the kind's schema byte.
        /// </summary>
        internal static bool IsSendable(in BloodFXWireKind kind, byte[] payload, int length)
        {
            return payload != null
                && length >= 1
                && length <= payload.Length
                && length <= kind.MaxPayloadBytes
                && payload[0] == kind.Schema;
        }
    }
}
