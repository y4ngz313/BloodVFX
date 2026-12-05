namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The per-cut slash's rules (#1439 W9-D1): which pooled slash graph plays next, what that play
    /// does to its tint, and how often one key may cut. Plain BCL so the regression suite runs the
    /// real rules; <see cref="BloodFXCreatureWound"/> does the Unity half.
    ///
    /// <para><b>Round robin, never cleared.</b> A slash's particles fly in world space, so replaying
    /// an instance at a new cut leaves the last cut's blood flying where it was. Each slot
    /// remembers whether its graph carries a tint, so an untinted cut on a slot that was never
    /// tinted writes nothing (the shipped look exactly) and a slot a green creature tinted is reset
    /// before a red cut plays on it.</para>
    /// </summary>
    internal sealed class BloodFXCreatureSlashBook
    {
        /// <summary>Pooled slash graphs, shared by every key.</summary>
        internal const int PoolSize = 4;

        /// <summary>
        /// Shortest gap between two slashes of one key. A chainsaw pulses many times a second; one
        /// slash per tick would only restack the same burst on itself.
        /// </summary>
        internal const double MinIntervalSeconds = 0.12;

        /// <summary>Keys remembered for the interval; when full, the one that cut longest ago is forgotten.</summary>
        internal const int TrackedKeys = 16;

        private readonly bool[] _tinted = new bool[PoolSize];
        private readonly int[] _keys = new int[TrackedKeys];
        private readonly double[] _times = new double[TrackedKeys];
        private int _keyCount;
        private int _next;

        /// <summary>
        /// Whether a slash for <paramref name="key"/> may play at <paramref name="now"/>. When it may,
        /// <paramref name="slot"/> is the pool slot to play and <paramref name="tintStep"/> what to
        /// write to its graph first; the slot's tint state is updated as if the step was written.
        /// </summary>
        internal bool TryPlay(int key, double now, bool tinted, out int slot, out BloodFXRendererTintStep tintStep)
        {
            int known = IndexOf(key);
            if (known >= 0 && now - _times[known] < MinIntervalSeconds)
            {
                slot = -1;
                tintStep = BloodFXRendererTintStep.Leave;
                return false;
            }

            Remember(known, key, now);
            slot = _next;
            _next = (_next + 1) % PoolSize;
            tintStep = BloodFXTintRule.RendererStep(tinted, _tinted[slot]);
            if (tintStep == BloodFXRendererTintStep.Apply)
                _tinted[slot] = true;
            else if (tintStep == BloodFXRendererTintStep.Clear)
                _tinted[slot] = false;
            return true;
        }

        /// <summary>Round reset: every key may cut again at once. Slot tints stay, they describe the graphs.</summary>
        internal void ResetKeys()
        {
            _keyCount = 0;
        }

        private int IndexOf(int key)
        {
            for (int i = 0; i < _keyCount; i++)
            {
                if (_keys[i] == key)
                    return i;
            }

            return -1;
        }

        private void Remember(int known, int key, double now)
        {
            int index = known;
            if (index < 0 && _keyCount < TrackedKeys)
                index = _keyCount++;
            else if (index < 0)
                index = Stalest();

            _keys[index] = key;
            _times[index] = now;
        }

        private int Stalest()
        {
            int stalest = 0;
            for (int i = 1; i < _keyCount; i++)
            {
                if (_times[i] < _times[stalest])
                    stalest = i;
            }

            return stalest;
        }
    }

    /// <summary>
    /// Where a wound's floor splash sits (#1439 W9-D1): under the wound, on what a downward ray
    /// hits, checked again only once the wound has moved far enough to matter.
    /// </summary>
    internal static class BloodFXCreatureWoundFloor
    {
        /// <summary>How far the wound moves before the floor under it is looked up again, in metres.</summary>
        internal const float RecheckDistance = 0.25f;

        /// <summary>Longest drop to a floor a splash is placed on, in metres: a giant's neck wound still finds one.</summary>
        internal const float MaxDistance = 12f;

        /// <summary>
        /// Whether to look the floor up again: never looked up, or the wound moved more than
        /// <see cref="RecheckDistance"/> since. A non-finite move always rechecks.
        /// </summary>
        internal static bool NeedsRecheck(bool checkedBefore, float dx, float dy, float dz)
        {
            if (!checkedBefore)
                return true;

            float moved = dx * dx + dy * dy + dz * dz;
            return !(moved <= RecheckDistance * RecheckDistance);
        }
    }
}
