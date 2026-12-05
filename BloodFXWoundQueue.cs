using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One player's body wounds, oldest first, each optionally paired with its first-person mirror
    /// (#1301). The Hits store in <see cref="BloodFXDecalRegistry"/> keeps one of these per player key.
    ///
    /// Generic and Unity-free so <c>tests/BloodFXBodyBloodRegression</c> can prove the cap, FIFO and
    /// pairing rules with plain objects. The registry instantiates it with <c>GameObject</c> and owns
    /// what happens to everything this hands back (fade, destroy).
    ///
    /// Pairing rules:
    ///   - a mirror never takes a cap slot of its own; the cap counts wounds;
    ///   - whatever removes a wound (eviction, removal, pruning, drain) hands its mirror back with it,
    ///     immediately after the wound;
    ///   - <see cref="TakeMirrors"/> detaches mirrors without touching the wounds (the corpse has no
    ///     first-person arms to mirror onto).
    /// </summary>
    internal sealed class BloodFXWoundQueue<T> where T : class
    {
        private readonly List<Entry> _entries;

        internal BloodFXWoundQueue(int capacity)
        {
            _entries = new List<Entry>(Math.Max(1, capacity));
        }

        /// <summary>Wounds held, mirrors not counted.</summary>
        internal int Count => _entries.Count;

        internal T WoundAt(int index)
        {
            return _entries[index].Wound;
        }

        internal T MirrorAt(int index)
        {
            return _entries[index].Mirror;
        }

        /// <summary>
        /// Append <paramref name="wound"/> (with <paramref name="mirror"/>, which may be null) as the
        /// newest entry, then evict oldest-first down to <paramref name="cap"/>. A cap of zero or less
        /// evicts everything, the new wound included.
        /// </summary>
        internal void Add(T wound, T mirror, int cap, List<T> evicted)
        {
            if (wound == null)
                throw new ArgumentNullException(nameof(wound));

            _entries.Add(new Entry(wound, mirror));
            Trim(cap, evicted);
        }

        /// <summary>Evict oldest-first until at most <paramref name="cap"/> wounds remain.</summary>
        internal void Trim(int cap, List<T> evicted)
        {
            if (cap < 0)
                cap = 0;

            int excess = _entries.Count - cap;
            if (excess <= 0)
                return;

            for (int i = 0; i < excess; i++)
                Emit(_entries[i], evicted);

            _entries.RemoveRange(0, excess);
        }

        /// <summary>
        /// Remove every entry whose wound satisfies <paramref name="match"/>, handing each removed
        /// wound and its mirror to <paramref name="removed"/>. Returns how many wounds were removed.
        /// </summary>
        internal int RemoveWhere(Predicate<T> match, List<T> removed)
        {
            int write = 0;
            int count = _entries.Count;
            for (int read = 0; read < count; read++)
            {
                Entry entry = _entries[read];
                if (match(entry.Wound))
                {
                    Emit(entry, removed);
                    continue;
                }

                if (write != read)
                    _entries[write] = entry;
                write++;
            }

            int dropped = count - write;
            if (dropped > 0)
                _entries.RemoveRange(write, dropped);

            return dropped;
        }

        /// <summary>Remove one wound and its mirror. Returns false when the wound is not held.</summary>
        internal bool Remove(T wound, List<T> removed)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (!ReferenceEquals(_entries[i].Wound, wound))
                    continue;

                Emit(_entries[i], removed);
                _entries.RemoveAt(i);
                return true;
            }

            return false;
        }

        /// <summary>Detach every mirror into <paramref name="mirrors"/>; the wounds stay where they are.</summary>
        internal void TakeMirrors(List<T> mirrors)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                Entry entry = _entries[i];
                if (entry.Mirror == null)
                    continue;

                mirrors.Add(entry.Mirror);
                _entries[i] = new Entry(entry.Wound, null);
            }
        }

        /// <summary>Append every held wound, oldest first, to <paramref name="wounds"/>.</summary>
        internal void CopyWounds(List<T> wounds)
        {
            for (int i = 0; i < _entries.Count; i++)
                wounds.Add(_entries[i].Wound);
        }

        /// <summary>Hand back every wound and mirror and empty the queue.</summary>
        internal void Drain(List<T> all)
        {
            for (int i = 0; i < _entries.Count; i++)
                Emit(_entries[i], all);

            _entries.Clear();
        }

        private static void Emit(Entry entry, List<T> into)
        {
            into.Add(entry.Wound);
            if (entry.Mirror != null)
                into.Add(entry.Mirror);
        }

        private readonly struct Entry
        {
            internal readonly T Wound;
            internal readonly T Mirror;

            internal Entry(T wound, T mirror)
            {
                Wound = wound;
                Mirror = mirror;
            }
        }
    }
}
