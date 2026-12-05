namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The last <see cref="Capacity"/> samples of one Spill anchor (#1414 S3): where a creature
    /// held a player, in world space, and when. Plain BCL; main thread only.
    ///
    /// <para>The host records a sample every frame the creature holds a victim and reads the
    /// velocity back when that victim's Spill death is certified: the world velocity over the
    /// samples kept (up to three intervals), so the chunks leave the creature moving the way it
    /// moved. A sample for another slot starts the track over, so one victim's motion never
    /// carries into the next one's.</para>
    /// </summary>
    internal sealed class BloodFXGibSpillTrack
    {
        /// <summary>Samples kept: three intervals of velocity.</summary>
        internal const int Capacity = 4;

        /// <summary>
        /// Faster than this, m/s, the anchor did not move but was teleported (a creature warped
        /// or parked): its velocity is dropped, not clamped.
        /// </summary>
        internal const float TeleportSpeed = 20f;

        private readonly double[] _times = new double[Capacity];
        private readonly BloodFXGibVec3[] _worlds = new BloodFXGibVec3[Capacity];
        private int _next;
        private int _count;
        private int _slot = -1;

        /// <summary>The slot the samples belong to; -1 while empty.</summary>
        internal int Slot => _slot;

        /// <summary>Time of the newest sample; 0 while empty.</summary>
        internal double LastTime => _count == 0 ? 0.0 : _times[Newest];

        internal int Count => _count;

        private int Newest => (_next + Capacity - 1) % Capacity;

        private int Oldest => (_next + Capacity - _count) % Capacity;

        /// <summary>
        /// Adds one sample for <paramref name="slot"/>; a sample for another slot than the track's
        /// drops the older samples first. A sample with a non-finite point is ignored.
        /// </summary>
        internal void Record(int slot, double time, in BloodFXGibVec3 world)
        {
            if (!world.IsFinite)
                return;

            if (slot != _slot)
            {
                Clear();
                _slot = slot;
            }

            _times[_next] = time;
            _worlds[_next] = world;
            _next = (_next + 1) % Capacity;
            if (_count < Capacity)
                _count++;
        }

        /// <summary>
        /// The world velocity from the oldest kept sample to the newest. It is zero with fewer
        /// than two samples, when no time passed between them or when it is faster than
        /// <see cref="TeleportSpeed"/>, and is otherwise clamped to
        /// <see cref="BloodFXGibSpillLayout.MaxInheritedSpeed"/>. False (and zero) while empty.
        /// </summary>
        internal bool TryGetVelocity(out BloodFXGibVec3 velocity)
        {
            velocity = default;
            if (_count == 0)
                return false;

            if (_count < 2)
                return true;

            int newest = Newest;
            int oldest = Oldest;
            double elapsed = _times[newest] - _times[oldest];
            if (!(elapsed > 0.0))
                return true;

            BloodFXGibVec3 to = _worlds[newest];
            BloodFXGibVec3 from = _worlds[oldest];
            float perSecond = (float)(1.0 / elapsed);
            var moved = new BloodFXGibVec3((to.X - from.X) * perSecond, (to.Y - from.Y) * perSecond, (to.Z - from.Z) * perSecond);
            if (moved.IsFinite && moved.Magnitude <= TeleportSpeed)
                velocity = moved.ClampMagnitude(BloodFXGibSpillLayout.MaxInheritedSpeed);
            return true;
        }

        /// <summary>Forgets every sample and the slot.</summary>
        internal void Clear()
        {
            _next = 0;
            _count = 0;
            _slot = -1;
        }
    }
}
