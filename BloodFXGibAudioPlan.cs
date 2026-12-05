namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// When a gib sound may play and how loud (#1301 phase 2). Plain BCL; the Unity side is
    /// <c>BloodFXGibAudio</c>.
    ///
    /// <para>A sound plays only when its category has clips, the local "Burst Sound Volume" is
    /// above 0 and the point is within the viewer range every burst uses. Otherwise no audio call
    /// is made at all. Clips are chosen uniformly.</para>
    ///
    /// <para>A burst is two layers: the primary clip at the config volume and pitch 1, and a
    /// different clip (<see cref="PickSecondClip"/>) <see cref="SecondLayerRatio"/> (-3 dB)
    /// quieter at a random pitch, so one death reads thicker than a single clip. A chunk's
    /// landing plays <see cref="ChunkLandRatio"/> (-6 dB) under a recognizable piece's.</para>
    /// </summary>
    internal static class BloodFXGibAudioPlan
    {
        internal const float DefaultVolume = 1f;
        internal const float MaxVolume = 1f;

        /// <summary>Distance at which a gib sound has rolled off to nothing (linear rolloff).</summary>
        internal const float MaxDistanceMetres = 45f;

        /// <summary>Distance inside which a gib sound plays at full volume.</summary>
        internal const float MinDistanceMetres = 3f;

        /// <summary>The second burst layer's gain relative to the primary: -3 dB.</summary>
        internal const float SecondLayerRatio = 0.708f;

        /// <summary>
        /// The most the two burst layers may add up to: 1.41, at most +3 dB peak over one clip at
        /// full volume. The burst clips may be mastered hot (+3 dB), and two of them summed at
        /// 1 + 0.708 would clip the mixer; above the cap both layers scale down together, so the
        /// -3 dB ratio between them holds. Provisional: retune by ear.
        /// </summary>
        internal const float MaxLayeredGain = 1.41f;

        /// <summary>The second burst layer's pitch range (the primary plays at pitch 1).</summary>
        internal const float SecondLayerPitchMin = 0.9f;
        internal const float SecondLayerPitchMax = 1.1f;

        /// <summary>A chunk's landing sound relative to a recognizable piece's: -6 dB.</summary>
        internal const float ChunkLandRatio = 0.501f;

        internal static bool ShouldPlay(int clipCount, float volume, bool inViewerRange)
        {
            // NaN fails the comparison, so a broken config value never plays.
            return clipCount > 0 && volume > 0f && inViewerRange;
        }

        /// <summary>The clip index for a uniform roll in [0, 1); always a valid index for a non-empty category.</summary>
        internal static int PickClip(int clipCount, float roll)
        {
            if (clipCount <= 1)
                return 0;

            int index = (int)(roll * clipCount);
            return index < 0 ? 0 : index >= clipCount ? clipCount - 1 : index;
        }

        /// <summary>
        /// The second burst layer's clip for a uniform roll in [0, 1): uniform over every clip but
        /// <paramref name="first"/> when the category has two or more, the only clip otherwise.
        /// </summary>
        internal static int PickSecondClip(int clipCount, int first, float roll)
        {
            if (clipCount <= 1)
                return 0;

            // Pick among the other clipCount - 1 and step over the first.
            int index = PickClip(clipCount - 1, roll);
            return index >= first ? index + 1 : index;
        }

        /// <summary>The volume a clip plays at: the config value, kept inside [0, <see cref="MaxVolume"/>].</summary>
        internal static float ClampVolume(float volume)
        {
            return volume > MaxVolume ? MaxVolume : volume > 0f ? volume : 0f;
        }

        /// <summary>
        /// The two burst layers' volumes: the clamped config volume and <see cref="SecondLayerRatio"/>
        /// of it, both scaled down together when their sum would pass <see cref="MaxLayeredGain"/>.
        /// </summary>
        internal static void LayerGains(float volume, out float primary, out float secondary)
        {
            primary = ClampVolume(volume);
            secondary = primary * SecondLayerRatio;

            float sum = primary + secondary;
            if (sum > MaxLayeredGain)
            {
                float scale = MaxLayeredGain / sum;
                primary *= scale;
                secondary *= scale;
            }
        }

        /// <summary>A landing sound's volume: the clamped config volume, <see cref="ChunkLandRatio"/> of it for a chunk.</summary>
        internal static float LandGain(float volume, bool chunk)
        {
            float clamped = ClampVolume(volume);
            return chunk ? clamped * ChunkLandRatio : clamped;
        }
    }

    /// <summary>
    /// Sliding-window budget for gib landing sounds (#1301 phase 2): at most
    /// <see cref="MaxPerWindow"/> admissions in any <see cref="WindowSeconds"/>, shared by chunks
    /// and recognizable pieces, of which chunks take at most <see cref="MaxChunksPerWindow"/>, so a
    /// chunk flood always leaves room for the recognizable pieces. Plain BCL, no allocation after
    /// construction.
    /// </summary>
    internal sealed class BloodFXGibSoundGate
    {
        internal const int MaxPerWindow = 6;
        internal const int MaxChunksPerWindow = 4;
        internal const double WindowSeconds = 1.0;

        // The last MaxPerWindow admissions, oldest at _next once the ring is full. No window ever
        // holds more than MaxPerWindow admissions, so the ring always holds every one still inside it.
        private readonly double[] _admitted = new double[MaxPerWindow];
        private readonly bool[] _chunk = new bool[MaxPerWindow];
        private int _next;
        private int _count;

        /// <summary>
        /// True (and counted) when fewer than six sounds were admitted in the last second and, for a
        /// chunk, fewer than four of them were chunks.
        /// </summary>
        internal bool TryAdmit(double now, bool chunk = false)
        {
            int inWindow = 0;
            int chunksInWindow = 0;
            for (int i = 0; i < _count; i++)
            {
                double admitted = _admitted[i];

                // A clock that went backwards (a restarted timer) restarts the window.
                if (now < admitted || now - admitted >= WindowSeconds)
                    continue;

                inWindow++;
                if (_chunk[i])
                    chunksInWindow++;
            }

            if (inWindow >= MaxPerWindow)
                return false;
            if (chunk && chunksInWindow >= MaxChunksPerWindow)
                return false;

            // The slot overwritten (the oldest) is outside the window: a full ring inside it refused above.
            _admitted[_next] = now;
            _chunk[_next] = chunk;
            _next = (_next + 1) % MaxPerWindow;
            if (_count < MaxPerWindow)
                _count++;
            return true;
        }

        internal void Clear()
        {
            _next = 0;
            _count = 0;
        }
    }

    /// <summary>
    /// One piece's "first landing" latch (#1301): armed when the piece is launched, fires once,
    /// then stays spent until the next launch. Disarming (settle, return to the pool) spends it
    /// without firing.
    /// </summary>
    internal struct BloodFXGibLaunchLatch
    {
        private bool _armed;

        internal bool IsArmed => _armed;

        internal void Arm()
        {
            _armed = true;
        }

        internal void Disarm()
        {
            _armed = false;
        }

        /// <summary>True exactly once per <see cref="Arm"/>.</summary>
        internal bool TryFire()
        {
            if (!_armed)
                return false;

            _armed = false;
            return true;
        }
    }
}
