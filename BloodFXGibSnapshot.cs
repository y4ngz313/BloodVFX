namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The live gib pieces a host hands a joiner, wire kind <c>Y4NGZ.BloodFX.GibSnapshot.v1</c>
    /// (#1301). Plain BCL; one reusable instance per direction, so neither building nor reading a
    /// snapshot allocates.
    ///
    /// <para>Each entry is one active outcome that has not cosmetically expired: its deathId (the
    /// joiner records it so a later duplicate shows nothing), the suit, the seconds its pieces have
    /// left, and the host's current pose of every piece. The joiner places them at rest and plays
    /// no burst. Nothing else needs replaying: vanilla never tells a joiner about corpses, and the
    /// server never spawned a grabbable body for a gibbed death.</para>
    ///
    /// <para>Layout: schema byte (1) | entry count byte (at most <see cref="MaxEntries"/>) | per
    /// entry: deathId uint (never 0) | suit id int | remaining float seconds | piece count byte (at
    /// most <see cref="MaxPiecesPerEntry"/>) | per piece: category byte | variant byte | shipLocal
    /// bool | position 3 floats | rotation quaternion x, y, z, w floats. A shipLocal pose is
    /// relative to <c>StartOfRound.elevatorTransform</c>. At most <see cref="MaxPayloadBytes"/>
    /// bytes, past one packet, so it travels fragmented.</para>
    /// </summary>
    internal sealed class BloodFXGibSnapshot
    {
        internal const int MaxEntries = BloodFXGibLedger.MaxActiveOutcomes;
        internal const int MaxPiecesPerEntry = BloodFXGibLayout.MaxPieces;

        internal const int HeaderBytes = 2;
        internal const int EntryHeaderBytes = 13;
        internal const int PieceBytes = 31;
        internal const int MaxPayloadBytes = HeaderBytes + MaxEntries * (EntryHeaderBytes + MaxPiecesPerEntry * PieceBytes);

        // A quaternion this short is not a rotation.
        private const float MinRotationLengthSquared = 0.01f;

        private readonly Entry[] _entries = new Entry[MaxEntries];
        private int _count;

        internal BloodFXGibSnapshot()
        {
            for (int i = 0; i < _entries.Length; i++)
                _entries[i] = new Entry();
        }

        internal int Count => _count;

        internal Entry this[int index] => _entries[index];

        internal void Clear()
        {
            _count = 0;
        }

        /// <summary>Appends an entry with no pieces yet. Null when the snapshot is full.</summary>
        internal Entry TryAdd(uint deathId, int suitId, float remainingSeconds)
        {
            if (_count >= MaxEntries)
                return null;

            Entry entry = _entries[_count++];
            entry.Reset(deathId, suitId, remainingSeconds);
            return entry;
        }

        /// <summary>Drops entries without pieces (their outcome has nothing left to show), keeping order.</summary>
        internal void RemoveEmpty()
        {
            int kept = 0;
            for (int i = 0; i < _count; i++)
            {
                Entry entry = _entries[i];
                if (entry.PieceCount == 0)
                    continue;

                // Swap, never copy: every Entry instance stays owned by this snapshot.
                _entries[i] = _entries[kept];
                _entries[kept] = entry;
                kept++;
            }

            _count = kept;
        }

        internal void Write(BloodFXWireWriter writer)
        {
            writer.Begin(BloodFXWire.GibSnapshot.Schema);
            writer.WriteByte((byte)_count);
            for (int i = 0; i < _count; i++)
            {
                Entry entry = _entries[i];
                writer.WriteUInt32(entry.DeathId);
                writer.WriteInt32(entry.SuitId);
                writer.WriteSingle(entry.RemainingSeconds);
                writer.WriteByte((byte)entry.PieceCount);
                for (int p = 0; p < entry.PieceCount; p++)
                    entry.PieceAt(p).Write(writer);
            }
        }

        /// <summary>
        /// Replaces this snapshot with the one <paramref name="reader"/> holds. False (and empty)
        /// on truncation, trailing bytes, a count past its bound, deathId 0, a remaining time
        /// outside (0, <see cref="BloodFXGibOutcome.MaxLifetimeSeconds"/>], an unknown category, a
        /// non-finite float, or a degenerate rotation.
        /// </summary>
        internal bool TryRead(ref BloodFXWireReader reader)
        {
            _count = 0;
            if (!reader.TryReadByte(out byte entries) || entries > MaxEntries)
                return false;

            for (int i = 0; i < entries; i++)
            {
                if (!reader.TryReadUInt32(out uint deathId)
                    || !reader.TryReadInt32(out int suitId)
                    || !reader.TryReadSingle(out float remaining)
                    || !reader.TryReadByte(out byte pieces))
                {
                    return Fail();
                }

                if (deathId == 0u
                    || !BloodFXGibVec3.IsFiniteValue(remaining)
                    || remaining <= 0f
                    || remaining > BloodFXGibOutcome.MaxLifetimeSeconds
                    || pieces > MaxPiecesPerEntry)
                {
                    return Fail();
                }

                Entry entry = TryAdd(deathId, suitId, remaining);
                for (int p = 0; p < pieces; p++)
                {
                    if (!Piece.TryRead(ref reader, out Piece piece))
                        return Fail();
                    entry.TryAddPiece(piece);
                }
            }

            return reader.IsAtEnd || Fail();
        }

        private bool Fail()
        {
            _count = 0;
            return false;
        }

        /// <summary>One outcome in a snapshot. Owned and reused by its snapshot.</summary>
        internal sealed class Entry
        {
            private readonly Piece[] _pieces = new Piece[MaxPiecesPerEntry];

            internal uint DeathId { get; private set; }
            internal int SuitId { get; private set; }
            internal float RemainingSeconds { get; private set; }
            internal int PieceCount { get; private set; }

            internal Piece PieceAt(int index) => _pieces[index];

            /// <summary>False when the entry already holds <see cref="MaxPiecesPerEntry"/> pieces.</summary>
            internal bool TryAddPiece(in Piece piece)
            {
                if (PieceCount >= MaxPiecesPerEntry)
                    return false;

                _pieces[PieceCount++] = piece;
                return true;
            }

            internal void Reset(uint deathId, int suitId, float remainingSeconds)
            {
                DeathId = deathId;
                SuitId = suitId;
                RemainingSeconds = remainingSeconds;
                PieceCount = 0;
            }
        }

        /// <summary>One piece's pose on the host.</summary>
        internal readonly struct Piece
        {
            internal readonly BloodFXGibCategory Category;
            internal readonly byte Variant;

            /// <summary>The piece rides the ship: the pose is relative to <c>StartOfRound.elevatorTransform</c>.</summary>
            internal readonly bool ShipLocal;

            internal readonly BloodFXGibVec3 Position;
            internal readonly float RotationX;
            internal readonly float RotationY;
            internal readonly float RotationZ;
            internal readonly float RotationW;

            internal Piece(
                BloodFXGibCategory category,
                byte variant,
                bool shipLocal,
                BloodFXGibVec3 position,
                float rotationX,
                float rotationY,
                float rotationZ,
                float rotationW)
            {
                Category = category;
                Variant = variant;
                ShipLocal = shipLocal;
                Position = position;
                RotationX = rotationX;
                RotationY = rotationY;
                RotationZ = rotationZ;
                RotationW = rotationW;
            }

            internal void Write(BloodFXWireWriter writer)
            {
                writer.WriteByte((byte)Category);
                writer.WriteByte(Variant);
                writer.WriteBool(ShipLocal);
                Position.Write(writer);
                writer.WriteSingle(RotationX);
                writer.WriteSingle(RotationY);
                writer.WriteSingle(RotationZ);
                writer.WriteSingle(RotationW);
            }

            internal static bool TryRead(ref BloodFXWireReader reader, out Piece piece)
            {
                piece = default;
                if (!reader.TryReadByte(out byte category)
                    || !reader.TryReadByte(out byte variant)
                    || !reader.TryReadBool(out bool shipLocal)
                    || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 position)
                    || !reader.TryReadSingle(out float x)
                    || !reader.TryReadSingle(out float y)
                    || !reader.TryReadSingle(out float z)
                    || !reader.TryReadSingle(out float w))
                {
                    return false;
                }

                if (category >= BloodFXGibLayout.CategoryCount
                    || !new BloodFXGibVec3(x, y, z).IsFinite
                    || !BloodFXGibVec3.IsFiniteValue(w)
                    || x * x + y * y + z * z + w * w < MinRotationLengthSquared)
                {
                    return false;
                }

                piece = new Piece((BloodFXGibCategory)category, variant, shipLocal, position, x, y, z, w);
                return true;
            }
        }
    }
}
