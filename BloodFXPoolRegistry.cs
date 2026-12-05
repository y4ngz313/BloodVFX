using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What a pool's position is local to: the world, or the ship (<c>elevatorTransform</c>).</summary>
    internal enum BloodFXPoolParent : byte
    {
        World = 0,
        Ship = 1
    }

    /// <summary>
    /// One blood pool's metadata (#1301). The position is rigid-local to <see cref="Parent"/>
    /// (metres, the parent's up axis is +Y); <see cref="CreatedAt"/> is this machine's clock.
    /// </summary>
    internal readonly struct BloodFXPool
    {
        internal readonly uint Id;
        internal readonly BloodFXPoolParent Parent;
        internal readonly float X;
        internal readonly float Y;
        internal readonly float Z;
        internal readonly float Radius;
        internal readonly double CreatedAt;

        internal BloodFXPool(uint id, BloodFXPoolParent parent, float x, float y, float z, float radius, double createdAt)
        {
            Id = id;
            Parent = parent;
            X = x;
            Y = y;
            Z = z;
            Radius = radius;
            CreatedAt = createdAt;
        }
    }

    /// <summary>Pool rules shared by the registry, the snapshot codec and the Unity side (#1301).</summary>
    internal static class BloodFXPoolRegistry
    {
        /// <summary>Most pools kept at once, all players; the oldest goes first.</summary>
        internal const int Capacity = 16;

        /// <summary>A pool wets feet for this long after it formed, then it is dry (visual stays).</summary>
        internal const double WetSeconds = 120.0;

        /// <summary>
        /// Share of the placed puddle width that counts as the pool: the puddle decal is a square
        /// projector whose blood stays inside the inscribed circle with a soft, transparent edge.
        /// </summary>
        internal const float RadiusPerWidth = 0.4f;

        /// <summary>A foot this far above or below the pool's floor point is on another floor.</summary>
        internal const float VerticalReach = 0.5f;

        internal static float RadiusFromWidth(float width)
        {
            return width * RadiusPerWidth;
        }

        internal static float WidthFromRadius(float radius)
        {
            return radius / RadiusPerWidth;
        }

        internal static bool IsWet(in BloodFXPool pool, double now)
        {
            return now - pool.CreatedAt < WetSeconds;
        }

        /// <summary>True when the point (same parent frame as the pool) stands inside the pool.</summary>
        internal static bool Contains(in BloodFXPool pool, float x, float y, float z)
        {
            float dx = x - pool.X;
            float dz = z - pool.Z;
            return Math.Abs(y - pool.Y) <= VerticalReach && dx * dx + dz * dz <= pool.Radius * pool.Radius;
        }
    }

    /// <summary>
    /// Bounded FIFO of blood pools (#1301), each paired with its visual so the two are created and
    /// removed together. Death puddles live here instead of the world decal FIFO, so splatter and
    /// footprints can never evict them. Generic and Unity-free so
    /// <c>tests/BloodFXFootprintRegression</c> can prove the cap, wetness and pickup rules with plain
    /// objects; the decal registry instantiates it with <c>GameObject</c> and owns what happens to
    /// every visual this hands back.
    /// </summary>
    internal sealed class BloodFXPoolRegistry<T> where T : class
    {
        private readonly T[] _visuals = new T[BloodFXPoolRegistry.Capacity];
        private readonly BloodFXPool[] _pools = new BloodFXPool[BloodFXPoolRegistry.Capacity];
        private int _count;
        private uint _nextId = 1;

        /// <summary>Pools kept now, oldest first by index.</summary>
        internal int Count => _count;

        internal BloodFXPool PoolAt(int index)
        {
            return _pools[index];
        }

        internal T VisualAt(int index)
        {
            return _visuals[index];
        }

        /// <summary>
        /// Adds a pool and returns its id. At the cap the oldest pool leaves first; its visual is
        /// appended to <paramref name="evicted"/>.
        /// </summary>
        internal uint Add(
            T visual, BloodFXPoolParent parent, float x, float y, float z, float radius, double createdAt, List<T> evicted)
        {
            if (_count == BloodFXPoolRegistry.Capacity)
            {
                evicted.Add(_visuals[0]);
                RemoveAt(0);
            }

            uint id = _nextId++;
            _visuals[_count] = visual;
            _pools[_count] = new BloodFXPool(id, parent, x, y, z, radius, createdAt);
            _count++;
            return id;
        }

        /// <summary>Removes every pool whose visual matches and appends those visuals to <paramref name="removed"/>.</summary>
        internal int RemoveWhere(Predicate<T> match, List<T> removed)
        {
            int count = 0;
            for (int i = _count - 1; i >= 0; i--)
            {
                if (!match(_visuals[i]))
                    continue;

                removed.Add(_visuals[i]);
                RemoveAt(i);
                count++;
            }

            return count;
        }

        /// <summary>Hands every visual back, oldest first, and forgets every pool.</summary>
        internal void Drain(List<T> all)
        {
            for (int i = 0; i < _count; i++)
                all.Add(_visuals[i]);

            Array.Clear(_visuals, 0, _count);
            Array.Clear(_pools, 0, _count);
            _count = 0;
        }

        /// <summary>True when any pool can still wet a foot.</summary>
        internal bool AnyWet(double now)
        {
            for (int i = 0; i < _count; i++)
            {
                if (BloodFXPoolRegistry.IsWet(_pools[i], now))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// True when the point, given in <paramref name="parent"/>'s frame, stands inside a wet pool
        /// of that same parent.
        /// </summary>
        internal bool IsInsideWetPool(BloodFXPoolParent parent, float x, float y, float z, double now)
        {
            for (int i = 0; i < _count; i++)
            {
                BloodFXPool pool = _pools[i];
                if (pool.Parent == parent
                    && BloodFXPoolRegistry.IsWet(pool, now)
                    && BloodFXPoolRegistry.Contains(pool, x, y, z))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>Appends every pool, oldest first, as a snapshot record aged against <paramref name="now"/>.</summary>
        internal void CollectRecords(double now, List<BloodFXPoolRecord> into)
        {
            for (int i = 0; i < _count; i++)
            {
                BloodFXPool pool = _pools[i];
                double age = Math.Max(0.0, now - pool.CreatedAt);
                into.Add(new BloodFXPoolRecord(
                    pool.Parent, pool.X, pool.Y, pool.Z, pool.Radius,
                    (float)Math.Min(age, BloodFXFootprintWire.MaxAgeSeconds)));
            }
        }

        private void RemoveAt(int index)
        {
            int tail = _count - index - 1;
            if (tail > 0)
            {
                Array.Copy(_visuals, index + 1, _visuals, index, tail);
                Array.Copy(_pools, index + 1, _pools, index, tail);
            }

            _count--;
            _visuals[_count] = null;
            _pools[_count] = default;
        }
    }
}
