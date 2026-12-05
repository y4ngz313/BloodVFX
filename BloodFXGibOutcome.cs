namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One host-validated gib death, wire kind <c>Y4NGZ.BloodFX.GibOutcome.v2</c> (#1301, #1414).
    /// Plain BCL.
    ///
    /// <para>An outcome is world debris keyed by <see cref="DeathId"/> and nothing else: it names
    /// no player slot, so a late or duplicate outcome can never touch a revived, reconnected or
    /// reused slot. Every peer lays the pieces out from <see cref="Seed"/> with the same
    /// deterministic layout (<see cref="BloodFXGibLayout"/>); the physics that follows is each
    /// machine's own. <see cref="Kind"/> picks the handler that shows it.</para>
    ///
    /// <para>Layout: schema byte (1) | deathId uint (never 0) | seed uint | position 3 floats | yaw
    /// float (degrees) | body velocity 3 floats | suit id int | inShip bool | piece lifetime float
    /// seconds | host time float seconds | survivor maximum byte | chunk maximum byte (the 52 v1
    /// bytes) | kind byte (1..5; None is rejected) | source key (ushort byte count + ASCII; empty =
    /// no source, otherwise a valid <see cref="BloodFXGibSourceTable"/> key).
    /// <see cref="PayloadBytes"/> bytes with an empty key, at most
    /// <see cref="MaxPayloadBytesWithKey"/>; nothing may follow. Maxima past the caps are clamped.
    /// When <see cref="InShip"/> is set, position, yaw and velocity are relative to
    /// <c>StartOfRound.elevatorTransform</c> on the wire, otherwise they are world space. Inside
    /// the host ledger they are always world space.</para>
    /// </summary>
    internal readonly struct BloodFXGibOutcome
    {
        /// <summary>The payload with an empty source key.</summary>
        internal const int PayloadBytes = 55;

        /// <summary>The payload with the longest source key.</summary>
        internal const int MaxPayloadBytesWithKey = PayloadBytes + BloodFXGibSourceTable.MaxKeyBytes;

        /// <summary>The "Body Piece Lifetime" range the host clamps to.</summary>
        internal const float MinLifetimeSeconds = 10f;
        internal const float MaxLifetimeSeconds = 300f;

        /// <summary>Monotonic within one host session, starting at 1.</summary>
        internal readonly uint DeathId;

        /// <summary>Drives the piece layout on every peer.</summary>
        internal readonly uint Seed;

        /// <summary>The victim's feet: the claim position, or the host's place of death when the claim strayed.</summary>
        internal readonly BloodFXGibVec3 Position;

        internal readonly float Yaw;
        internal readonly BloodFXGibVec3 Velocity;
        internal readonly int SuitId;
        internal readonly bool InShip;

        /// <summary>How long the pieces stay, from the host's policy at the time of the death.</summary>
        internal readonly float LifetimeSeconds;

        /// <summary>Host <c>realtimeSinceStartup</c> when the claim was accepted; diagnostics.</summary>
        internal readonly float HostTime;

        /// <summary>The host's "Big Pieces Left" at certification, clamped to its cap.</summary>
        internal readonly int SurvivorMax;

        /// <summary>The host's "Small Chunks Left" at certification, clamped to its cap.</summary>
        internal readonly int ChunkMax;

        /// <summary>The certified kind, from the accepted claim.</summary>
        internal readonly BloodFXGibKind Kind;

        /// <summary>The death's source key from the accepted claim, or "" without a source.</summary>
        internal readonly string SourceKey;

        internal BloodFXGibOutcome(
            uint deathId,
            uint seed,
            BloodFXGibVec3 position,
            float yaw,
            BloodFXGibVec3 velocity,
            int suitId,
            bool inShip,
            float lifetimeSeconds,
            float hostTime,
            int survivorMax,
            int chunkMax,
            BloodFXGibKind kind,
            string sourceKey)
        {
            DeathId = deathId;
            Seed = seed;
            Position = position;
            Yaw = yaw;
            Velocity = velocity;
            SuitId = suitId;
            InShip = inShip;
            LifetimeSeconds = lifetimeSeconds;
            HostTime = hostTime;
            SurvivorMax = BloodFXGibCounts.ClampSurvivors(survivorMax);
            ChunkMax = BloodFXGibCounts.ClampChunks(chunkMax);
            Kind = kind;
            SourceKey = sourceKey ?? string.Empty;
        }

        /// <summary>The same outcome with its pose expressed in another frame (<paramref name="inShip"/>: ship-relative).</summary>
        internal BloodFXGibOutcome WithPose(BloodFXGibVec3 position, float yaw, BloodFXGibVec3 velocity, bool inShip)
        {
            return new BloodFXGibOutcome(
                DeathId, Seed, position, yaw, velocity, SuitId, inShip, LifetimeSeconds, HostTime, SurvivorMax, ChunkMax, Kind, SourceKey);
        }

        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.GibOutcome.Schema);
            writer.WriteUInt32(DeathId);
            writer.WriteUInt32(Seed);
            Position.Write(writer);
            writer.WriteSingle(Yaw);
            Velocity.Write(writer);
            writer.WriteInt32(SuitId);
            writer.WriteBool(InShip);
            writer.WriteSingle(LifetimeSeconds);
            writer.WriteSingle(HostTime);
            writer.WriteByte((byte)SurvivorMax);
            writer.WriteByte((byte)ChunkMax);
            writer.WriteByte((byte)Kind);
            writer.WriteString(SourceKey, BloodFXGibSourceTable.MaxKeyBytes);
        }

        /// <summary>
        /// Decodes a reader opened on a GibOutcome payload. False on truncation, trailing bytes,
        /// deathId 0, a lifetime outside (0, <see cref="MaxLifetimeSeconds"/>], any non-finite
        /// float, kind None or undefined, or a source key that is too long or not valid.
        /// </summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibOutcome outcome)
        {
            outcome = default;
            if (!reader.TryReadUInt32(out uint deathId)
                || !reader.TryReadUInt32(out uint seed)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 position)
                || !reader.TryReadSingle(out float yaw)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 velocity)
                || !reader.TryReadInt32(out int suitId)
                || !reader.TryReadBool(out bool inShip)
                || !reader.TryReadSingle(out float lifetime)
                || !reader.TryReadSingle(out float hostTime)
                || !reader.TryReadByte(out byte survivorMax)
                || !reader.TryReadByte(out byte chunkMax)
                || !reader.TryReadByte(out byte kind)
                || !reader.TryReadString(BloodFXGibSourceTable.MaxKeyBytes, out string sourceKey)
                || !reader.IsAtEnd)
            {
                return false;
            }

            if (deathId == 0u
                || !BloodFXGibVec3.IsFiniteValue(yaw)
                || !BloodFXGibVec3.IsFiniteValue(hostTime)
                || !BloodFXGibVec3.IsFiniteValue(lifetime)
                || lifetime <= 0f
                || lifetime > MaxLifetimeSeconds
                || !BloodFXGibKinds.IsDefined(kind)
                || (sourceKey.Length != 0 && !BloodFXGibSourceTable.IsValidKey(sourceKey)))
            {
                return false;
            }

            outcome = new BloodFXGibOutcome(
                deathId,
                seed,
                position,
                yaw,
                velocity,
                suitId,
                inShip,
                lifetime,
                hostTime,
                survivorMax,
                chunkMax,
                (BloodFXGibKind)kind,
                sourceKey);
            return true;
        }
    }
}
