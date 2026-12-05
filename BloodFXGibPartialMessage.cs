namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One host-certified Partial, Split or Tear death, wire kinds
    /// <c>Y4NGZ.BloodFX.GibPartial.v1</c> (#1414 D-f) and <c>Y4NGZ.BloodFX.GibPartial.v2</c>
    /// (a live head crush). Plain BCL.
    ///
    /// <para>Unlike a Full outcome it names the slot: the body stays, and every peer finds the
    /// victim's ragdoll through <c>allPlayerScripts[slot].deadBody</c>. <see cref="DeathId"/>
    /// keeps a stale or duplicate message off a revived slot. A <see cref="Replay"/> message is
    /// the host's late-join resend: it only hides the limbs, with no piece and no blood.</para>
    ///
    /// <para>Layout: schema byte (1) | deathId uint (never 0) | slot ushort | kind byte (Partial,
    /// Split or Tear) | limbs byte (bits within <see cref="BloodFXGibPartialLimbs.AllMask"/>;
    /// Partial exactly one, Tear one or two, Split none; a Replay's Partial or Tear any non-empty
    /// set, since it also hides the limbs impacts tore, #1571) | flags byte (bit 0 Replay, every
    /// other bit 0) | seed uint | velocity 3 floats (finite) | suit id int | piece lifetime float
    /// seconds (finite, 0 or more). Exactly <see cref="PayloadBytes"/> bytes; nothing may follow.
    /// GibPartial.v2 is the same layout with flags bit 1 <see cref="CrushFlag"/>, valid only on a
    /// live Partial of exactly the head.</para>
    /// </summary>
    internal readonly struct BloodFXGibPartialMessage
    {
        internal const int PayloadBytes = 34;

        /// <summary>Flags bit 0: a late-join resend.</summary>
        internal const byte ReplayFlag = 1;

        /// <summary>Flags bit 1, GibPartial.v2 only: a live head crush.</summary>
        internal const byte CrushFlag = 2;

        /// <summary>The host ledger's id of the death; never 0.</summary>
        internal readonly uint DeathId;

        /// <summary>The victim's player slot (<c>allPlayerScripts</c> index), 0..65535 on the wire.</summary>
        internal readonly int Slot;

        internal readonly BloodFXGibKind Kind;
        internal readonly BloodFXGibPartialLimb Limbs;
        internal readonly bool Replay;

        /// <summary>A live head crush (GibPartial.v2): blood at the neck and no head piece.</summary>
        internal readonly bool Crush;

        /// <summary>The host's outcome seed: the dog's tear plan and the split's chunks derive from it.</summary>
        internal readonly uint Seed;

        /// <summary>The claim's body velocity, world space.</summary>
        internal readonly BloodFXGibVec3 Velocity;

        internal readonly int SuitId;

        /// <summary>How long the torn pieces stay, from the host's policy at the time of the death.</summary>
        internal readonly float LifetimeSeconds;

        internal BloodFXGibPartialMessage(
            uint deathId,
            int slot,
            BloodFXGibKind kind,
            BloodFXGibPartialLimb limbs,
            bool replay,
            uint seed,
            BloodFXGibVec3 velocity,
            int suitId,
            float lifetimeSeconds,
            bool crush = false)
        {
            DeathId = deathId;
            Slot = slot;
            Kind = kind;
            Limbs = limbs;
            Replay = replay;
            Seed = seed;
            Velocity = velocity;
            SuitId = suitId;
            LifetimeSeconds = lifetimeSeconds;
            Crush = crush;
        }

        /// <summary>The same message marked as a late-join resend, which only hides: a crush is no longer one.</summary>
        internal BloodFXGibPartialMessage WithReplay()
        {
            return new BloodFXGibPartialMessage(DeathId, Slot, Kind, Limbs, true, Seed, Velocity, SuitId, LifetimeSeconds);
        }

        /// <summary>The same message with other limbs (a host dog tear that was cancelled part-way).</summary>
        internal BloodFXGibPartialMessage WithLimbs(BloodFXGibPartialLimb limbs)
        {
            return new BloodFXGibPartialMessage(DeathId, Slot, Kind, limbs, Replay, Seed, Velocity, SuitId, LifetimeSeconds, Crush);
        }

        /// <summary>
        /// The wire a live message goes on and the feature its recipients must have announced: a
        /// crush GibPartial.v2 and <see cref="BloodFXFeatures.GibHeadCrush"/>, every other message
        /// GibPartial.v1 and no feature.
        /// </summary>
        internal string LiveWireName(out BloodFXFeatures feature)
        {
            feature = Crush ? BloodFXFeatures.GibHeadCrush : BloodFXFeatures.None;
            return Crush ? BloodFXWire.GibPartialV2Name : BloodFXWire.GibPartialName;
        }

        /// <summary>
        /// True when <paramref name="limbs"/> is a shape <paramref name="kind"/> may carry:
        /// Partial exactly one limb, Tear one or two, Split none; every other kind is refused.
        /// </summary>
        internal static bool IsValidShape(BloodFXGibKind kind, BloodFXGibPartialLimb limbs)
        {
            if (!BloodFXGibPartialLimbs.IsValidMask((byte)limbs))
                return false;

            int count = BloodFXGibPartialLimbs.Count(limbs);
            switch (kind)
            {
                case BloodFXGibKind.Partial:
                    return count == 1;
                case BloodFXGibKind.Tear:
                    return count == 1 || count == 2;
                case BloodFXGibKind.Split:
                    return count == 0;
                default:
                    return false;
            }
        }

        /// <summary>
        /// <see cref="IsValidShape(BloodFXGibKind, BloodFXGibPartialLimb)"/> for a live message; a
        /// Replay's Partial or Tear may hide any non-empty set of limbs (#1571: the late-join replay
        /// also carries the limbs impacts tore off the corpse).
        /// </summary>
        internal static bool IsValidShape(BloodFXGibKind kind, BloodFXGibPartialLimb limbs, bool replay)
        {
            if (!replay || (kind != BloodFXGibKind.Partial && kind != BloodFXGibKind.Tear))
                return IsValidShape(kind, limbs);

            return BloodFXGibPartialLimbs.IsValidMask((byte)limbs) && limbs != BloodFXGibPartialLimb.None;
        }

        /// <summary>Writes the GibPartial.v1 payload, which never carries <see cref="CrushFlag"/>.</summary>
        internal void Write(BloodFXWireWriter writer)
        {
            Write(writer, Replay ? ReplayFlag : (byte)0);
        }

        /// <summary>Writes the GibPartial.v2 payload: the v1 layout with <see cref="CrushFlag"/> for a crush.</summary>
        internal void WriteV2(BloodFXWireWriter writer)
        {
            Write(writer, (byte)((Replay ? ReplayFlag : 0) | (Crush ? CrushFlag : 0)));
        }

        /// <summary>
        /// Decodes a reader opened on a GibPartial.v1 payload. False on truncation, trailing bytes,
        /// deathId 0, a kind other than Partial, Split or Tear, limbs outside
        /// <see cref="BloodFXGibPartialLimbs.AllMask"/> or of the wrong count for the kind
        /// (<see cref="IsValidShape(BloodFXGibKind, BloodFXGibPartialLimb, bool)"/>), a flag bit
        /// other than Replay, a non-finite velocity, or a lifetime that is not finite or below 0.
        /// </summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibPartialMessage message)
        {
            return TryRead(ref reader, ReplayFlag, out message);
        }

        /// <summary>
        /// Decodes a reader opened on a GibPartial.v2 payload: <see cref="TryRead(ref BloodFXWireReader, out BloodFXGibPartialMessage)"/>
        /// with <see cref="CrushFlag"/> allowed, but only on a Partial of exactly the head without Replay.
        /// </summary>
        internal static bool TryReadV2(ref BloodFXWireReader reader, out BloodFXGibPartialMessage message)
        {
            return TryRead(ref reader, ReplayFlag | CrushFlag, out message);
        }

        private void Write(BloodFXWireWriter writer, byte flags)
        {
            writer.Begin(BloodFXWire.SchemaV1);
            writer.WriteUInt32(DeathId);
            writer.WriteUInt16(unchecked((ushort)Slot));
            writer.WriteByte((byte)Kind);
            writer.WriteByte((byte)Limbs);
            writer.WriteByte(flags);
            writer.WriteUInt32(Seed);
            Velocity.Write(writer);
            writer.WriteInt32(SuitId);
            writer.WriteSingle(LifetimeSeconds);
        }

        private static bool TryRead(ref BloodFXWireReader reader, int knownFlags, out BloodFXGibPartialMessage message)
        {
            message = default;
            if (!reader.TryReadUInt32(out uint deathId)
                || !reader.TryReadUInt16(out ushort slot)
                || !reader.TryReadByte(out byte kind)
                || !reader.TryReadByte(out byte limbs)
                || !reader.TryReadByte(out byte flags)
                || !reader.TryReadUInt32(out uint seed)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 velocity)
                || !reader.TryReadInt32(out int suitId)
                || !reader.TryReadSingle(out float lifetime)
                || !reader.IsAtEnd)
            {
                return false;
            }

            bool replay = (flags & ReplayFlag) != 0;
            bool crush = (flags & CrushFlag) != 0;
            if (deathId == 0u
                || (flags & ~knownFlags) != 0
                || !IsValidShape((BloodFXGibKind)kind, (BloodFXGibPartialLimb)limbs, replay)
                || (crush && (replay || kind != (byte)BloodFXGibKind.Partial || limbs != (byte)BloodFXGibPartialLimb.Head))
                || !BloodFXGibVec3.IsFiniteValue(lifetime)
                || lifetime < 0f)
            {
                return false;
            }

            message = new BloodFXGibPartialMessage(
                deathId,
                slot,
                (BloodFXGibKind)kind,
                (BloodFXGibPartialLimb)limbs,
                replay,
                seed,
                velocity,
                suitId,
                lifetime,
                crush);
            return true;
        }
    }
}
