using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// What a peer sees of one slot right now, for its impact tear queue (#1571 Track B). Plain BCL.
    /// </summary>
    internal readonly struct BloodFXGibTearSlotView
    {
        /// <summary>The slot's player is dead on this peer.</summary>
        internal readonly bool Dead;

        /// <summary>The instance id of the slot's <c>deadBody</c> on this peer; 0 when it has none.</summary>
        internal readonly int BodyId;

        /// <summary>That body ran <c>DeadBodyInfo.Start</c> for this slot.</summary>
        internal readonly bool Ready;

        internal BloodFXGibTearSlotView(bool dead, int bodyId, bool ready)
        {
            Dead = dead;
            BodyId = bodyId;
            Ready = ready;
        }
    }

    /// <summary>
    /// A peer's impact tears waiting for the victim's ragdoll (#1571 Track B). Plain BCL.
    ///
    /// <para>A tear can arrive before this peer's ragdoll ran <c>DeadBodyInfo.Start</c>. A tick
    /// drains the queue: tears whose corpse is ready are handed out in the host's order (deathId,
    /// then <see cref="BloodFXGibTear.Sequence"/>), one still waiting after
    /// <see cref="MaxWaitSeconds"/> is given up. Each (deathId, limb) is handed out at most once,
    /// and a tear of an older death than one the slot already showed or waits on is refused.</para>
    ///
    /// <para><b>One corpse per tear.</b> Instance ids differ per peer, so each tear binds to this
    /// peer's own corpse: the slot's <c>deadBody</c> when the slot is dead as the tear arrives,
    /// else the first corpse the slot gets after it (never the stale one it still names). The tear
    /// is void, never handed out, when the slot's <c>deadBody</c> becomes another corpse or goes,
    /// or the slot is alive again after it was seen dead (a revive by another mod; vanilla's
    /// ReviveDeadPlayers clears the queue). <see cref="DropSlot"/> voids a slot whose player left
    /// or that went to a joiner.</para>
    /// </summary>
    internal sealed class BloodFXGibTearQueue
    {
        /// <summary>How long a tear waits for its body before it is given up.</summary>
        internal const double MaxWaitSeconds = 5.0;

        // (deathId, limb) pairs already handed out, newest last: every limb of the deaths a lobby
        // can have in flight.
        private const int SeenCapacity = 64;

        // The newest deathId handed out per slot, so an older death's tear is refused.
        private const int SlotCapacity = 16;

        private readonly List<Pending> _pending = new List<Pending>(4);
        private readonly ulong[] _seen = new ulong[SeenCapacity];
        private readonly SlotDeath[] _slots = new SlotDeath[SlotCapacity];
        private int _seenCount;
        private int _seenNext;
        private int _slotCount;
        private int _slotNext;

        internal int Count => _pending.Count;

        /// <summary>
        /// Queues <paramref name="tear"/> at <paramref name="now"/> (seconds), in the host's order,
        /// bound to the corpse <paramref name="view"/> shows for its slot (see the class remarks).
        /// False when the limb of that death is already pending or handed out, or the slot already
        /// showed or waits on a newer death. A newer death of a slot drops the slot's older pending tears.
        /// </summary>
        internal bool Enqueue(in BloodFXGibTear tear, double now, in BloodFXGibTearSlotView view)
        {
            if (WasSeen(Key(tear.DeathId, tear.Limb)) || tear.DeathId < NewestShown(tear.Slot))
                return false;

            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                BloodFXGibTear pending = _pending[i].Tear;
                if (pending.Slot != tear.Slot)
                    continue;
                if (pending.DeathId > tear.DeathId)
                    return false;
                if (pending.DeathId == tear.DeathId && pending.Limb == tear.Limb)
                    return false;
                if (pending.DeathId < tear.DeathId)
                    _pending.RemoveAt(i);
            }

            int at = _pending.Count;
            while (at > 0 && Before(tear, _pending[at - 1].Tear))
                at--;

            _pending.Insert(at, Pending.Arrived(tear, now, view));
            return true;
        }

        /// <summary>
        /// Clears the three lists, then, in the host's order, moves every tear whose own corpse is
        /// the slot's ready <c>deadBody</c> (<paramref name="viewOf"/>) into <paramref name="ready"/>,
        /// every tear whose corpse is gone (another corpse, none, or the slot alive again) into
        /// <paramref name="voided"/>, and every other tear that has waited <see cref="MaxWaitSeconds"/>
        /// or more into <paramref name="expired"/>. The rest keep waiting.
        /// </summary>
        internal void Drain(
            double now,
            Func<int, BloodFXGibTearSlotView> viewOf,
            List<BloodFXGibTear> ready,
            List<BloodFXGibTear> expired,
            List<BloodFXGibTear> voided)
        {
            ready.Clear();
            expired.Clear();
            voided.Clear();
            int kept = 0;
            for (int i = 0; i < _pending.Count; i++)
            {
                Pending entry = _pending[i];
                switch (entry.Observe(viewOf(entry.Tear.Slot), out Pending next))
                {
                    case Fate.Ready:
                        ready.Add(entry.Tear);
                        MarkShown(entry.Tear);
                        break;

                    case Fate.Void:
                        voided.Add(entry.Tear);
                        MarkShown(entry.Tear);
                        break;

                    default:
                        if (now - next.Since >= MaxWaitSeconds)
                        {
                            expired.Add(next.Tear);
                            MarkShown(next.Tear);
                        }
                        else
                        {
                            _pending[kept++] = next;
                        }

                        break;
                }
            }

            _pending.RemoveRange(kept, _pending.Count - kept);
        }

        /// <summary>
        /// Voids every tear waiting for <paramref name="slot"/> (its player left, or the slot went
        /// to a joiner): each counts as handed out, so a late copy is refused. Returns how many went.
        /// </summary>
        internal int DropSlot(int slot)
        {
            int dropped = 0;
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Tear.Slot != slot)
                    continue;

                MarkShown(_pending[i].Tear);
                _pending.RemoveAt(i);
                dropped++;
            }

            return dropped;
        }

        internal void Clear()
        {
            _pending.Clear();
            _seenCount = 0;
            _seenNext = 0;
            _slotCount = 0;
            _slotNext = 0;
        }

        // Host order: deathId, then sequence.
        private static bool Before(in BloodFXGibTear a, in BloodFXGibTear b)
        {
            return a.DeathId < b.DeathId || (a.DeathId == b.DeathId && a.Sequence < b.Sequence);
        }

        private static ulong Key(uint deathId, BloodFXGibPartialLimb limb)
        {
            return ((ulong)deathId << 8) | (byte)limb;
        }

        private void MarkShown(in BloodFXGibTear tear)
        {
            _seen[_seenNext] = Key(tear.DeathId, tear.Limb);
            _seenNext = (_seenNext + 1) % SeenCapacity;
            if (_seenCount < SeenCapacity)
                _seenCount++;

            for (int i = 0; i < _slotCount; i++)
            {
                if (_slots[i].Slot == tear.Slot)
                {
                    if (tear.DeathId > _slots[i].DeathId)
                        _slots[i] = new SlotDeath(tear.Slot, tear.DeathId);
                    return;
                }
            }

            _slots[_slotNext] = new SlotDeath(tear.Slot, tear.DeathId);
            _slotNext = (_slotNext + 1) % SlotCapacity;
            if (_slotCount < SlotCapacity)
                _slotCount++;
        }

        private bool WasSeen(ulong key)
        {
            for (int i = 0; i < _seenCount; i++)
            {
                if (_seen[i] == key)
                    return true;
            }

            return false;
        }

        private uint NewestShown(int slot)
        {
            for (int i = 0; i < _slotCount; i++)
            {
                if (_slots[i].Slot == slot)
                    return _slots[i].DeathId;
            }

            return 0u;
        }

        private enum Fate
        {
            Wait = 0,
            Ready = 1,
            Void = 2
        }

        private readonly struct Pending
        {
            internal readonly BloodFXGibTear Tear;
            internal readonly double Since;

            // This peer's corpse the tear tears; 0 until the slot has one.
            internal readonly int BodyId;

            // The stale corpse a slot alive at arrival still names: never this tear's.
            internal readonly int StaleBodyId;

            // The slot was dead here since the tear arrived: alive again means revived.
            internal readonly bool SawDead;

            private Pending(in BloodFXGibTear tear, double since, int bodyId, int staleBodyId, bool sawDead)
            {
                Tear = tear;
                Since = since;
                BodyId = bodyId;
                StaleBodyId = staleBodyId;
                SawDead = sawDead;
            }

            internal static Pending Arrived(in BloodFXGibTear tear, double now, in BloodFXGibTearSlotView view)
            {
                return view.Dead
                    ? new Pending(tear, now, view.BodyId, 0, true)
                    : new Pending(tear, now, 0, view.BodyId, false);
            }

            // Binds the tear to the slot's first new corpse and says what becomes of it.
            internal Fate Observe(in BloodFXGibTearSlotView view, out Pending next)
            {
                next = this;
                if (!view.Dead)
                    return SawDead ? Fate.Void : Fate.Wait;

                int bodyId = BodyId;
                if (bodyId == 0 && view.BodyId != 0 && view.BodyId != StaleBodyId)
                    bodyId = view.BodyId;

                next = new Pending(Tear, Since, bodyId, StaleBodyId, true);
                if (bodyId == 0)
                    return Fate.Wait;
                if (view.BodyId != bodyId)
                    return Fate.Void;

                return view.Ready ? Fate.Ready : Fate.Wait;
            }
        }

        private readonly struct SlotDeath
        {
            internal readonly int Slot;
            internal readonly uint DeathId;

            internal SlotDeath(int slot, uint deathId)
            {
                Slot = slot;
                DeathId = deathId;
            }
        }
    }
}
