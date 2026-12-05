using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Host-side flood guard for footprint contacts (#1301): one token bucket per sender, keyed by
    /// NGO client id. Plain BCL.
    ///
    /// <para>A sender starts with a full bucket of <see cref="Burst"/> tokens and earns
    /// <see cref="TokensPerSecond"/> back, never above the burst. An honest owner prints at most
    /// once per 0.22 s (about 4.5 a second), so it never runs dry.</para>
    /// </summary>
    internal sealed class BloodFXFootprintBuckets
    {
        internal const double TokensPerSecond = 5.0;
        internal const double Burst = 8.0;

        private readonly Dictionary<ulong, Bucket> _buckets = new Dictionary<ulong, Bucket>(8);

        /// <summary>Spends one of <paramref name="sender"/>'s tokens. False (nothing spent) when it has none.</summary>
        internal bool TryTake(ulong sender, double now)
        {
            if (!_buckets.TryGetValue(sender, out Bucket bucket))
            {
                bucket = new Bucket { Tokens = Burst, LastRefill = now };
                _buckets[sender] = bucket;
            }

            double elapsed = now - bucket.LastRefill;
            if (elapsed > 0.0)
            {
                bucket.Tokens = Math.Min(Burst, bucket.Tokens + elapsed * TokensPerSecond);
                bucket.LastRefill = now;
            }

            if (bucket.Tokens < 1.0)
                return false;

            bucket.Tokens -= 1.0;
            return true;
        }

        /// <summary>A sender left: a reused client id starts with a fresh bucket.</summary>
        internal void Remove(ulong sender)
        {
            _buckets.Remove(sender);
        }

        internal void Clear()
        {
            _buckets.Clear();
        }

        private sealed class Bucket
        {
            internal double Tokens;
            internal double LastRefill;
        }
    }

    /// <summary>
    /// The host's recent relayed contacts, for late-join snapshots (#1301). Bounded by the host's
    /// "Max Footprints" (oldest dropped first) and stamped with host time. Plain BCL; a fixed
    /// ring, so adding never allocates.
    /// </summary>
    internal sealed class BloodFXFootprintRing
    {
        private readonly BloodFXFootprintContact[] _contacts = new BloodFXFootprintContact[BloodFXFootprintLedger.MaxBudget];
        private readonly double[] _times = new double[BloodFXFootprintLedger.MaxBudget];
        private int _head;
        private int _count;

        internal int Count => _count;

        /// <summary>
        /// Keeps <paramref name="contact"/>, dropping the oldest entries so at most
        /// <paramref name="capacity"/> remain. A capacity of 0 keeps nothing.
        /// </summary>
        internal void Add(in BloodFXFootprintContact contact, double now, int capacity)
        {
            int bound = Math.Min(Math.Max(0, capacity), _contacts.Length);
            if (bound == 0)
            {
                Clear();
                return;
            }

            DropOldestDownTo(bound - 1);
            int slot = (_head + _count) % _contacts.Length;
            _contacts[slot] = contact;
            _times[slot] = now;
            _count++;
        }

        /// <summary>
        /// Appends, oldest first, every contact younger than <paramref name="lifetimeSeconds"/>
        /// with its age. Older entries have fully faded and are left out.
        /// </summary>
        internal void Collect(double now, double lifetimeSeconds, List<BloodFXAgedFootprint> into)
        {
            for (int i = 0; i < _count; i++)
            {
                int slot = (_head + i) % _contacts.Length;
                double age = Math.Max(0.0, now - _times[slot]);
                if (BloodFXFootprintLedger.IsExpired(age, lifetimeSeconds))
                    continue;

                into.Add(new BloodFXAgedFootprint(_contacts[slot], (float)age));
            }
        }

        internal void Clear()
        {
            Array.Clear(_contacts, 0, _contacts.Length);
            _head = 0;
            _count = 0;
        }

        private void DropOldestDownTo(int keep)
        {
            while (_count > keep)
            {
                _contacts[_head] = default;
                _head = (_head + 1) % _contacts.Length;
                _count--;
            }
        }
    }
}
