namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What a peer can render, announced in its <see cref="BloodFXHello"/>.</summary>
    [System.Flags]
    internal enum BloodFXCapabilities : byte
    {
        None = 0,

        /// <summary>The peer loaded a complete gib kit (BloodFXAssets.HasGibAssets).</summary>
        Gib = 1,

        /// <summary>The peer loaded left and right footprint decals (BloodFXAssets.HasFootprintAssets).</summary>
        Footprint = 2,

        /// <summary>
        /// The peer registered the grabbable head NetworkObject (BloodFXHeadBodyPrefab) and has a
        /// complete gib kit, so it can be shown a head and build its visual (#1301).
        /// </summary>
        HeadBody = 4,

        /// <summary>
        /// The peer speaks Policy.v2, GibClaim.v2 and GibOutcome.v2 (the #1414 gib rules). Every
        /// build since #1414 announces it, whatever its assets.
        /// </summary>
        GibRules = 8,

        /// <summary>
        /// The peer has a handler for the Partial gib kind (#1414 S2), set only alongside
        /// <see cref="Gib"/>. The host checks a claim's kind against the kinds its victim announced.
        /// </summary>
        KindPartial = 16,

        /// <summary>The peer has a handler for the Split gib kind (#1414 S2), set only alongside <see cref="Gib"/>.</summary>
        KindSplit = 32,

        /// <summary>The peer has a handler for the Tear gib kind (#1414 S2), set only alongside <see cref="Gib"/>.</summary>
        KindTear = 64,

        /// <summary>The peer has a handler for the Spill gib kind (#1414 S2), set only alongside <see cref="Gib"/>.</summary>
        KindSpill = 128
    }

    /// <summary>
    /// Gib kind masks (<see cref="BloodFXGibKinds.Bit"/> per kind) to and from the Hello's kind
    /// capability bits (#1414 S2). Full has no bit of its own: it is what <see cref="BloodFXCapabilities.Gib"/>
    /// and <see cref="BloodFXCapabilities.GibRules"/> together promise. Plain BCL.
    /// </summary>
    internal static class BloodFXKindCapabilities
    {
        /// <summary>
        /// The kind bits a peer with <paramref name="kindMask"/>'s handlers announces: Partial,
        /// Split, Tear and Spill only. Full, None and kinds past Spill set nothing.
        /// </summary>
        internal static BloodFXCapabilities ForKindMask(byte kindMask)
        {
            BloodFXCapabilities capabilities = BloodFXCapabilities.None;
            if ((kindMask & BloodFXGibKinds.Bit(BloodFXGibKind.Partial)) != 0)
                capabilities |= BloodFXCapabilities.KindPartial;
            if ((kindMask & BloodFXGibKinds.Bit(BloodFXGibKind.Split)) != 0)
                capabilities |= BloodFXCapabilities.KindSplit;
            if ((kindMask & BloodFXGibKinds.Bit(BloodFXGibKind.Tear)) != 0)
                capabilities |= BloodFXCapabilities.KindTear;
            if ((kindMask & BloodFXGibKinds.Bit(BloodFXGibKind.Spill)) != 0)
                capabilities |= BloodFXCapabilities.KindSpill;
            return capabilities;
        }

        /// <summary>
        /// The kinds a peer that announced <paramref name="capabilities"/> can show: 0 unless it
        /// has both <see cref="BloodFXCapabilities.Gib"/> and <see cref="BloodFXCapabilities.GibRules"/>,
        /// otherwise Full plus each announced kind bit.
        /// </summary>
        internal static byte KindMaskOf(BloodFXCapabilities capabilities)
        {
            const BloodFXCapabilities gibRules = BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules;
            if ((capabilities & gibRules) != gibRules)
                return 0;

            int mask = BloodFXGibKinds.Bit(BloodFXGibKind.Full);
            if ((capabilities & BloodFXCapabilities.KindPartial) != 0)
                mask |= BloodFXGibKinds.Bit(BloodFXGibKind.Partial);
            if ((capabilities & BloodFXCapabilities.KindSplit) != 0)
                mask |= BloodFXGibKinds.Bit(BloodFXGibKind.Split);
            if ((capabilities & BloodFXCapabilities.KindTear) != 0)
                mask |= BloodFXGibKinds.Bit(BloodFXGibKind.Tear);
            if ((capabilities & BloodFXCapabilities.KindSpill) != 0)
                mask |= BloodFXGibKinds.Bit(BloodFXGibKind.Spill);
            return (byte)mask;
        }
    }

    /// <summary>
    /// Client-to-host capability announcement, wire kind <c>Y4NGZ.BloodFX.Hello.v1</c> (#1301).
    /// Plain BCL.
    ///
    /// <para>Layout: schema byte (1) | protocol byte | capability byte | plugin version
    /// (ushort byte count + UTF-8, at most <see cref="MaxVersionBytes"/>). Nothing may follow.</para>
    ///
    /// <para>Unknown capability bits are kept rather than rejected: they only describe the peer,
    /// and the host tests the bits it knows. The protocol byte is what decides compatibility.</para>
    /// </summary>
    internal readonly struct BloodFXHello
    {
        /// <summary>The only protocol this build speaks. The host treats any other value as incompatible.</summary>
        internal const byte ProtocolV1 = 1;

        /// <summary>Bound on the announced plugin version, in UTF-8 bytes. Longer versions are cut.</summary>
        internal const int MaxVersionBytes = 32;

        internal readonly byte Protocol;
        internal readonly BloodFXCapabilities Capabilities;
        internal readonly string PluginVersion;

        internal BloodFXHello(byte protocol, BloodFXCapabilities capabilities, string pluginVersion)
        {
            Protocol = protocol;
            Capabilities = capabilities;
            PluginVersion = pluginVersion ?? string.Empty;
        }

        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.Hello.Schema);
            writer.WriteByte(Protocol);
            writer.WriteByte((byte)Capabilities);
            writer.WriteString(PluginVersion, MaxVersionBytes);
        }

        /// <summary>Decodes a reader opened on a Hello payload. False on truncation or trailing bytes.</summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXHello hello)
        {
            hello = default;
            if (!reader.TryReadByte(out byte protocol)
                || !reader.TryReadByte(out byte capabilities)
                || !reader.TryReadString(MaxVersionBytes, out string version)
                || !reader.IsAtEnd)
            {
                return false;
            }

            hello = new BloodFXHello(protocol, (BloodFXCapabilities)capabilities, version);
            return true;
        }
    }

    /// <summary>
    /// What a peer can render beyond <see cref="BloodFXCapabilities"/>, whose byte is full
    /// (#1571), announced in its <see cref="BloodFXHelloFeatures"/>.
    /// </summary>
    [System.Flags]
    internal enum BloodFXFeatures : byte
    {
        None = 0,

        /// <summary>
        /// The peer has a handler for <c>Y4NGZ.BloodFX.GibTear.v1</c> (#1571 Track B: a limb an
        /// impact tore off a ragdoll), set only alongside <see cref="BloodFXCapabilities.Gib"/>.
        /// The host turns impact tears off for the whole lobby while one connected client lacks it.
        /// </summary>
        GibImpactTear = 1,

        /// <summary>
        /// The peer reads Policy.v5 source allowances (#1702) and may claim any kind its source's
        /// allowance holds (a multi-kind claim, e.g. the Stranger's chainsaw finisher by variant).
        /// The host checks a claim against an allowance only from a peer that announced this bit;
        /// any other claim follows the source's legacy rule ('Modded Creature Death Effect').
        /// </summary>
        GibSourceAllowances = 2,

        /// <summary>
        /// The peer honours the head tag's no-pickup bit (<c>BloodFXHeadBodyTag.NoPickup</c>):
        /// such a head lies there with no grab, no scan node and no hoarder bug. Set only alongside
        /// <see cref="BloodFXCapabilities.HeadBody"/>. The host shows such a head only to peers with it.
        /// </summary>
        HeadBodyNoPickup = 4,

        /// <summary>
        /// The peer reads Policy.v6, shows a head crush from <c>Y4NGZ.BloodFX.GibPartial.v2</c> and
        /// may claim the head crush key. The host certifies a head crush claim only from a peer that
        /// announced this bit and sends a live crush only to such peers.
        /// </summary>
        GibHeadCrush = 8,

        /// <summary>
        /// The peer reads Policy.v7 and tags Earth Leviathan deaths with their own source. The host
        /// judges a claim under that key by its row only from a peer that announced this bit; any
        /// other peer's table has no such source and decided it by 'Modded Creature', so the host
        /// does too.
        /// </summary>
        GibEarthLeviathan = 16,

        /// <summary>
        /// The peer reads Policy.v8 and honours the generic <c>Creature.ThrowImpact</c> source
        /// allowance. The host judges a claim under that key by its allowance only from a peer that
        /// announced this bit; any older peer read no row for it and decided it by 'Modded Creature',
        /// so the host does too.
        /// </summary>
        GibThrowImpact = 32,

        /// <summary>
        /// The peer has a handler for <c>Y4NGZ.BloodFX.GibCorpse.v1</c> (post-death Full corpse
        /// detonation on hard surface impact), set only alongside <see cref="BloodFXCapabilities.Gib"/>.
        /// The host runs a post-death Full corpse detonation only when every connected client
        /// announced this bit, so no peer keeps a grabbable intact corpse while others burst it.
        /// </summary>
        GibCorpseDetonate = 64
    }

    /// <summary>
    /// Client-to-host feature announcement, wire kind <c>Y4NGZ.BloodFX.HelloFeatures.v1</c> (#1571).
    /// Sent right before every Hello on the same sequenced channel, so a host on this build has it
    /// before the Hello; a host without a handler for it ignores it. Plain BCL.
    ///
    /// <para>Layout: schema byte (1) | feature byte. Nothing may follow. Unknown feature bits are
    /// kept rather than rejected, like the Hello's capability bits.</para>
    /// </summary>
    internal readonly struct BloodFXHelloFeatures
    {
        internal const int PayloadBytes = 2;

        internal readonly BloodFXFeatures Features;

        internal BloodFXHelloFeatures(BloodFXFeatures features)
        {
            Features = features;
        }

        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.HelloFeatures.Schema);
            writer.WriteByte((byte)Features);
        }

        /// <summary>
        /// What a peer on this build announces: always <see cref="BloodFXFeatures.GibSourceAllowances"/>,
        /// which this build reads and its owner resolver follows whenever the policy carries them,
        /// <see cref="BloodFXFeatures.GibHeadCrush"/>, <see cref="BloodFXFeatures.GibEarthLeviathan"/>
        /// and <see cref="BloodFXFeatures.GibThrowImpact"/>;
        /// <see cref="BloodFXFeatures.GibImpactTear"/> when <paramref name="readsImpactTears"/> (the
        /// gib kit and a handler for <c>GibTear.v1</c>, the handler that shows them);
        /// <see cref="BloodFXFeatures.GibCorpseDetonate"/> when <paramref name="readsCorpseDetonate"/>
        /// (the gib kit and a handler for <c>GibCorpse.v1</c>);
        /// <see cref="BloodFXFeatures.HeadBodyNoPickup"/> exactly when <paramref name="capabilities"/>
        /// hold <see cref="BloodFXCapabilities.HeadBody"/>.
        /// </summary>
        internal static BloodFXFeatures ForLocal(
            BloodFXCapabilities capabilities, bool readsImpactTears, bool readsCorpseDetonate = false)
        {
            BloodFXFeatures features = BloodFXFeatures.GibSourceAllowances | BloodFXFeatures.GibHeadCrush
                | BloodFXFeatures.GibEarthLeviathan | BloodFXFeatures.GibThrowImpact;
            if (readsImpactTears)
                features |= BloodFXFeatures.GibImpactTear;
            if (readsCorpseDetonate)
                features |= BloodFXFeatures.GibCorpseDetonate;
            if ((capabilities & BloodFXCapabilities.HeadBody) != 0)
                features |= BloodFXFeatures.HeadBodyNoPickup;
            return features;
        }

        /// <summary>Decodes a reader opened on a HelloFeatures payload. False on truncation or trailing bytes.</summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXHelloFeatures announcement)
        {
            announcement = default;
            if (!reader.TryReadByte(out byte features) || !reader.IsAtEnd)
                return false;

            announcement = new BloodFXHelloFeatures((BloodFXFeatures)features);
            return true;
        }
    }
}
