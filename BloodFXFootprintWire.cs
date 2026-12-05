using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Which foot left a print. Owners alternate strictly, starting with the left.</summary>
    internal enum BloodFXFoot : byte
    {
        Left = 0,
        Right = 1
    }

    /// <summary>
    /// What a print's pose is local to. Every machine resolves the same transform from it: the
    /// world (identity), <c>StartOfRound.elevatorTransform</c>, or a spawned NetworkObject's physics
    /// frame.
    /// </summary>
    internal enum BloodFXFootprintParent : byte
    {
        World = 0,
        Ship = 1,
        NetworkObject = 2
    }

    /// <summary>
    /// One accepted owner contact, as the owner sends it and the host relays it (#1301). The pose is
    /// rigid-local to <see cref="Parent"/> (position and rotation only, no scale), so it means the
    /// same metres on every machine whatever the parent's scale.
    /// </summary>
    internal readonly struct BloodFXFootprintContact
    {
        /// <summary>Player slot (<c>allPlayerScripts</c> index) of the owner who stepped.</summary>
        internal readonly byte Slot;

        /// <summary>Per-owner print counter, for diagnostics.</summary>
        internal readonly uint Serial;

        internal readonly BloodFXFoot Foot;
        internal readonly BloodFXFootprintParent Parent;

        /// <summary>The parent's NetworkObjectId when <see cref="Parent"/> is NetworkObject, otherwise 0.</summary>
        internal readonly ulong NetworkObjectId;

        internal readonly float PositionX;
        internal readonly float PositionY;
        internal readonly float PositionZ;
        internal readonly float RotationX;
        internal readonly float RotationY;
        internal readonly float RotationZ;
        internal readonly float RotationW;

        /// <summary>Print strength 1..255 (255 = full); 0 is not a print and never travels.</summary>
        internal readonly byte Intensity;

        internal BloodFXFootprintContact(
            byte slot,
            uint serial,
            BloodFXFoot foot,
            BloodFXFootprintParent parent,
            ulong networkObjectId,
            float positionX,
            float positionY,
            float positionZ,
            float rotationX,
            float rotationY,
            float rotationZ,
            float rotationW,
            byte intensity)
        {
            Slot = slot;
            Serial = serial;
            Foot = foot;
            Parent = parent;
            NetworkObjectId = parent == BloodFXFootprintParent.NetworkObject ? networkObjectId : 0UL;
            PositionX = positionX;
            PositionY = positionY;
            PositionZ = positionZ;
            RotationX = rotationX;
            RotationY = rotationY;
            RotationZ = rotationZ;
            RotationW = rotationW;
            Intensity = intensity;
        }

        /// <summary>Intensity as a 0..1 fade multiplier.</summary>
        internal float IntensityFraction => Intensity / 255f;

        /// <summary>Wire form of a 0..1 intensity; anything that would round to 0 still travels as 1.</summary>
        internal static byte QuantizeIntensity(float intensity)
        {
            if (!(intensity > 0f))
                return 1;

            int scaled = (int)Math.Round(Math.Min(intensity, 1f) * 255f);
            return (byte)Math.Max(1, Math.Min(255, scaled));
        }
    }

    /// <summary>A relayed print and how old it was on the host when the snapshot was written.</summary>
    internal readonly struct BloodFXAgedFootprint
    {
        internal readonly BloodFXFootprintContact Contact;
        internal readonly float AgeSeconds;

        internal BloodFXAgedFootprint(in BloodFXFootprintContact contact, float ageSeconds)
        {
            Contact = contact;
            AgeSeconds = ageSeconds;
        }
    }

    /// <summary>One pool's metadata as a join snapshot carries it: age instead of a local clock.</summary>
    internal readonly struct BloodFXPoolRecord
    {
        internal readonly BloodFXPoolParent Parent;
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Z;
        internal readonly float Radius;
        internal readonly float AgeSeconds;

        internal BloodFXPoolRecord(BloodFXPoolParent parent, float x, float y, float z, float radius, float ageSeconds)
        {
            Parent = parent;
            X = x;
            Y = y;
            Z = z;
            Radius = radius;
            AgeSeconds = ageSeconds;
        }
    }

    /// <summary>
    /// Payload codecs for <c>Y4NGZ.BloodFX.Footprint.v1</c> and
    /// <c>Y4NGZ.BloodFX.FootprintSnapshot.v1</c> (#1301). Plain BCL, on A2's codec primitives.
    ///
    /// <para>Contact body: slot u8 | serial u32 | foot u8 (0 L, 1 R) | parent u8 (0 world, 1 ship,
    /// 2 NetworkObject) | [NetworkObjectId u64, only for parent 2] | position 3 x f32 | rotation
    /// 4 x f32 (x, y, z, w) | intensity u8 (1..255). Footprint.v1 = schema byte + one contact body
    /// (37 or 45 bytes).</para>
    ///
    /// <para>FootprintSnapshot.v1 = schema byte | pool count u8 (at most 16) | per pool: parent u8
    /// (0 world, 1 ship), position 3 x f32, radius f32, age f32 | print count u16 (at most 256) |
    /// per print: contact body, age f32. The writer keeps every pool and the newest prints that fit
    /// the kind's ceiling (with 16 pools, 141 world or ship prints, 117 NetworkObject prints).</para>
    ///
    /// <para>Decoding is strict: an unknown foot or parent, a non-finite or out-of-range float, a
    /// rotation that is not near unit length, intensity 0, a count over its bound, truncation or
    /// trailing bytes reject the whole payload.</para>
    /// </summary>
    internal static class BloodFXFootprintWire
    {
        /// <summary>Most prints a snapshot may declare: the largest "Max Footprints".</summary>
        internal const int MaxSnapshotPrints = BloodFXFootprintLedger.MaxBudget;

        /// <summary>Most pools a snapshot carries: the pool registry cap.</summary>
        internal const int MaxSnapshotPools = BloodFXPoolRegistry.Capacity;

        // Snapshot framing around the entries: schema byte, pool count u8, print count u16.
        private const int SnapshotFramingBytes = 1 + 1 + 2;

        // Per pool: parent u8, position 3 x f32, radius f32, age f32.
        private const int PoolRecordBytes = 1 + 5 * 4;

        // Per print: contact body (slot u8, serial u32, foot u8, parent u8, position 3 x f32,
        // rotation 4 x f32, intensity u8), plus a NetworkObjectId u64 for that parent, plus age f32.
        private const int PrintRecordBytes = 1 + 4 + 1 + 1 + 7 * 4 + 1 + 4;
        private const int NetworkObjectIdBytes = 8;

        /// <summary>Largest coordinate accepted (metres); every moon and interior sits well inside it.</summary>
        internal const float MaxCoordinate = 100000f;

        /// <summary>Largest age accepted: a day, far longer than any round.</summary>
        internal const float MaxAgeSeconds = 86400f;

        /// <summary>Largest pool radius accepted (metres).</summary>
        internal const float MaxPoolRadius = 10f;

        // A unit quaternion survives float round trips well inside this band.
        private const float MinRotationLengthSquared = 0.81f;
        private const float MaxRotationLengthSquared = 1.21f;

        internal static void WriteContact(BloodFXWireWriter writer, in BloodFXFootprintContact contact)
        {
            writer.Begin(BloodFXWire.Footprint.Schema);
            WriteContactBody(writer, contact);
        }

        /// <summary>Decodes a reader opened on a Footprint.v1 payload. False on any malformed field.</summary>
        internal static bool TryReadContact(ref BloodFXWireReader reader, out BloodFXFootprintContact contact)
        {
            return TryReadContactBody(ref reader, out contact) && reader.IsAtEnd;
        }

        /// <summary>
        /// Writes a snapshot within <c>BloodFXWire.FootprintSnapshot</c>'s ceiling. The lists are
        /// oldest first: every pool goes (at most <see cref="MaxSnapshotPools"/>, the newest), then the
        /// newest prints whose bytes still fit, at most <see cref="MaxSnapshotPrints"/>. Older prints
        /// are the ones a joiner would see faded or not at all, so they are left out first.
        /// </summary>
        internal static void WriteSnapshot(
            BloodFXWireWriter writer, List<BloodFXPoolRecord> pools, List<BloodFXAgedFootprint> prints)
        {
            int poolCount = Math.Min(pools.Count, MaxSnapshotPools);
            int printBudget = BloodFXWire.FootprintSnapshot.MaxPayloadBytes - SnapshotFramingBytes - poolCount * PoolRecordBytes;
            int printCount = 0;
            for (int i = prints.Count - 1; i >= 0 && printCount < MaxSnapshotPrints; i--)
            {
                int bytes = PrintBytes(prints[i].Contact.Parent);
                if (bytes > printBudget)
                    break;

                printBudget -= bytes;
                printCount++;
            }

            writer.Begin(BloodFXWire.FootprintSnapshot.Schema);
            writer.WriteByte((byte)poolCount);
            for (int i = pools.Count - poolCount; i < pools.Count; i++)
            {
                BloodFXPoolRecord pool = pools[i];
                writer.WriteByte((byte)pool.Parent);
                writer.WriteSingle(pool.X);
                writer.WriteSingle(pool.Y);
                writer.WriteSingle(pool.Z);
                writer.WriteSingle(pool.Radius);
                writer.WriteSingle(pool.AgeSeconds);
            }

            writer.WriteUInt16((ushort)printCount);
            for (int i = prints.Count - printCount; i < prints.Count; i++)
            {
                BloodFXAgedFootprint print = prints[i];
                WriteContactBody(writer, print.Contact);
                writer.WriteSingle(print.AgeSeconds);
            }
        }

        private static int PrintBytes(BloodFXFootprintParent parent)
        {
            return parent == BloodFXFootprintParent.NetworkObject ? PrintRecordBytes + NetworkObjectIdBytes : PrintRecordBytes;
        }

        /// <summary>
        /// Decodes a reader opened on a FootprintSnapshot.v1 payload into the two lists (cleared
        /// first). False, with both lists empty, on any malformed field.
        /// </summary>
        internal static bool TryReadSnapshot(
            ref BloodFXWireReader reader, List<BloodFXPoolRecord> pools, List<BloodFXAgedFootprint> prints)
        {
            pools.Clear();
            prints.Clear();

            if (ReadSnapshotEntries(ref reader, pools, prints) && reader.IsAtEnd)
                return true;

            pools.Clear();
            prints.Clear();
            return false;
        }

        private static bool ReadSnapshotEntries(
            ref BloodFXWireReader reader, List<BloodFXPoolRecord> pools, List<BloodFXAgedFootprint> prints)
        {
            if (!reader.TryReadByte(out byte poolCount) || poolCount > MaxSnapshotPools)
                return false;

            for (int i = 0; i < poolCount; i++)
            {
                if (!reader.TryReadByte(out byte parent)
                    || parent > (byte)BloodFXPoolParent.Ship
                    || !TryReadCoordinate(ref reader, out float x)
                    || !TryReadCoordinate(ref reader, out float y)
                    || !TryReadCoordinate(ref reader, out float z)
                    || !reader.TryReadSingle(out float radius)
                    || !(radius > 0f && radius <= MaxPoolRadius)
                    || !TryReadAge(ref reader, out float age))
                {
                    return false;
                }

                pools.Add(new BloodFXPoolRecord((BloodFXPoolParent)parent, x, y, z, radius, age));
            }

            if (!reader.TryReadUInt16(out ushort printCount) || printCount > MaxSnapshotPrints)
                return false;

            for (int i = 0; i < printCount; i++)
            {
                if (!TryReadContactBody(ref reader, out BloodFXFootprintContact contact)
                    || !TryReadAge(ref reader, out float age))
                {
                    return false;
                }

                prints.Add(new BloodFXAgedFootprint(contact, age));
            }

            return true;
        }

        private static void WriteContactBody(BloodFXWireWriter writer, in BloodFXFootprintContact contact)
        {
            writer.WriteByte(contact.Slot);
            writer.WriteUInt32(contact.Serial);
            writer.WriteByte((byte)contact.Foot);
            writer.WriteByte((byte)contact.Parent);
            if (contact.Parent == BloodFXFootprintParent.NetworkObject)
                writer.WriteUInt64(contact.NetworkObjectId);
            writer.WriteSingle(contact.PositionX);
            writer.WriteSingle(contact.PositionY);
            writer.WriteSingle(contact.PositionZ);
            writer.WriteSingle(contact.RotationX);
            writer.WriteSingle(contact.RotationY);
            writer.WriteSingle(contact.RotationZ);
            writer.WriteSingle(contact.RotationW);
            writer.WriteByte(contact.Intensity);
        }

        private static bool TryReadContactBody(ref BloodFXWireReader reader, out BloodFXFootprintContact contact)
        {
            contact = default;

            if (!reader.TryReadByte(out byte slot)
                || !reader.TryReadUInt32(out uint serial)
                || !reader.TryReadByte(out byte foot)
                || foot > (byte)BloodFXFoot.Right
                || !reader.TryReadByte(out byte parent)
                || parent > (byte)BloodFXFootprintParent.NetworkObject)
            {
                return false;
            }

            ulong networkObjectId = 0UL;
            if (parent == (byte)BloodFXFootprintParent.NetworkObject && !reader.TryReadUInt64(out networkObjectId))
                return false;

            if (!TryReadCoordinate(ref reader, out float x)
                || !TryReadCoordinate(ref reader, out float y)
                || !TryReadCoordinate(ref reader, out float z)
                || !reader.TryReadSingle(out float qx)
                || !reader.TryReadSingle(out float qy)
                || !reader.TryReadSingle(out float qz)
                || !reader.TryReadSingle(out float qw)
                || !reader.TryReadByte(out byte intensity)
                || intensity == 0)
            {
                return false;
            }

            float lengthSquared = qx * qx + qy * qy + qz * qz + qw * qw;
            if (!(lengthSquared >= MinRotationLengthSquared && lengthSquared <= MaxRotationLengthSquared))
                return false;

            contact = new BloodFXFootprintContact(
                slot, serial, (BloodFXFoot)foot, (BloodFXFootprintParent)parent, networkObjectId,
                x, y, z, qx, qy, qz, qw, intensity);
            return true;
        }

        private static bool TryReadCoordinate(ref BloodFXWireReader reader, out float value)
        {
            return reader.TryReadSingle(out value) && value >= -MaxCoordinate && value <= MaxCoordinate;
        }

        private static bool TryReadAge(ref BloodFXWireReader reader, out float value)
        {
            return reader.TryReadSingle(out value) && value >= 0f && value <= MaxAgeSeconds;
        }
    }
}
