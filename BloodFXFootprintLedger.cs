using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Footprint budget and timed fade rules (#1301). Plain BCL.</summary>
    internal static class BloodFXFootprintLedger
    {
        /// <summary>Largest "Max Footprints".</summary>
        internal const int MaxBudget = 256;

        /// <summary>A print shows at full strength for this share of its lifetime, then fades linearly to 0.</summary>
        internal const double FullFraction = 0.6;

        /// <summary>True once a print of this age has fully faded (or prints have no lifetime at all).</summary>
        internal static bool IsExpired(double ageSeconds, double lifetimeSeconds)
        {
            return !(lifetimeSeconds > 0.0) || ageSeconds >= lifetimeSeconds;
        }

        /// <summary>
        /// The projector fade factor for a print of this age: <paramref name="intensity"/> until
        /// <see cref="FullFraction"/> of the lifetime, then linear to 0 at the end. A function of
        /// age alone, so how many other prints exist never changes how one fades.
        /// </summary>
        internal static float FadeFactor(double ageSeconds, double lifetimeSeconds, float intensity)
        {
            if (IsExpired(ageSeconds, lifetimeSeconds))
                return 0f;

            double fadeStart = lifetimeSeconds * FullFraction;
            if (ageSeconds <= fadeStart)
                return intensity;

            double remaining = 1.0 - (ageSeconds - fadeStart) / (lifetimeSeconds - fadeStart);
            return (float)(intensity * Math.Max(0.0, Math.Min(1.0, remaining)));
        }
    }

    /// <summary>
    /// The prints this machine shows (#1301): live and fading prints together, under one budget.
    /// Generic and Unity-free so <c>tests/BloodFXFootprintRegression</c> can prove the bound and the
    /// fade with plain objects; the renderer instantiates it with its pooled projector instances
    /// and owns what happens to everything this hands back.
    ///
    /// <para>A print holds its budget slot from placement until its timed fade ends. Placing a
    /// print with the budget full first recycles the oldest print (by placement time) outright;
    /// it never speeds up anyone's fade.</para>
    /// </summary>
    internal sealed class BloodFXFootprintLedger<T> where T : class
    {
        private readonly List<Entry> _entries = new List<Entry>(64);

        internal int Count => _entries.Count;

        internal T ItemAt(int index)
        {
            return _entries[index].Item;
        }

        internal double CreatedAt(int index)
        {
            return _entries[index].CreatedAt;
        }

        /// <summary>
        /// Recycles oldest prints until one more fits under <paramref name="budget"/>; with a budget
        /// of 0 or less every print goes. Recycled items are appended to <paramref name="recycled"/>.
        /// </summary>
        internal void MakeRoom(int budget, List<T> recycled)
        {
            Trim(Math.Max(0, budget - 1), recycled);
        }

        /// <summary>Recycles oldest prints until at most <paramref name="budget"/> remain.</summary>
        internal void Trim(int budget, List<T> recycled)
        {
            int keep = Math.Max(0, budget);
            while (_entries.Count > keep)
            {
                int oldest = 0;
                for (int i = 1; i < _entries.Count; i++)
                {
                    if (_entries[i].CreatedAt < _entries[oldest].CreatedAt)
                        oldest = i;
                }

                recycled.Add(_entries[oldest].Item);
                _entries.RemoveAt(oldest);
            }
        }

        /// <summary>
        /// Records a placed print. <paramref name="createdAt"/> may lie in the past (a join
        /// snapshot's age); <paramref name="appliedFade"/> is the fade factor already on it.
        /// </summary>
        internal void Add(T item, double createdAt, float intensity, float appliedFade)
        {
            _entries.Add(new Entry(item, createdAt, intensity, appliedFade));
        }

        /// <summary>Removes every print whose fade has ended and appends it to <paramref name="expired"/>.</summary>
        internal void Expire(double now, double lifetimeSeconds, List<T> expired)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!BloodFXFootprintLedger.IsExpired(now - _entries[i].CreatedAt, lifetimeSeconds))
                    continue;

                expired.Add(_entries[i].Item);
                _entries.RemoveAt(i);
            }
        }

        /// <summary>
        /// The fade factor print <paramref name="index"/> should show now. True only when it differs
        /// from what was last applied (so the caller writes the projector only then).
        /// </summary>
        internal bool TryRefreshFade(int index, double now, double lifetimeSeconds, out float factor)
        {
            Entry entry = _entries[index];
            factor = BloodFXFootprintLedger.FadeFactor(now - entry.CreatedAt, lifetimeSeconds, entry.Intensity);
            if (factor == entry.AppliedFade)
                return false;

            _entries[index] = new Entry(entry.Item, entry.CreatedAt, entry.Intensity, factor);
            return true;
        }

        /// <summary>Removes every print whose item matches and appends it to <paramref name="removed"/>.</summary>
        internal int RemoveWhere(Predicate<T> match, List<T> removed)
        {
            int count = 0;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (!match(_entries[i].Item))
                    continue;

                removed.Add(_entries[i].Item);
                _entries.RemoveAt(i);
                count++;
            }

            return count;
        }

        /// <summary>Hands every print back and forgets them all.</summary>
        internal void Drain(List<T> all)
        {
            for (int i = 0; i < _entries.Count; i++)
                all.Add(_entries[i].Item);

            _entries.Clear();
        }

        private readonly struct Entry
        {
            internal readonly T Item;
            internal readonly double CreatedAt;
            internal readonly float Intensity;
            internal readonly float AppliedFade;

            internal Entry(T item, double createdAt, float intensity, float appliedFade)
            {
                Item = item;
                CreatedAt = createdAt;
                Intensity = intensity;
                AppliedFade = appliedFade;
            }
        }
    }
}
