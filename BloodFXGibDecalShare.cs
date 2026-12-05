using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What a gib death's world decal is, for <see cref="BloodFXGibDecalShare"/> (#1301).</summary>
    internal enum BloodFXGibDecalKind
    {
        /// <summary>The burst ring and the blast wall pass, placed when the outcome is rendered.</summary>
        Burst,

        /// <summary>A piece's first contact with a wall.</summary>
        WallSmear,

        /// <summary>A piece's first contact with a floor (chunks and recognizable pieces alike).</summary>
        FloorSpot
    }

    /// <summary>
    /// How many world decals one gib death may place: half of 'Max Wall And Floor Blood', so a single
    /// death cannot turn over the whole round's blood. The burst ring and the wall pass are placed
    /// first, when the outcome is rendered; pieces mark where they land afterwards. Wall smears may
    /// use the whole share, floor spots never its last <see cref="WallReserve"/> slots, so a death's
    /// chunk spots cannot crowd out its wall marks.
    ///
    /// <para>Unity-free and keyed by deathId only: every peer that renders an outcome keeps the same
    /// books for it. A fixed ring of <see cref="Capacity"/> recent deaths (the ledger's active
    /// outcomes); opening one more forgets the oldest, whose pieces then place nothing. Made once, so
    /// it allocates nothing per death. The bodiless death's own spray is not a gib decal and never
    /// counts here.</para>
    /// </summary>
    internal sealed class BloodFXGibDecalShare
    {
        /// <summary>Slots at the end of every share that floor spots may not take.</summary>
        internal const int WallReserve = 4;

        internal const int Capacity = BloodFXGibLedger.MaxActiveOutcomes;

        private const int KindCount = 3;

        private readonly uint[] _deaths = new uint[Capacity];
        private readonly int[] _shares = new int[Capacity];
        private readonly int[] _used = new int[Capacity];
        private readonly int[] _byKind = new int[Capacity * KindCount];
        private int _next;

        /// <summary>One death's share of a 'Max Wall And Floor Blood' of <paramref name="worldDecalCap"/>: half, rounded down.</summary>
        internal static int ShareFor(int worldDecalCap)
        {
            return worldDecalCap > 0 ? worldDecalCap / 2 : 0;
        }

        /// <summary>
        /// Starts the books for <paramref name="deathId"/> at the current cap. Opening a death that
        /// is already open changes nothing, so a repeated render never refills its share. deathId 0
        /// (no death) is never opened.
        /// </summary>
        internal void Open(uint deathId, int worldDecalCap)
        {
            if (deathId == 0u || IndexOf(deathId) >= 0)
                return;

            int slot = _next;
            _next = (_next + 1) % Capacity;
            _deaths[slot] = deathId;
            _shares[slot] = ShareFor(worldDecalCap);
            _used[slot] = 0;
            for (int kind = 0; kind < KindCount; kind++)
                _byKind[slot * KindCount + kind] = 0;
        }

        /// <summary>How many more decals of <paramref name="kind"/> the death may place now; 0 for a death not open.</summary>
        internal int Available(uint deathId, BloodFXGibDecalKind kind)
        {
            int slot = IndexOf(deathId);
            if (slot < 0)
                return 0;

            int limit = kind == BloodFXGibDecalKind.FloorSpot ? _shares[slot] - WallReserve : _shares[slot];
            return Math.Max(0, limit - _used[slot]);
        }

        /// <summary>Spends one slot of the death's share on a decal of <paramref name="kind"/>; false when it may not.</summary>
        internal bool TryTake(uint deathId, BloodFXGibDecalKind kind)
        {
            if (Available(deathId, kind) <= 0)
                return false;

            int slot = IndexOf(deathId);
            _used[slot]++;
            _byKind[slot * KindCount + (int)kind]++;
            return true;
        }

        /// <summary>The death's whole share; 0 for a death not open.</summary>
        internal int Share(uint deathId)
        {
            int slot = IndexOf(deathId);
            return slot >= 0 ? _shares[slot] : 0;
        }

        /// <summary>Decals the death has placed, every kind together.</summary>
        internal int Used(uint deathId)
        {
            int slot = IndexOf(deathId);
            return slot >= 0 ? _used[slot] : 0;
        }

        /// <summary>Decals of <paramref name="kind"/> the death has placed.</summary>
        internal int Count(uint deathId, BloodFXGibDecalKind kind)
        {
            int slot = IndexOf(deathId);
            return slot >= 0 ? _byKind[slot * KindCount + (int)kind] : 0;
        }

        internal void Clear()
        {
            Array.Clear(_deaths, 0, Capacity);
            Array.Clear(_shares, 0, Capacity);
            Array.Clear(_used, 0, Capacity);
            Array.Clear(_byKind, 0, _byKind.Length);
            _next = 0;
        }

        private int IndexOf(uint deathId)
        {
            if (deathId == 0u)
                return -1;

            for (int i = 0; i < Capacity; i++)
            {
                if (_deaths[i] == deathId)
                    return i;
            }

            return -1;
        }
    }
}
