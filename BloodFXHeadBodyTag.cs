using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Where a grabbable head lies, as the host saw it when it synchronised the head.</summary>
    [Flags]
    internal enum BloodFXHeadBodyPlacement : byte
    {
        None = 0,

        /// <summary><c>GrabbableObject.isInElevator</c>: the head belongs under <c>StartOfRound.elevatorTransform</c>.</summary>
        InElevator = 1,

        /// <summary><c>GrabbableObject.isInShipRoom</c>.</summary>
        InShipRoom = 2,

        /// <summary><c>GrabbableObject.isInFactory</c>.</summary>
        InFactory = 4
    }

    /// <summary>
    /// Identity, placement and pickup rule of one grabbable head. The host writes it into the head
    /// NetworkObject's synchronisation data (<c>BloodFXHeadBody.OnSynchronize</c>), which NGO
    /// sends with the object itself: at spawn, at <c>NetworkShow</c> and in a joiner's scene sync.
    /// So every peer that has the head also has its tag, and no peer can get one without the
    /// other. Plain BCL.
    ///
    /// <para>Layout: schema byte (1) | slot ushort | deathId uint | head variant byte | suitId int |
    /// flags byte (the placement bits, then <see cref="NoPickupBit"/>). 13 bytes; nothing may
    /// follow. The placement is read at synchronisation time, so a late joiner gets where the head
    /// is now, not where it spawned; the no-pickup bit is the host's choice at spawn and never
    /// changes.</para>
    /// </summary>
    internal readonly struct BloodFXHeadBodyTag
    {
        internal const byte Schema = 1;
        internal const int PayloadBytes = 13;

        private const BloodFXHeadBodyPlacement KnownPlacement =
            BloodFXHeadBodyPlacement.InElevator | BloodFXHeadBodyPlacement.InShipRoom | BloodFXHeadBodyPlacement.InFactory;

        /// <summary>The flags byte's bit for <see cref="NoPickup"/>, above the placement bits.</summary>
        private const byte NoPickupBit = 8;

        /// <summary>The dead player's <c>allPlayerScripts</c> index.</summary>
        internal readonly int Slot;

        /// <summary>The certified gib death the head belongs to; never 0.</summary>
        internal readonly uint DeathId;

        /// <summary>The host's <c>gib_head</c> variant; each peer wraps it to its own variant count.</summary>
        internal readonly int Variant;

        /// <summary>The victim's suit, dressed on material slot 0.</summary>
        internal readonly int SuitId;

        internal readonly BloodFXHeadBodyPlacement Placement;

        /// <summary>
        /// Nobody may pick the head up: no grab, no scan node, no hoarder bug, and its body counts
        /// as lost at round end.
        /// </summary>
        internal readonly bool NoPickup;

        internal BloodFXHeadBodyTag(int slot, uint deathId, int variant, int suitId, BloodFXHeadBodyPlacement placement, bool noPickup = false)
        {
            Slot = slot;
            DeathId = deathId;
            Variant = variant;
            SuitId = suitId;
            Placement = placement;
            NoPickup = noPickup;
        }

        /// <summary>Encodable: slot and variant in range, a real deathId, only known placement bits.</summary>
        internal bool IsValid =>
            Slot >= 0 && Slot <= ushort.MaxValue
            && DeathId != 0u
            && Variant >= 0 && Variant <= byte.MaxValue
            && (Placement & ~KnownPlacement) == 0;

        internal bool InElevator => (Placement & BloodFXHeadBodyPlacement.InElevator) != 0;

        internal bool InShipRoom => (Placement & BloodFXHeadBodyPlacement.InShipRoom) != 0;

        internal bool InFactory => (Placement & BloodFXHeadBodyPlacement.InFactory) != 0;

        internal BloodFXHeadBodyTag WithPlacement(BloodFXHeadBodyPlacement placement)
        {
            return new BloodFXHeadBodyTag(Slot, DeathId, Variant, SuitId, placement, NoPickup);
        }

        internal static BloodFXHeadBodyPlacement PlacementOf(bool inElevator, bool inShipRoom, bool inFactory)
        {
            BloodFXHeadBodyPlacement placement = BloodFXHeadBodyPlacement.None;
            if (inElevator)
                placement |= BloodFXHeadBodyPlacement.InElevator;
            if (inShipRoom)
                placement |= BloodFXHeadBodyPlacement.InShipRoom;
            if (inFactory)
                placement |= BloodFXHeadBodyPlacement.InFactory;
            return placement;
        }

        /// <summary>
        /// The <c>gib_head</c> prefab index this peer draws for <paramref name="variant"/>: peers with
        /// other bundles hold other variant counts, so the host's index wraps. -1 without any head.
        /// </summary>
        internal static int ResolveVariant(int variant, int localCount)
        {
            if (localCount <= 0 || variant < 0)
                return -1;

            return variant % localCount;
        }

        /// <summary>Writes the payload. Refuses (writes nothing) a tag that is not <see cref="IsValid"/>.</summary>
        internal bool Write(BloodFXWireWriter writer)
        {
            if (writer == null || !IsValid)
                return false;

            writer.Begin(Schema);
            writer.WriteUInt16((ushort)Slot);
            writer.WriteUInt32(DeathId);
            writer.WriteByte((byte)Variant);
            writer.WriteInt32(SuitId);
            writer.WriteByte((byte)((byte)Placement | (NoPickup ? NoPickupBit : 0)));
            return !writer.Overflowed;
        }

        /// <summary>
        /// Decodes <paramref name="length"/> bytes of <paramref name="buffer"/>. False on a wrong
        /// schema byte, truncation, trailing bytes, deathId 0 or an unknown flag bit.
        /// </summary>
        internal static bool TryRead(byte[] buffer, int length, out BloodFXHeadBodyTag tag)
        {
            tag = default;
            if (!BloodFXWireReader.TryOpen(buffer, length, PayloadBytes, Schema, out BloodFXWireReader reader))
                return false;

            if (!reader.TryReadUInt16(out ushort slot)
                || !reader.TryReadUInt32(out uint deathId)
                || !reader.TryReadByte(out byte variant)
                || !reader.TryReadInt32(out int suitId)
                || !reader.TryReadByte(out byte flags)
                || !reader.IsAtEnd)
            {
                return false;
            }

            var read = new BloodFXHeadBodyTag(
                slot, deathId, variant, suitId, (BloodFXHeadBodyPlacement)(flags & ~NoPickupBit), (flags & NoPickupBit) != 0);
            if (!read.IsValid)
                return false;

            tag = read;
            return true;
        }
    }
}
