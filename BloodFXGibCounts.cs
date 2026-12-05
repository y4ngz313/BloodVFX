namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// How many pieces a gib death may leave (#1301 phase 2). Plain BCL: the one source of the
    /// caps and the config defaults, read by the layout, the outcome codec and the config
    /// bindings alike.
    ///
    /// <para>A maximum <c>m</c> draws between <see cref="MinFor"/>(m) = ceil(m / 2) and m pieces;
    /// a blast draws every survivor kind the maximum allows and its chunks from the top half of
    /// that range, <see cref="BlastMinChunks"/>(m) to m. The host's maxima travel in every
    /// outcome, so every peer lays the same death out the same way.</para>
    /// </summary>
    internal static class BloodFXGibCounts
    {
        /// <summary>Most recognizable survivors one death can draw: every survivor category once.</summary>
        internal const int MaxSurvivorsCap = 6;

        /// <summary>Most small chunks one death can draw.</summary>
        internal const int MaxChunksCap = 16;

        /// <summary>"Big Pieces Left" default: 3 to 6 survivors, all 6 in a blast.</summary>
        internal const int DefaultMaxSurvivors = 6;

        /// <summary>"Small Chunks Left" default: 7 to 14 chunks, 11 to 14 in a blast.</summary>
        internal const int DefaultMaxChunks = 14;

        internal static int ClampSurvivors(int max)
        {
            return Clamp(max, MaxSurvivorsCap);
        }

        internal static int ClampChunks(int max)
        {
            return Clamp(max, MaxChunksCap);
        }

        /// <summary>The fewest pieces a maximum draws: half of it, rounded up (0 for 0).</summary>
        internal static int MinFor(int max)
        {
            return max <= 0 ? 0 : (max + 1) / 2;
        }

        /// <summary>
        /// The fewest chunks a blast draws from a maximum: the lower bound of the top half of
        /// [<see cref="MinFor"/>(max), max], rounded up (0 for 0). 12 gives 9-12, 14 gives 11-14.
        /// </summary>
        internal static int BlastMinChunks(int max)
        {
            return max <= 0 ? 0 : (MinFor(max) + max + 1) / 2;
        }

        private static int Clamp(int max, int cap)
        {
            return max < 0 ? 0 : max > cap ? cap : max;
        }
    }
}
