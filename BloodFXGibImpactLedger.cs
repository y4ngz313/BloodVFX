using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The host's record of the limbs impacts tore off each slot's corpse (#1571 Track B). Plain BCL.
    ///
    /// <para>One entry per slot, for the slot's current corpse (its instance id): a different
    /// corpse of the slot starts a new entry. Each limb tears at most once per corpse, and no
    /// corpse loses more than the rules' max limbs; every accepted tear gets the next
    /// <see cref="BloodFXGibTear.Sequence"/>. Entries drop on round clear, session reset, when the
    /// slot disconnects or is handed to a joiner, and when the slot is alive again.</para>
    ///
    /// <para>Late join: <see cref="MergeForJoin"/> folds the torn limbs into the GibPartial.v1
    /// replays the joiner gets (beside a Split's, on a Tear replay of their own), so it hides them
    /// on the corpse with no piece and no blood.</para>
    /// </summary>
    internal sealed class BloodFXGibImpactLedger
    {
        private readonly List<Entry> _entries = new List<Entry>(4);

        internal int Count => _entries.Count;

        /// <summary>The deathId the slot's corpse tears under, or 0 before its first impact tear.</summary>
        internal uint DeathIdOf(int slot, int bodyId)
        {
            int index = IndexOfSlot(slot);
            return index >= 0 && _entries[index].BodyId == bodyId ? _entries[index].DeathId : 0u;
        }

        /// <summary>The limbs impacts tore off the slot's corpse.</summary>
        internal BloodFXGibPartialLimb TornLimbs(int slot, int bodyId)
        {
            int index = IndexOfSlot(slot);
            return index >= 0 && _entries[index].BodyId == bodyId ? _entries[index].Torn : BloodFXGibPartialLimb.None;
        }

        /// <summary>How many limbs impacts tore off the slot's corpse.</summary>
        internal int TearCount(int slot, int bodyId)
        {
            int index = IndexOfSlot(slot);
            return index >= 0 && _entries[index].BodyId == bodyId ? _entries[index].Count : 0;
        }

        /// <summary>
        /// Records one tear of <paramref name="limb"/> off the slot's corpse <paramref name="bodyId"/>
        /// under <paramref name="deathId"/>, and gives it the corpse's next sequence. A different
        /// corpse of the slot replaces the slot's entry. False, with sequence 0, when the limb is not
        /// exactly one limb, the deathId is 0 or not the corpse's, the limb already tore, or the
        /// corpse already lost <paramref name="maxLimbs"/> limbs to impacts.
        /// </summary>
        internal bool TryTear(int slot, int bodyId, uint deathId, BloodFXGibPartialLimb limb, int maxLimbs, out byte sequence)
        {
            sequence = 0;
            if (!BloodFXGibPartialLimbs.IsSingle(limb) || deathId == 0u || maxLimbs <= 0)
                return false;

            int index = IndexOfSlot(slot);
            if (index < 0 || _entries[index].BodyId != bodyId)
            {
                var fresh = new Entry(slot, bodyId, deathId, limb, 1);
                if (index < 0)
                    _entries.Add(fresh);
                else
                    _entries[index] = fresh;

                sequence = 1;
                return true;
            }

            Entry entry = _entries[index];
            if (entry.DeathId != deathId || (entry.Torn & limb) != 0 || entry.Count >= maxLimbs)
                return false;

            sequence = (byte)(entry.Count + 1);
            _entries[index] = new Entry(slot, bodyId, deathId, entry.Torn | limb, sequence);
            return true;
        }

        /// <summary>Drops the slot's entry. True when one was there.</summary>
        internal bool RemoveSlot(int slot)
        {
            int index = IndexOfSlot(slot);
            if (index < 0)
                return false;

            _entries.RemoveAt(index);
            return true;
        }

        internal void Clear()
        {
            _entries.Clear();
        }

        /// <summary>The slot of entry <paramref name="index"/> (0..<see cref="Count"/>-1), for the host's revive sweep.</summary>
        internal int SlotAt(int index)
        {
            return _entries[index].Slot;
        }

        /// <summary>
        /// Folds every entry's torn limbs into <paramref name="replays"/>, the GibPartial.v1 replays
        /// a joiner that announced <paramref name="peerKindMask"/> gets (<see cref="BloodFXGibPartialRecords.CollectForJoin"/>).
        /// A slot's Partial or Tear replay gains the limbs (one replay per slot, so the joiner's
        /// queue keeps all of them). A Split replay keeps its shape (no limbs) and hides nothing, so
        /// the limbs follow it on a Tear replay of their own under the entry's deathId, right after
        /// it; the joiner's <see cref="BloodFXGibPartialQueue"/> lets both through and the corpse's
        /// torn mask hides each limb once. A slot with no replay gets a Partial replay of its own
        /// under the entry's deathId when the joiner announced Partial. Every added or changed
        /// message is a Replay.
        ///
        /// <para>A joiner without impact tears (<paramref name="peerReadsMergedReplays"/> false)
        /// still decodes replays strictly, so it only gets a merge whose result keeps the live
        /// shape (<see cref="BloodFXGibPartialMessage.IsValidShape(BloodFXGibKind, BloodFXGibPartialLimb)"/>)
        /// and never the Tear replay beside a Split; any other slot keeps its replay as it is and
        /// the joiner sees those limbs on.</para>
        /// </summary>
        internal void MergeForJoin(List<BloodFXGibPartialMessage> replays, byte peerKindMask, bool peerReadsMergedReplays)
        {
            if (replays == null)
                throw new ArgumentNullException(nameof(replays));

            for (int i = 0; i < _entries.Count; i++)
            {
                Entry entry = _entries[i];
                int at = -1;
                for (int r = 0; r < replays.Count; r++)
                {
                    if (replays[r].Slot == entry.Slot)
                    {
                        at = r;
                        break;
                    }
                }

                if (at >= 0)
                {
                    BloodFXGibPartialMessage replay = replays[at];
                    if (replay.Kind == BloodFXGibKind.Split)
                    {
                        if (peerReadsMergedReplays)
                            replays.Insert(at + 1, TornReplay(entry, BloodFXGibKind.Tear));

                        continue;
                    }

                    BloodFXGibPartialLimb merged = replay.Limbs | entry.Torn;
                    if (peerReadsMergedReplays || BloodFXGibPartialMessage.IsValidShape(replay.Kind, merged))
                        replays[at] = replay.WithLimbs(merged).WithReplay();

                    continue;
                }

                if ((BloodFXGibKinds.Bit(BloodFXGibKind.Partial) & peerKindMask) == 0
                    || (!peerReadsMergedReplays && !BloodFXGibPartialMessage.IsValidShape(BloodFXGibKind.Partial, entry.Torn)))
                {
                    continue;
                }

                replays.Add(TornReplay(entry, BloodFXGibKind.Partial));
            }
        }

        // A hide-only replay of the entry's torn limbs: no piece, no blood.
        private static BloodFXGibPartialMessage TornReplay(in Entry entry, BloodFXGibKind kind)
        {
            return new BloodFXGibPartialMessage(entry.DeathId, entry.Slot, kind, entry.Torn, true, 0u, default, 0, 0f);
        }

        private int IndexOfSlot(int slot)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Slot == slot)
                    return i;
            }

            return -1;
        }

        private readonly struct Entry
        {
            internal readonly int Slot;
            internal readonly int BodyId;
            internal readonly uint DeathId;
            internal readonly BloodFXGibPartialLimb Torn;
            internal readonly byte Count;

            internal Entry(int slot, int bodyId, uint deathId, BloodFXGibPartialLimb torn, byte count)
            {
                Slot = slot;
                BodyId = bodyId;
                DeathId = deathId;
                Torn = torn;
                Count = count;
            }
        }
    }
}
