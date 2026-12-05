namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The gib deaths this machine has already shown (#1301), by deathId. Plain BCL.
    ///
    /// <para>A bounded set: the newest <see cref="Capacity"/> ids, the oldest forgotten first.
    /// Outcomes and join snapshots both pass through it, so an outcome that arrives twice, or a
    /// snapshot entry for a death this machine already burst, spawns nothing. deathIds restart
    /// with every host session, so the set is cleared on every round clear, disconnect included.</para>
    /// </summary>
    internal sealed class BloodFXGibDedupe
    {
        /// <summary>Four times the active outcomes a host keeps for snapshots.</summary>
        internal const int Capacity = BloodFXGibLedger.MaxActiveOutcomes * 4;

        private readonly uint[] _ids = new uint[Capacity];
        private int _next;
        private int _count;

        internal int Count => _count;

        internal bool Contains(uint deathId)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_ids[i] == deathId)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Records <paramref name="deathId"/>. False when it was already recorded, or for 0 (never a
        /// valid deathId): the caller must not show it again.
        /// </summary>
        internal bool TryAdd(uint deathId)
        {
            if (deathId == 0u || Contains(deathId))
                return false;

            _ids[_next] = deathId;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity)
                _count++;
            return true;
        }

        internal void Clear()
        {
            _next = 0;
            _count = 0;
        }
    }
}
