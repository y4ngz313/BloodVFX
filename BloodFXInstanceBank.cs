using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Inactive instances kept per prefab, so placing one reuses an instance the bank already holds
    /// instead of paying for a new one (#1301 G4). Plain BCL so the rules are testable; the Unity
    /// side is <c>BloodFXDecalBank</c>.
    ///
    /// <para>Each key has one target, which is also its cap. <see cref="Fill"/> tops the key up to
    /// it; <see cref="Return"/> banks up to it and hands anything past it to the discard delegate,
    /// so memory stays bounded. <see cref="Rent"/> takes the newest banked instance and calls the
    /// factory only when the key has none. An instance something else destroyed (its parent went
    /// with a scene, the bank root was destroyed) fails the isAlive delegate: Rent skips it and
    /// every top-up or prune forgets it, so it never counts as warm.</para>
    ///
    /// <para>Single-threaded and event-driven. Allocates only the first time a key is seen.</para>
    /// </summary>
    internal sealed class BloodFXInstanceBank<TKey, TItem>
        where TKey : class
        where TItem : class
    {
        private readonly Dictionary<TKey, Shelf> _shelves = new Dictionary<TKey, Shelf>();
        private readonly Func<TKey, TItem> _create;
        private readonly Predicate<TItem> _isAlive;
        private readonly Action<TItem> _discard;
        private int _bankedTotal;

        /// <param name="create">Makes one new banked instance of a key; null when it cannot.</param>
        /// <param name="isAlive">False for an instance something else destroyed.</param>
        /// <param name="discard">Disposes of a live instance the bank will not keep.</param>
        internal BloodFXInstanceBank(Func<TKey, TItem> create, Predicate<TItem> isAlive, Action<TItem> discard)
        {
            _create = create ?? throw new ArgumentNullException(nameof(create));
            _isAlive = isAlive ?? throw new ArgumentNullException(nameof(isAlive));
            _discard = discard ?? throw new ArgumentNullException(nameof(discard));
        }

        /// <summary>Instances banked over every key. One destroyed elsewhere counts until a prune or rent passes it.</summary>
        internal int BankedTotal => _bankedTotal;

        /// <summary>Instances banked for <paramref name="key"/>.</summary>
        internal int Banked(TKey key)
        {
            return _shelves.TryGetValue(key, out Shelf shelf) ? shelf.Free.Count : 0;
        }

        /// <summary><paramref name="key"/>'s target and cap; 0 for a key never sized.</summary>
        internal int Target(TKey key)
        {
            return _shelves.TryGetValue(key, out Shelf shelf) ? shelf.Target : 0;
        }

        /// <summary>
        /// Sizes <paramref name="key"/> without creating anything. Banked instances past a lowered
        /// target are discarded at once.
        /// </summary>
        internal void SetTarget(TKey key, int target)
        {
            Shelf shelf = ShelfFor(key);
            shelf.Target = Math.Max(0, target);
            while (shelf.Free.Count > shelf.Target)
                Discard(Pop(shelf));
        }

        /// <summary>
        /// Sizes <paramref name="key"/> to <paramref name="target"/> and creates instances until that
        /// many live ones are banked. Returns how many it created: 0 for a key already full, and
        /// after a prune only what was lost.
        /// </summary>
        internal int Fill(TKey key, int target)
        {
            SetTarget(key, target);
            Shelf shelf = _shelves[key];
            PruneShelf(shelf);

            int added = 0;
            while (shelf.Free.Count < shelf.Target)
            {
                TItem created = _create(key);
                if (created == null)
                    break;

                shelf.Free.Add(created);
                _bankedTotal++;
                added++;
            }

            return added;
        }

        /// <summary>
        /// A banked instance of <paramref name="key"/>, newest first, or a new one from the factory
        /// only when none is banked. Null only when the factory cannot make one.
        /// </summary>
        internal TItem Rent(TKey key)
        {
            if (_shelves.TryGetValue(key, out Shelf shelf))
            {
                while (shelf.Free.Count > 0)
                {
                    TItem banked = Pop(shelf);
                    if (_isAlive(banked))
                        return banked;
                }
            }

            return _create(key);
        }

        /// <summary>
        /// Banks <paramref name="item"/> under <paramref name="key"/> while the key is under its cap;
        /// otherwise discards it. A destroyed item is dropped. True when banked.
        /// </summary>
        internal bool Return(TKey key, TItem item)
        {
            if (item == null || !_isAlive(item))
                return false;

            if (!_shelves.TryGetValue(key, out Shelf shelf) || !HasRoom(shelf))
            {
                _discard(item);
                return false;
            }

            shelf.Free.Add(item);
            _bankedTotal++;
            return true;
        }

        /// <summary>
        /// True when <see cref="Return"/> would bank an instance of <paramref name="key"/> now: the
        /// key is sized and under its cap (after forgetting any of its instances destroyed elsewhere).
        /// </summary>
        internal bool HasRoomFor(TKey key)
        {
            return _shelves.TryGetValue(key, out Shelf shelf) && HasRoom(shelf);
        }

        /// <summary>Forgets every banked instance something else destroyed. Returns how many.</summary>
        internal int Prune()
        {
            int removed = 0;
            foreach (Shelf shelf in _shelves.Values)
                removed += PruneShelf(shelf);

            return removed;
        }

        private bool HasRoom(Shelf shelf)
        {
            if (shelf.Free.Count < shelf.Target)
                return true;

            return PruneShelf(shelf) > 0 && shelf.Free.Count < shelf.Target;
        }

        private int PruneShelf(Shelf shelf)
        {
            List<TItem> free = shelf.Free;
            int removed = 0;
            for (int i = free.Count - 1; i >= 0; i--)
            {
                if (_isAlive(free[i]))
                    continue;

                free.RemoveAt(i);
                removed++;
            }

            _bankedTotal -= removed;
            return removed;
        }

        private TItem Pop(Shelf shelf)
        {
            List<TItem> free = shelf.Free;
            int last = free.Count - 1;
            TItem item = free[last];
            free.RemoveAt(last);
            _bankedTotal--;
            return item;
        }

        private void Discard(TItem item)
        {
            if (_isAlive(item))
                _discard(item);
        }

        private Shelf ShelfFor(TKey key)
        {
            if (!_shelves.TryGetValue(key, out Shelf shelf))
            {
                shelf = new Shelf();
                _shelves[key] = shelf;
            }

            return shelf;
        }

        private sealed class Shelf
        {
            internal readonly List<TItem> Free = new List<TItem>(4);
            internal int Target;
        }
    }
}
