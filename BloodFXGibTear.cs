namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One limb an impact tore off a ragdoll, wire kind <c>Y4NGZ.BloodFX.GibTear.v1</c> (#1571
    /// Track B). The host decides it and sends it to every capable client; every peer, the host
    /// included, hides the limb on its copy of the slot's corpse and launches the piece with
    /// <see cref="Velocity"/>, not its own rigidbody's, which differs per peer. Plain BCL.
    ///
    /// <para>Layout: schema byte (1) | deathId uint (never 0) | slot ushort | limb byte (exactly
    /// one bit within <see cref="BloodFXGibPartialLimbs.AllMask"/>) | sequence byte
    /// (1..<see cref="BloodFXGibImpactRules.MaxLimbCount"/>) | seed uint | contact point 3 floats |
    /// velocity 3 floats | suit id int | piece lifetime float seconds. Every float finite, the
    /// lifetime 0 or more. Exactly <see cref="PayloadBytes"/> bytes; nothing may follow.</para>
    ///
    /// <para><see cref="DeathId"/> comes from the host gib ledger's counter, issued for the corpse's
    /// first impact tear, so it never collides with a claimed death's. <see cref="Sequence"/> counts
    /// the corpse's impact tears from 1, in the order the host decided them.</para>
    /// </summary>
    internal readonly struct BloodFXGibTear
    {
        internal const int PayloadBytes = 45;

        internal readonly uint DeathId;

        /// <summary>The victim's player slot (<c>allPlayerScripts</c> index), 0..65535 on the wire.</summary>
        internal readonly int Slot;

        internal readonly BloodFXGibPartialLimb Limb;

        /// <summary>1 for the corpse's first impact tear, then 2, … in the host's order.</summary>
        internal readonly byte Sequence;

        /// <summary>The host's seed: the torn piece's variant and spin derive from it.</summary>
        internal readonly uint Seed;

        /// <summary>Where the limb hit, world space.</summary>
        internal readonly BloodFXGibVec3 ContactPoint;

        /// <summary>The struck part's velocity after the hit, quantised like a claim's, world space.</summary>
        internal readonly BloodFXGibVec3 Velocity;

        internal readonly int SuitId;

        /// <summary>How long the torn piece stays, from the host's policy at the time of the tear.</summary>
        internal readonly float LifetimeSeconds;

        internal BloodFXGibTear(
            uint deathId,
            int slot,
            BloodFXGibPartialLimb limb,
            byte sequence,
            uint seed,
            BloodFXGibVec3 contactPoint,
            BloodFXGibVec3 velocity,
            int suitId,
            float lifetimeSeconds)
        {
            DeathId = deathId;
            Slot = slot;
            Limb = limb;
            Sequence = sequence;
            Seed = seed;
            ContactPoint = contactPoint;
            Velocity = velocity;
            SuitId = suitId;
            LifetimeSeconds = lifetimeSeconds;
        }

        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.GibTear.Schema);
            writer.WriteUInt32(DeathId);
            writer.WriteUInt16(unchecked((ushort)Slot));
            writer.WriteByte((byte)Limb);
            writer.WriteByte(Sequence);
            writer.WriteUInt32(Seed);
            ContactPoint.Write(writer);
            Velocity.Write(writer);
            writer.WriteInt32(SuitId);
            writer.WriteSingle(LifetimeSeconds);
        }

        /// <summary>
        /// Decodes a reader opened on a GibTear payload. False on truncation, trailing bytes,
        /// deathId 0, a limb that is not exactly one limb, a sequence outside
        /// 1..<see cref="BloodFXGibImpactRules.MaxLimbCount"/>, a non-finite point or velocity, or a
        /// lifetime that is not finite or below 0.
        /// </summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibTear tear)
        {
            tear = default;
            if (!reader.TryReadUInt32(out uint deathId)
                || !reader.TryReadUInt16(out ushort slot)
                || !reader.TryReadByte(out byte limb)
                || !reader.TryReadByte(out byte sequence)
                || !reader.TryReadUInt32(out uint seed)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 contactPoint)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 velocity)
                || !reader.TryReadInt32(out int suitId)
                || !reader.TryReadSingle(out float lifetime)
                || !reader.IsAtEnd)
            {
                return false;
            }

            if (deathId == 0u
                || !BloodFXGibPartialLimbs.IsSingle((BloodFXGibPartialLimb)limb)
                || sequence == 0
                || sequence > BloodFXGibImpactRules.MaxLimbCount
                || !BloodFXGibVec3.IsFiniteValue(lifetime)
                || lifetime < 0f)
            {
                return false;
            }

            tear = new BloodFXGibTear(
                deathId, slot, (BloodFXGibPartialLimb)limb, sequence, seed, contactPoint, velocity, suitId, lifetime);
            return true;
        }

        /// <summary>The tear as the GibPartial plan the ragdoll code shows it from (a live, one-limb Tear).</summary>
        internal BloodFXGibPartialMessage AsPartialPlan()
        {
            return new BloodFXGibPartialMessage(DeathId, Slot, BloodFXGibKind.Tear, Limb, false, Seed, Velocity, SuitId, LifetimeSeconds);
        }
    }
}
