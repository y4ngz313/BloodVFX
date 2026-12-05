using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The host's late-join records of published GibPartial messages (#1414 D-g). Plain BCL.
    ///
    /// <para>At most one record per slot: a newer death of the slot replaces the older one, so the
    /// store never holds more records than there are slots. On a joiner's ClientReady the host
    /// resends each record whose kind the joiner announced, marked <see cref="BloodFXGibPartialMessage.Replay"/>,
    /// so the joiner hides the limbs on the ragdoll it spawns and shows no piece or blood.
    /// Records drop on round clear, session reset, and when the slot is alive again.</para>
    /// </summary>
    internal sealed class BloodFXGibPartialRecords
    {
        private readonly List<BloodFXGibPartialMessage> _records = new List<BloodFXGibPartialMessage>(8);

        internal int Count => _records.Count;

        /// <summary>Records <paramref name="message"/> for its slot, replacing the slot's older record.</summary>
        internal void Put(in BloodFXGibPartialMessage message)
        {
            int index = IndexOfSlot(message.Slot);
            if (index >= 0)
                _records[index] = message;
            else
                _records.Add(message);
        }

        /// <summary>The slot's record, if any.</summary>
        internal bool TryGet(int slot, out BloodFXGibPartialMessage message)
        {
            int index = IndexOfSlot(slot);
            message = index >= 0 ? _records[index] : default;
            return index >= 0;
        }

        /// <summary>Drops the slot's record (the player is alive again). True when one was there.</summary>
        internal bool RemoveSlot(int slot)
        {
            int index = IndexOfSlot(slot);
            if (index < 0)
                return false;

            _records.RemoveAt(index);
            return true;
        }

        /// <summary>
        /// Keeps only the limbs in <paramref name="keep"/> on the slot's record of death
        /// <paramref name="deathId"/> (a host dog tear cancelled part-way: the record shrinks to
        /// the tears that happened). A record left with no limb is dropped, since a joiner would
        /// have nothing to hide. A record of another death is untouched. True when the record changed.
        /// </summary>
        internal bool ShrinkLimbs(int slot, uint deathId, BloodFXGibPartialLimb keep)
        {
            int index = IndexOfSlot(slot);
            if (index < 0 || _records[index].DeathId != deathId)
                return false;

            BloodFXGibPartialMessage record = _records[index];
            BloodFXGibPartialLimb limbs = record.Limbs & keep;
            if (limbs == record.Limbs)
                return false;

            if (limbs == BloodFXGibPartialLimb.None)
                _records.RemoveAt(index);
            else
                _records[index] = record.WithLimbs(limbs);
            return true;
        }

        /// <summary>
        /// Appends to <paramref name="into"/> every record whose kind bit
        /// (<see cref="BloodFXGibKinds.Bit"/>) is in <paramref name="peerKindMask"/>, each marked
        /// Replay. The records themselves are unchanged.
        /// </summary>
        internal void CollectForJoin(byte peerKindMask, List<BloodFXGibPartialMessage> into)
        {
            if (into == null)
                throw new ArgumentNullException(nameof(into));

            for (int i = 0; i < _records.Count; i++)
            {
                BloodFXGibPartialMessage record = _records[i];
                if ((BloodFXGibKinds.Bit(record.Kind) & peerKindMask) != 0)
                    into.Add(record.WithReplay());
            }
        }

        internal void Clear()
        {
            _records.Clear();
        }

        private int IndexOfSlot(int slot)
        {
            for (int i = 0; i < _records.Count; i++)
            {
                if (_records[i].Slot == slot)
                    return i;
            }

            return -1;
        }
    }

    /// <summary>
    /// A peer's GibPartial messages waiting for the victim's ragdoll (#1414 D-h). Plain BCL.
    ///
    /// <para>The message can arrive before the ragdoll exists (vanilla spawns it from its own
    /// ClientRpc) or before <c>DeadBodyInfo.Start</c> ran. A tick drains it: a message whose body
    /// is ready is handed out once, one still waiting after <see cref="MaxWaitSeconds"/> is given
    /// up. Each death is handed out at most once, whether it arrived again live or as a replay.</para>
    ///
    /// <para>The queue also keeps each slot's death count on this machine (<see cref="NoteDeath"/>),
    /// and every message waits under the count it was queued at. A live message waits under its
    /// own death's count, and the count moves on before the slot's next corpse exists here, so a
    /// live message whose slot's count moved on belongs to a death the player is no longer in: the
    /// tick drops it unapplied, so it never lands on the slot's next corpse. A replay keeps
    /// waiting: a joiner's view of an earlier death can lag behind the host's.</para>
    ///
    /// <para>A Split replay hides nothing (<see cref="BloodFXGibPartialApply.Decide"/>), so it
    /// neither stands for its slot's death nor gives way to it: the slot's other message waits
    /// beside it, such as the Tear replay of the limbs impacts tore off the split corpse (#1571),
    /// whichever deathId is higher.</para>
    /// </summary>
    internal sealed class BloodFXGibPartialQueue
    {
        /// <summary>How long a message waits for its body before it is given up.</summary>
        internal const double MaxWaitSeconds = 10.0;

        // Deaths already handed out (ready or expired), newest last; enough to cover the deaths a
        // lobby can have in flight, so a late duplicate never applies twice.
        private const int SeenCapacity = 64;

        private readonly List<BloodFXGibPartialPending> _pending = new List<BloodFXGibPartialPending>(4);
        private int[] _deaths = new int[4];
        private readonly uint[] _seen = new uint[SeenCapacity];
        private int _seenCount;
        private int _seenNext;

        internal int Count => _pending.Count;

        /// <summary>
        /// Queues <paramref name="message"/> at <paramref name="now"/> (seconds), under its slot's
        /// current death count. False when the death is already pending or was already handed out,
        /// or when the slot waits on a newer death. A newer death of a slot replaces the slot's older
        /// pending one; a Split replay neither replaces nor is replaced.
        /// </summary>
        internal bool Enqueue(in BloodFXGibPartialMessage message, double now)
        {
            if (WasSeen(message.DeathId))
                return false;

            var entry = new BloodFXGibPartialPending(message, now, CurrentDeath(message.Slot));
            bool hidesNothing = IsSplitReplay(message);
            for (int i = 0; i < _pending.Count; i++)
            {
                BloodFXGibPartialMessage pending = _pending[i].Message;
                if (pending.DeathId == message.DeathId)
                    return false;
                if (pending.Slot != message.Slot || hidesNothing || IsSplitReplay(pending))
                    continue;
                if (message.DeathId < pending.DeathId)
                    return false;

                _pending[i] = entry;
                return true;
            }

            _pending.Add(entry);
            return true;
        }

        /// <summary>
        /// <paramref name="slot"/> died once more on this machine, counted before this machine's
        /// corpse of that death exists: the owner in <c>KillPlayer</c>'s prefix, every other machine
        /// in <c>KillPlayerClientRpc</c>'s execute stage. A death's live message is queued after that
        /// count and before the slot's next one: the host publishes it in the call that certifies
        /// it, while the slot is still dead in that death, so a revive and the next kill RPC the
        /// host sends follow it on the one reliable ordered stream
        /// (<c>BloodFXHeadBurstPlan.MessageWaitSeconds</c>). So a live message waits under its own
        /// death's count. The count is never reset: only order is compared.
        /// </summary>
        internal void NoteDeath(int slot)
        {
            if (slot < 0)
                return;
            if (slot >= _deaths.Length)
                Array.Resize(ref _deaths, Math.Max(slot + 1, _deaths.Length * 2));

            _deaths[slot]++;
        }

        /// <summary>How many deaths of <paramref name="slot"/> this machine has seen (<see cref="NoteDeath"/>).</summary>
        internal int CurrentDeath(int slot)
        {
            return slot >= 0 && slot < _deaths.Length ? _deaths[slot] : 0;
        }

        /// <summary>Whether a live (not Replay) message of <paramref name="slot"/>'s current death waits for its body.</summary>
        internal bool HasLivePending(int slot)
        {
            int death = CurrentDeath(slot);
            for (int i = 0; i < _pending.Count; i++)
            {
                BloodFXGibPartialPending entry = _pending[i];
                if (entry.Message.Slot == slot && !entry.Message.Replay && entry.Death == death)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Clears <paramref name="ready"/> and <paramref name="expired"/>, then, in arrival order,
        /// drops every live message whose slot has died again since it was queued, moves every other
        /// message whose slot's body is ready into <paramref name="ready"/> and every other message
        /// that has waited <see cref="MaxWaitSeconds"/> or more into <paramref name="expired"/>, with
        /// the count it waited under. The rest keep waiting. A dropped, ready or expired death is
        /// never handed out later. Returns how many were dropped.
        /// </summary>
        internal int Drain(
            double now,
            Func<int, bool> bodyReady,
            List<BloodFXGibPartialMessage> ready,
            List<BloodFXGibPartialPending> expired)
        {
            ready.Clear();
            expired.Clear();
            int kept = 0;
            int dropped = 0;
            for (int i = 0; i < _pending.Count; i++)
            {
                BloodFXGibPartialPending entry = _pending[i];
                int slot = entry.Message.Slot;
                if (!entry.Message.Replay && entry.Death < CurrentDeath(slot))
                {
                    dropped++;
                    MarkSeen(entry.Message.DeathId);
                }
                else if (bodyReady(slot))
                {
                    ready.Add(entry.Message);
                    MarkSeen(entry.Message.DeathId);
                }
                else if (now - entry.Since >= MaxWaitSeconds)
                {
                    expired.Add(entry);
                    MarkSeen(entry.Message.DeathId);
                }
                else
                {
                    _pending[kept++] = entry;
                }
            }

            _pending.RemoveRange(kept, _pending.Count - kept);
            return dropped;
        }

        /// <summary>
        /// The death is shown outside the queue (a dog timeline took its live Tear plan): it counts
        /// as handed out, so a later message of it, live or replay, is refused, and a pending one
        /// leaves the queue.
        /// </summary>
        internal void MarkHandled(uint deathId)
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Message.DeathId == deathId)
                    _pending.RemoveAt(i);
            }

            if (!WasSeen(deathId))
                MarkSeen(deathId);
        }

        /// <summary>Drops every waiting message and the handed-out deaths; the death counts stay.</summary>
        internal void Clear()
        {
            _pending.Clear();
            _seenCount = 0;
            _seenNext = 0;
        }

        private bool WasSeen(uint deathId)
        {
            for (int i = 0; i < _seenCount; i++)
            {
                if (_seen[i] == deathId)
                    return true;
            }

            return false;
        }

        private void MarkSeen(uint deathId)
        {
            _seen[_seenNext] = deathId;
            _seenNext = (_seenNext + 1) % SeenCapacity;
            if (_seenCount < SeenCapacity)
                _seenCount++;
        }

        private static bool IsSplitReplay(in BloodFXGibPartialMessage message)
        {
            return message.Replay && message.Kind == BloodFXGibKind.Split;
        }
    }

    /// <summary>
    /// A message in <see cref="BloodFXGibPartialQueue"/>: since when it waits, and its slot's death
    /// count when it was queued (<see cref="BloodFXGibPartialQueue.NoteDeath"/>).
    /// </summary>
    internal readonly struct BloodFXGibPartialPending
    {
        internal readonly BloodFXGibPartialMessage Message;
        internal readonly double Since;
        internal readonly int Death;

        internal BloodFXGibPartialPending(in BloodFXGibPartialMessage message, double since, int death)
        {
            Message = message;
            Since = since;
            Death = death;
        }
    }
}
