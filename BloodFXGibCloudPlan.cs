namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What the bigger blood cloud of one gib burst adds on top of the ordinary burst.</summary>
    internal readonly struct BloodFXGibCloud
    {
        /// <summary>Extra, scaled-up burst instances around the origin; 0 when no cloud plays.</summary>
        internal readonly int ExtraBursts;

        /// <summary>One mist instance at the origin.</summary>
        internal readonly bool Mist;

        internal BloodFXGibCloud(int extraBursts, bool mist)
        {
            ExtraBursts = extraBursts;
            Mist = mist;
        }

        internal bool IsEmpty => ExtraBursts == 0 && !Mist;
    }

    /// <summary>
    /// The bigger blood cloud of a gib burst (#1301 phase 2). Plain BCL; the director plays what
    /// it decides.
    ///
    /// <para>A gib burst in the viewer's range adds <see cref="MinExtraBursts"/> to
    /// <see cref="MaxExtraBursts"/> burst instances, each <see cref="MinScale"/> to
    /// <see cref="MaxScale"/> times the authored size and at most <see cref="MaxOffsetMetres"/>
    /// from the origin, plus one mist instance when the bundle has mist. At most one cloud plays
    /// per <see cref="MinIntervalSeconds"/>: a second gib inside that window gets only its
    /// ordinary burst, so a chain of blasts cannot recycle the cloud it is still showing. A burst
    /// out of range plays nothing and does not use up the window.</para>
    /// </summary>
    internal sealed class BloodFXGibCloudPlan
    {
        internal const int MinExtraBursts = 2;
        internal const int MaxExtraBursts = 3;
        internal const float MinScale = 1.3f;
        internal const float MaxScale = 1.8f;
        internal const float MaxOffsetMetres = 0.6f;
        internal const double MinIntervalSeconds = 0.25;

        private bool _played;
        private double _lastAt;

        /// <summary>
        /// The cloud for a gib burst at <paramref name="now"/>. <paramref name="roll"/> is uniform
        /// in [0, 1) and picks the number of extra bursts.
        /// </summary>
        internal BloodFXGibCloud Next(double now, bool inViewerRange, bool mistAvailable, float roll)
        {
            if (!inViewerRange)
                return default;

            // A clock that went backwards (a restarted timer) does not hold the window shut.
            if (_played && now >= _lastAt && now - _lastAt < MinIntervalSeconds)
                return default;

            _played = true;
            _lastAt = now;

            int span = MaxExtraBursts - MinExtraBursts + 1;
            int extra = MinExtraBursts + (int)(Clamp01(roll) * span);
            if (extra > MaxExtraBursts)
                extra = MaxExtraBursts;
            return new BloodFXGibCloud(extra, mistAvailable);
        }

        /// <summary>Size multiplier of one extra burst for a uniform roll in [0, 1).</summary>
        internal static float ScaleFor(float roll)
        {
            return MinScale + (MaxScale - MinScale) * Clamp01(roll);
        }

        private static float Clamp01(float value)
        {
            return value > 1f ? 1f : value > 0f ? value : 0f;
        }
    }
}
