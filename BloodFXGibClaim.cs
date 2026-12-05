using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// A dying owner's request for a gib outcome, wire kinds <c>Y4NGZ.BloodFX.GibClaim.v2</c>
    /// (#1301, #1414) and <c>Y4NGZ.BloodFX.GibClaim.v3</c> (#1571). Plain BCL.
    ///
    /// <para>Sent once, by the owner whose <c>KillPlayer</c> prefix selected a gib kind for its
    /// own fatal death. It carries the pose captured BEFORE vanilla hid the rig and moved the
    /// player out of the ship hierarchy, so every peer shows the outcome where the body stood, and
    /// what the host needs to recompute the decision: the kind, the owner's death counter (a roll
    /// input), the death's source key and, in v3, the facts the velocity rules read.</para>
    ///
    /// <para>v2 layout: schema byte (1) | slot ushort | cause byte (CauseOfDeath value, at most
    /// <see cref="BloodFXCauseMask.MaxCauseValue"/>) | policy epoch uint | position 3 floats | yaw
    /// float (degrees) | body velocity 3 floats | suit id int | inShip bool | kind byte (1..5; None
    /// is rejected) | death counter uint | source key (ushort byte count + ASCII; empty = no
    /// source, otherwise 1-<see cref="BloodFXGibSourceTable.MaxKeyBytes"/> characters of
    /// A-Z a-z 0-9 . _ -). <see cref="PayloadBytes"/> bytes with an empty key, at most
    /// <see cref="MaxPayloadBytesWithKey"/>. v3 layout: the v2 fields up to the death counter |
    /// death flags byte (<see cref="BloodFXGibDeathFlags"/>; unknown bits are rejected) | source
    /// key; <see cref="PayloadBytesV3"/> to <see cref="MaxPayloadBytesWithKeyV3"/> bytes. Nothing
    /// may follow either. When <see cref="InShip"/> is set, position, yaw and velocity are
    /// relative to <c>StartOfRound.elevatorTransform</c>, otherwise they are world space.</para>
    ///
    /// <para><b>Velocity.</b> Every claim holds its velocity quantised (<see cref="QuantizeVelocity"/>),
    /// so the velocity the owner resolved from is bit for bit the one the host decodes; a
    /// quantised velocity quantises to itself.</para>
    /// </summary>
    internal readonly struct BloodFXGibClaim
    {
        /// <summary>The v2 payload with an empty source key.</summary>
        internal const int PayloadBytes = 48;

        /// <summary>The v2 payload with the longest source key.</summary>
        internal const int MaxPayloadBytesWithKey = PayloadBytes + BloodFXGibSourceTable.MaxKeyBytes;

        /// <summary>The v3 payload with an empty source key.</summary>
        internal const int PayloadBytesV3 = PayloadBytes + 1;

        /// <summary>The v3 payload with the longest source key.</summary>
        internal const int MaxPayloadBytesWithKeyV3 = PayloadBytesV3 + BloodFXGibSourceTable.MaxKeyBytes;

        /// <summary>
        /// Fastest body velocity a claim or outcome carries, m/s (a quantised velocity may pass it
        /// by less than one <see cref="VelocityStep"/>). A landmine hands KillPlayer 80 m/s divided
        /// by the distance (Landmine.cs:412), so a point-blank kill still reaches the velocity
        /// rules at its real speed; the launch and the inherited fraction clamp their own share.
        /// </summary>
        internal const float MaxBodySpeed = BloodFXGibRules.MaxVelocity;

        /// <summary>The velocity grid, m/s per step: a power of two, so every quantised component is exact in a float.</summary>
        internal const float VelocityStep = 1f / StepsPerMetre;

        private const int StepsPerMetre = 64;
        private const byte KnownDeathFlags = (byte)(BloodFXGibDeathFlags.BodyKept | BloodFXGibDeathFlags.Sliced);

        /// <summary>The dying player's slot (<c>allPlayerScripts</c> index, = <c>playerClientId</c>).</summary>
        internal readonly int Slot;

        /// <summary>CauseOfDeath value passed to KillPlayer.</summary>
        internal readonly int Cause;

        /// <summary>Epoch of the policy the owner decided under; the host checks the claim against that policy.</summary>
        internal readonly uint Epoch;

        internal readonly BloodFXGibVec3 Position;
        internal readonly float Yaw;

        /// <summary>KillPlayer's body velocity, quantised (<see cref="QuantizeVelocity"/>).</summary>
        internal readonly BloodFXGibVec3 Velocity;

        /// <summary><c>PlayerControllerB.currentSuitID</c> at death: the suit the recognizable pieces wear.</summary>
        internal readonly int SuitId;

        /// <summary>The player was in the ship; the pose is ship-relative on the wire.</summary>
        internal readonly bool InShip;

        /// <summary>The kind the owner's rules selected.</summary>
        internal readonly BloodFXGibKind Kind;

        /// <summary>The owner's session death counter at this death (a roll input).</summary>
        internal readonly uint DeathCounter;

        /// <summary>The death's source key in canonical spelling, or "" without a source.</summary>
        internal readonly string SourceKey;

        /// <summary>
        /// The owner decided under rules with the velocity rules (Policy.v3), so the claim travels
        /// as GibClaim.v3 and the host judges it with them; false for a GibClaim.v2.
        /// </summary>
        internal readonly bool VelocityRules;

        /// <summary>The death facts a v3 claim carries; None on a v2 claim.</summary>
        internal readonly BloodFXGibDeathFlags DeathFlags;

        /// <summary>A GibClaim.v2: decided without the velocity rules.</summary>
        internal BloodFXGibClaim(
            int slot,
            int cause,
            uint epoch,
            BloodFXGibVec3 position,
            float yaw,
            BloodFXGibVec3 velocity,
            int suitId,
            bool inShip,
            BloodFXGibKind kind,
            uint deathCounter,
            string sourceKey)
            : this(slot, cause, epoch, position, yaw, velocity, suitId, inShip, kind, deathCounter, sourceKey, false, BloodFXGibDeathFlags.None)
        {
        }

        /// <summary>A GibClaim.v3: decided under the velocity rules, with the death's facts.</summary>
        internal BloodFXGibClaim(
            int slot,
            int cause,
            uint epoch,
            BloodFXGibVec3 position,
            float yaw,
            BloodFXGibVec3 velocity,
            int suitId,
            bool inShip,
            BloodFXGibKind kind,
            uint deathCounter,
            string sourceKey,
            BloodFXGibDeathFlags deathFlags)
            : this(slot, cause, epoch, position, yaw, velocity, suitId, inShip, kind, deathCounter, sourceKey, true, deathFlags)
        {
        }

        private BloodFXGibClaim(
            int slot,
            int cause,
            uint epoch,
            BloodFXGibVec3 position,
            float yaw,
            BloodFXGibVec3 velocity,
            int suitId,
            bool inShip,
            BloodFXGibKind kind,
            uint deathCounter,
            string sourceKey,
            bool velocityRules,
            BloodFXGibDeathFlags deathFlags)
        {
            Slot = slot;
            Cause = cause;
            Epoch = epoch;
            Position = position;
            Yaw = yaw;
            Velocity = QuantizeVelocity(velocity);
            SuitId = suitId;
            InShip = inShip;
            Kind = kind;
            DeathCounter = deathCounter;
            SourceKey = sourceKey ?? string.Empty;
            VelocityRules = velocityRules;
            DeathFlags = deathFlags;
        }

        /// <summary>
        /// What the velocity rules judge this death on: the quantised velocity and the yaw in the
        /// claim's frame, and the sliced flag. <see cref="BloodFXGibMotion.None"/> for a v2 claim
        /// and for a death that left no body.
        /// </summary>
        internal BloodFXGibMotion Motion =>
            VelocityRules && (DeathFlags & BloodFXGibDeathFlags.BodyKept) != 0
                ? new BloodFXGibMotion(Velocity, Yaw, (DeathFlags & BloodFXGibDeathFlags.Sliced) != 0)
                : BloodFXGibMotion.None;

        /// <summary>The same claim with its pose expressed in another frame (<paramref name="inShip"/>: ship-relative).</summary>
        internal BloodFXGibClaim WithPose(BloodFXGibVec3 position, float yaw, BloodFXGibVec3 velocity, bool inShip)
        {
            return new BloodFXGibClaim(
                Slot, Cause, Epoch, position, yaw, velocity, SuitId, inShip, Kind, DeathCounter, SourceKey, VelocityRules, DeathFlags);
        }

        /// <summary>The same claim carrying the owner's decision: <paramref name="kind"/> under <paramref name="sourceKey"/>.</summary>
        internal BloodFXGibClaim WithDecision(BloodFXGibKind kind, string sourceKey)
        {
            return new BloodFXGibClaim(
                Slot, Cause, Epoch, Position, Yaw, Velocity, SuitId, InShip, kind, DeathCounter, sourceKey, VelocityRules, DeathFlags);
        }

        /// <summary>The wire kind this claim travels as: GibClaim.v3 under the velocity rules, GibClaim.v2 otherwise.</summary>
        internal string WireName => VelocityRules ? BloodFXWire.GibClaimV3Name : BloodFXWire.GibClaimName;

        /// <summary>True when the claim fits the wire: slot and cause in range, a defined kind, known death flags, and an empty or valid source key.</summary>
        internal bool IsEncodable =>
            Slot >= 0
            && Slot <= ushort.MaxValue
            && Cause >= 0
            && Cause <= BloodFXCauseMask.MaxCauseValue
            && BloodFXGibKinds.IsDefined((int)Kind)
            && ((byte)DeathFlags & ~KnownDeathFlags) == 0
            && (string.IsNullOrEmpty(SourceKey) || BloodFXGibSourceTable.IsValidKey(SourceKey));

        /// <summary>
        /// <paramref name="velocity"/> as a claim holds it: zero when not finite, scaled down to
        /// <see cref="MaxBodySpeed"/> when it is more than one <see cref="VelocityStep"/> past it,
        /// then each component cut toward zero onto the <see cref="VelocityStep"/> grid. Cutting
        /// toward zero never lengthens it, so a quantised velocity quantises to itself.
        /// </summary>
        internal static BloodFXGibVec3 QuantizeVelocity(in BloodFXGibVec3 velocity)
        {
            if (!velocity.IsFinite)
                return default;

            float speed = velocity.Magnitude;
            BloodFXGibVec3 capped = speed > MaxBodySpeed + VelocityStep ? velocity.Scale(MaxBodySpeed / speed) : velocity;
            return new BloodFXGibVec3(Snap(capped.X), Snap(capped.Y), Snap(capped.Z));
        }

        /// <summary>Writes this claim as <see cref="WireName"/> lays it out.</summary>
        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(VelocityRules ? BloodFXWire.GibClaimV3.Schema : BloodFXWire.GibClaim.Schema);
            writer.WriteUInt16((ushort)Slot);
            writer.WriteByte((byte)Cause);
            writer.WriteUInt32(Epoch);
            Position.Write(writer);
            writer.WriteSingle(Yaw);
            Velocity.Write(writer);
            writer.WriteInt32(SuitId);
            writer.WriteBool(InShip);
            writer.WriteByte((byte)Kind);
            writer.WriteUInt32(DeathCounter);
            if (VelocityRules)
                writer.WriteByte((byte)DeathFlags);
            writer.WriteString(SourceKey, BloodFXGibSourceTable.MaxKeyBytes);
        }

        /// <summary>
        /// Decodes a reader opened on a GibClaim.v2 payload. False on truncation, trailing bytes, a
        /// cause past the mask, any non-finite float, kind None or undefined, or a source key that
        /// is too long or not valid.
        /// </summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibClaim claim)
        {
            return TryRead(ref reader, false, out claim);
        }

        /// <summary>Decodes a reader opened on a GibClaim.v3 payload: the v2 rules, and unknown death flag bits rejected.</summary>
        internal static bool TryReadV3(ref BloodFXWireReader reader, out BloodFXGibClaim claim)
        {
            return TryRead(ref reader, true, out claim);
        }

        private static bool TryRead(ref BloodFXWireReader reader, bool v3, out BloodFXGibClaim claim)
        {
            claim = default;
            byte deathFlags = 0;
            if (!reader.TryReadUInt16(out ushort slot)
                || !reader.TryReadByte(out byte cause)
                || !reader.TryReadUInt32(out uint epoch)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 position)
                || !reader.TryReadSingle(out float yaw)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 velocity)
                || !reader.TryReadInt32(out int suitId)
                || !reader.TryReadBool(out bool inShip)
                || !reader.TryReadByte(out byte kind)
                || !reader.TryReadUInt32(out uint deathCounter)
                || (v3 && !reader.TryReadByte(out deathFlags))
                || !reader.TryReadString(BloodFXGibSourceTable.MaxKeyBytes, out string sourceKey)
                || !reader.IsAtEnd)
            {
                return false;
            }

            if (cause > BloodFXCauseMask.MaxCauseValue
                || !BloodFXGibVec3.IsFiniteValue(yaw)
                || !velocity.IsFinite
                || !BloodFXGibKinds.IsDefined(kind)
                || (deathFlags & ~KnownDeathFlags) != 0
                || (sourceKey.Length != 0 && !BloodFXGibSourceTable.IsValidKey(sourceKey)))
            {
                return false;
            }

            claim = new BloodFXGibClaim(
                slot, cause, epoch, position, yaw, velocity, suitId, inShip, (BloodFXGibKind)kind, deathCounter, sourceKey,
                v3, (BloodFXGibDeathFlags)deathFlags);
            return true;
        }

        private static float Snap(float value)
        {
            return (float)(Math.Truncate((double)value * StepsPerMetre) / StepsPerMetre);
        }
    }
}
