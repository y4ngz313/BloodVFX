using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What the host may do with a certified gib death's head.</summary>
    internal enum BloodFXHeadBodyAdmission
    {
        /// <summary>Spawn a head; the slot has none.</summary>
        Spawn,

        /// <summary>Spawn a head after despawning the slot's older one (a later death of the same player).</summary>
        Replace,

        /// <summary>This deathId already had its head; nothing spawns.</summary>
        DuplicateDeath,

        /// <summary>A negative slot or deathId 0; nothing spawns.</summary>
        Invalid
    }

    /// <summary>The host lifecycle points that decide whether heads stay.</summary>
    internal enum BloodFXHeadBodyEvent
    {
        /// <summary>
        /// BloodFXNet.RoundCleared (ShipHasLeft, ReviveDeadPlayers, Disconnect). It runs at
        /// ShipHasLeft, 2 s before StartOfRound.GetBodiesInShip counts the insured bodies, so heads
        /// stay: they have to be there for the tally.
        /// </summary>
        RoundCleared,

        /// <summary>StartOfRound.ReviveDeadPlayers: every slot is alive, every head goes.</summary>
        AllRevived,

        /// <summary>RoundManager.DespawnPropsAtEndOfRound, after the tally: every head goes.</summary>
        RoundEnded
    }

    /// <summary>
    /// The host's record of live grabbable heads (#1301): at most one per player slot, exactly one
    /// per certified deathId for the session, and which lifecycle points remove them. Plain BCL;
    /// <typeparamref name="THead"/> is the head object on the Unity side and any reference type in
    /// the regression suite.
    ///
    /// <para>Collecting methods remove what they hand back: the caller despawns those heads. A head
    /// that went away by itself (vanilla's end-of-round despawn, scene teardown) is dropped through
    /// <see cref="Forget"/>.</para>
    /// </summary>
    internal sealed class BloodFXHeadBodyLedger<THead> where THead : class
    {
        private readonly List<Entry> _live = new List<Entry>(8);
        private readonly HashSet<uint> _admitted = new HashSet<uint>();

        internal int Count => _live.Count;

        internal THead HeadAt(int index) => _live[index].Head;

        internal int SlotAt(int index) => _live[index].Slot;

        internal uint DeathIdAt(int index) => _live[index].DeathId;

        /// <summary>
        /// Decides a certified death's head and marks its deathId used, so a repeat is refused even
        /// after the head is gone. On <see cref="BloodFXHeadBodyAdmission.Replace"/>,
        /// <paramref name="replaced"/> is the slot's older head, already removed from the ledger.
        /// </summary>
        internal BloodFXHeadBodyAdmission Admit(int slot, uint deathId, out THead replaced)
        {
            replaced = null;
            if (slot < 0 || deathId == 0u)
                return BloodFXHeadBodyAdmission.Invalid;

            if (!_admitted.Add(deathId))
                return BloodFXHeadBodyAdmission.DuplicateDeath;

            int index = IndexOfSlot(slot);
            if (index < 0)
                return BloodFXHeadBodyAdmission.Spawn;

            replaced = _live[index].Head;
            _live.RemoveAt(index);
            return BloodFXHeadBodyAdmission.Replace;
        }

        /// <summary>Records the head spawned for an admitted death.</summary>
        internal void Add(int slot, uint deathId, THead head)
        {
            if (head == null || slot < 0 || deathId == 0u)
                return;

            int index = IndexOfSlot(slot);
            if (index >= 0)
                _live.RemoveAt(index);

            _live.Add(new Entry(slot, deathId, head));
        }

        /// <summary>Drops a head that went away by itself. True when it was recorded.</summary>
        internal bool Forget(THead head)
        {
            for (int i = 0; i < _live.Count; i++)
            {
                if (ReferenceEquals(_live[i].Head, head))
                {
                    _live.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        /// <summary>The slot's head (revive of that player, or that player left). Removed.</summary>
        internal void CollectSlot(int slot, List<THead> into)
        {
            int index = IndexOfSlot(slot);
            if (index < 0)
                return;

            into.Add(_live[index].Head);
            _live.RemoveAt(index);
        }

        /// <summary>Heads whose slot <paramref name="slotIsDead"/> no longer reports dead (a mod's individual revive). Removed.</summary>
        internal void CollectRevived(Predicate<int> slotIsDead, List<THead> into)
        {
            for (int i = _live.Count - 1; i >= 0; i--)
            {
                if (slotIsDead(_live[i].Slot))
                    continue;

                into.Add(_live[i].Head);
                _live.RemoveAt(i);
            }
        }

        /// <summary>Hands back the heads <paramref name="lifecycle"/> removes. Removed.</summary>
        internal void Apply(BloodFXHeadBodyEvent lifecycle, List<THead> into)
        {
            switch (lifecycle)
            {
                case BloodFXHeadBodyEvent.AllRevived:
                case BloodFXHeadBodyEvent.RoundEnded:
                    for (int i = 0; i < _live.Count; i++)
                        into.Add(_live[i].Head);
                    _live.Clear();
                    return;

                default:
                    return;
            }
        }

        /// <summary>The session ended: forget every head and every used deathId. NGO destroys the objects.</summary>
        internal void Clear()
        {
            _live.Clear();
            _admitted.Clear();
        }

        private int IndexOfSlot(int slot)
        {
            for (int i = 0; i < _live.Count; i++)
            {
                if (_live[i].Slot == slot)
                    return i;
            }

            return -1;
        }

        private readonly struct Entry
        {
            internal readonly int Slot;
            internal readonly uint DeathId;
            internal readonly THead Head;

            internal Entry(int slot, uint deathId, THead head)
            {
                Slot = slot;
                DeathId = deathId;
                Head = head;
            }
        }
    }
}
