namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>How a Spill death throws its chunks (#1414 S3). The value travels in GibSpill.v1.</summary>
    internal enum BloodFXGibSpillStyle : byte
    {
        /// <summary>Not a style; rejected on the wire.</summary>
        None = 0,

        /// <summary>Forest Giant and Earth Leviathan: chunks drop out of the mouth, outward and down.</summary>
        Mouth = 1,

        /// <summary>Cadaver Bloom (and any other source): chunks burst outward and up.</summary>
        Burst = 2
    }

    /// <summary>
    /// The creature a Spill death launches from, as the host's scene resolved it: the anchor's
    /// NGO <c>NetworkObjectId</c>, the launch point in that object's local space and the anchor's
    /// recent world velocity.
    /// </summary>
    internal readonly struct BloodFXGibSpillAnchor
    {
        /// <summary>NGO <c>NetworkObjectId</c>; 0 means no anchor.</summary>
        internal readonly ulong NetworkObjectId;

        /// <summary>The launch point in the anchor <c>NetworkObject.transform</c>'s local space.</summary>
        internal readonly BloodFXGibVec3 Offset;

        /// <summary>The anchor's world velocity, m/s.</summary>
        internal readonly BloodFXGibVec3 Velocity;

        internal BloodFXGibSpillAnchor(ulong networkObjectId, BloodFXGibVec3 offset, BloodFXGibVec3 velocity)
        {
            NetworkObjectId = networkObjectId;
            Offset = offset;
            Velocity = velocity;
        }
    }

    /// <summary>
    /// One certified Spill death, wire kind <c>Y4NGZ.BloodFX.GibSpill.v1</c> (#1414 S3), host to
    /// clients. Plain BCL.
    ///
    /// <para>A Spill death is one vanilla already leaves bodiless (a Forest Giant eating a player,
    /// a Cadaver Bloom bursting out of one, an Earth Leviathan swallowing one): no head, no body
    /// and no item change, only cosmetic chunks and blood thrown from the creature. Like a
    /// GibOutcome it is keyed by <see cref="DeathId"/> alone, and every peer lays the chunks out
    /// from <see cref="Seed"/> with <see cref="BloodFXGibSpillLayout"/>. Each peer resolves
    /// <see cref="AnchorId"/> itself and launches from <see cref="AnchorOffset"/> on it, or from
    /// <see cref="Fallback"/> when the anchor is missing there or strayed
    /// (<see cref="BloodFXGibSpillLayout.Origin"/>).</para>
    ///
    /// <para>Layout: schema byte (1) | deathId uint (never 0) | seed uint | style byte (1 Mouth, 2
    /// Burst) | anchor id ulong (0 = none) | anchor offset 3 floats | fallback 3 floats | inShip bool
    /// | velocity 3 floats | chunk count byte (<see cref="BloodFXGibSpillLayout.MinChunks"/>..
    /// <see cref="BloodFXGibSpillLayout.MaxChunks"/>) | chunk lifetime float seconds
    /// (<see cref="BloodFXGibOutcome.MinLifetimeSeconds"/>..<see cref="BloodFXGibOutcome.MaxLifetimeSeconds"/>).
    /// Always <see cref="PayloadBytes"/> bytes; nothing may follow. When <see cref="InShip"/> is set,
    /// <see cref="Fallback"/> is relative to <c>StartOfRound.elevatorTransform</c> on the wire,
    /// otherwise it is world space; <see cref="Velocity"/> is always world space.</para>
    /// </summary>
    internal readonly struct BloodFXGibSpill
    {
        /// <summary>Every GibSpill payload, schema byte included.</summary>
        internal const int PayloadBytes = 60;

        /// <summary>The layout has no variable part, so the largest payload is the only one.</summary>
        internal const int MaxPayloadBytes = PayloadBytes;

        /// <summary>The certified outcome's deathId; never 0.</summary>
        internal readonly uint DeathId;

        /// <summary>The certified outcome's seed; drives the chunk layout on every peer.</summary>
        internal readonly uint Seed;

        internal readonly BloodFXGibSpillStyle Style;

        /// <summary>The anchor's NGO <c>NetworkObjectId</c>; 0 = no anchor, launch from <see cref="Fallback"/>.</summary>
        internal readonly ulong AnchorId;

        /// <summary>The launch point in the anchor's local space; zero without an anchor.</summary>
        internal readonly BloodFXGibVec3 AnchorOffset;

        /// <summary>The place of death (the outcome's position).</summary>
        internal readonly BloodFXGibVec3 Fallback;

        internal readonly bool InShip;

        /// <summary>The anchor's inherited world velocity, at most <see cref="BloodFXGibSpillLayout.MaxInheritedSpeed"/>.</summary>
        internal readonly BloodFXGibVec3 Velocity;

        /// <summary>How many chunks every peer lays out.</summary>
        internal readonly int ChunkCount;

        /// <summary>How long the chunks stay, from the certified outcome.</summary>
        internal readonly float LifetimeSeconds;

        /// <summary>
        /// The velocity is clamped to <see cref="BloodFXGibSpillLayout.MaxInheritedSpeed"/> (zero
        /// when not finite), the chunk count to the layout's range and the lifetime to the
        /// outcome's range.
        /// </summary>
        internal BloodFXGibSpill(
            uint deathId,
            uint seed,
            BloodFXGibSpillStyle style,
            ulong anchorId,
            BloodFXGibVec3 anchorOffset,
            BloodFXGibVec3 fallback,
            bool inShip,
            BloodFXGibVec3 velocity,
            int chunkCount,
            float lifetimeSeconds)
        {
            DeathId = deathId;
            Seed = seed;
            Style = style;
            AnchorId = anchorId;
            AnchorOffset = anchorOffset;
            Fallback = fallback;
            InShip = inShip;
            Velocity = velocity.ClampMagnitude(BloodFXGibSpillLayout.MaxInheritedSpeed);
            ChunkCount = chunkCount < BloodFXGibSpillLayout.MinChunks
                ? BloodFXGibSpillLayout.MinChunks
                : chunkCount > BloodFXGibSpillLayout.MaxChunks ? BloodFXGibSpillLayout.MaxChunks : chunkCount;
            LifetimeSeconds = ClampLifetime(lifetimeSeconds);
        }

        /// <summary>The same spill with its fallback expressed in another frame (<paramref name="inShip"/>: ship-relative).</summary>
        internal BloodFXGibSpill WithFallback(BloodFXGibVec3 fallback, bool inShip)
        {
            return new BloodFXGibSpill(
                DeathId, Seed, Style, AnchorId, AnchorOffset, fallback, inShip, Velocity, ChunkCount, LifetimeSeconds);
        }

        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.GibSpill.Schema);
            writer.WriteUInt32(DeathId);
            writer.WriteUInt32(Seed);
            writer.WriteByte((byte)Style);
            writer.WriteUInt64(AnchorId);
            AnchorOffset.Write(writer);
            Fallback.Write(writer);
            writer.WriteBool(InShip);
            Velocity.Write(writer);
            writer.WriteByte((byte)ChunkCount);
            writer.WriteSingle(LifetimeSeconds);
        }

        /// <summary>
        /// Decodes a reader opened on a GibSpill payload. False on truncation, trailing bytes,
        /// deathId 0, a style other than Mouth or Burst, a chunk count outside
        /// <see cref="BloodFXGibSpillLayout.MinChunks"/>..<see cref="BloodFXGibSpillLayout.MaxChunks"/>,
        /// a lifetime outside <see cref="BloodFXGibOutcome.MinLifetimeSeconds"/>..<see cref="BloodFXGibOutcome.MaxLifetimeSeconds"/>,
        /// or any non-finite float. A velocity past the cap is clamped.
        /// </summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibSpill spill)
        {
            spill = default;
            if (!reader.TryReadUInt32(out uint deathId)
                || !reader.TryReadUInt32(out uint seed)
                || !reader.TryReadByte(out byte style)
                || !reader.TryReadUInt64(out ulong anchorId)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 anchorOffset)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 fallback)
                || !reader.TryReadBool(out bool inShip)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 velocity)
                || !reader.TryReadByte(out byte chunkCount)
                || !reader.TryReadSingle(out float lifetime)
                || !reader.IsAtEnd)
            {
                return false;
            }

            if (deathId == 0u
                || !IsStyle(style)
                || chunkCount < BloodFXGibSpillLayout.MinChunks
                || chunkCount > BloodFXGibSpillLayout.MaxChunks
                || !BloodFXGibVec3.IsFiniteValue(lifetime)
                || lifetime < BloodFXGibOutcome.MinLifetimeSeconds
                || lifetime > BloodFXGibOutcome.MaxLifetimeSeconds)
            {
                return false;
            }

            spill = new BloodFXGibSpill(
                deathId,
                seed,
                (BloodFXGibSpillStyle)style,
                anchorId,
                anchorOffset,
                fallback,
                inShip,
                velocity,
                chunkCount,
                lifetime);
            return true;
        }

        /// <summary>True for Mouth and Burst, the styles a spill can have.</summary>
        internal static bool IsStyle(int style)
        {
            return style == (int)BloodFXGibSpillStyle.Mouth || style == (int)BloodFXGibSpillStyle.Burst;
        }

        private static float ClampLifetime(float seconds)
        {
            if (float.IsNaN(seconds) || seconds < BloodFXGibOutcome.MinLifetimeSeconds)
                return BloodFXGibOutcome.MinLifetimeSeconds;
            return seconds > BloodFXGibOutcome.MaxLifetimeSeconds ? BloodFXGibOutcome.MaxLifetimeSeconds : seconds;
        }
    }
}
