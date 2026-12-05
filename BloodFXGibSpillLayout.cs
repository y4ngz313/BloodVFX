using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One chunk a Spill death throws, in world axes: <see cref="Offset"/> is metres from the
    /// launch origin, <see cref="Velocity"/> already includes the spill's inherited velocity and
    /// <see cref="Euler"/> is the initial rotation in degrees.
    /// </summary>
    internal readonly struct BloodFXGibSpillChunk
    {
        /// <summary>Index into the chunk prefab array.</summary>
        internal readonly int Variant;

        /// <summary>Spawn point, metres from the origin, world axes.</summary>
        internal readonly BloodFXGibVec3 Offset;

        /// <summary>Launch velocity, m/s, world axes, the inherited velocity included.</summary>
        internal readonly BloodFXGibVec3 Velocity;

        /// <summary>Angular velocity, rad/s.</summary>
        internal readonly BloodFXGibVec3 Spin;

        /// <summary>Initial rotation, Euler degrees.</summary>
        internal readonly BloodFXGibVec3 Euler;

        internal BloodFXGibSpillChunk(int variant, BloodFXGibVec3 offset, BloodFXGibVec3 velocity, BloodFXGibVec3 spin, BloodFXGibVec3 euler)
        {
            Variant = variant;
            Offset = offset;
            Velocity = velocity;
            Spin = spin;
            Euler = euler;
        }
    }

    /// <summary>
    /// Which chunks a Spill death throws and where from (#1414 S3). Unity-free and seeded like
    /// <see cref="BloodFXGibLayout"/>, so every peer that receives the same GibSpill.v1 lays out the
    /// same chunks and <c>tests/BloodFXGibRegression</c> proves it.
    ///
    /// <para>A spill throws half the host's chunk maximum, rounded up, at least
    /// <see cref="MinChunks"/>: a cosmetic splash, never a body's worth. Each chunk gets its
    /// variant, an azimuth in world axes (the anchor's yaw does not matter), a small jitter around
    /// the origin, a launch from its style's band, spin and an initial rotation. Mouth (the
    /// giant, the Earth Leviathan) drops them outward and down; Burst (the bloom) throws them
    /// outward and up. Speeds are sized for the game's gravity of -32 m/s², like the gib layout's.</para>
    /// </summary>
    internal static class BloodFXGibSpillLayout
    {
        /// <summary>Fewest chunks a spill throws.</summary>
        internal const int MinChunks = 3;

        /// <summary>Most chunks a spill throws: half the chunk cap, rounded up.</summary>
        internal const int MaxChunks = (BloodFXGibCounts.MaxChunksCap + 1) / 2;

        /// <summary>Fastest anchor velocity a spill inherits, m/s.</summary>
        internal const float MaxInheritedSpeed = 6f;

        /// <summary>Farthest the resolved anchor may sit from the place of death before the place of death is used.</summary>
        internal const float MaxAnchorDriftMetres = 6f;

        private const float MouthOutwardMin = 1.5f;
        private const float MouthOutwardMax = 3.5f;
        private const float MouthVerticalMin = -2.5f;
        private const float MouthVerticalMax = -0.5f;
        private const float MouthLateralJitter = 0.15f;
        private const float MouthVerticalJitter = 0.1f;

        private const float BurstOutwardMin = 2.5f;
        private const float BurstOutwardMax = 5f;
        private const float BurstVerticalMin = 2.5f;
        private const float BurstVerticalMax = 5.5f;
        private const float BurstLateralJitter = 0.2f;
        private const float BurstHeightMax = 0.4f;

        private const float MaxSpin = 14f;
        private const float FullTurnDegrees = 360f;
        private const float TwoPi = (float)(2.0 * Math.PI);

        /// <summary>
        /// The chunks a spill throws for the host's "Small Chunks Left" <paramref name="chunkMax"/>:
        /// the maximum clamped to 0..<see cref="BloodFXGibCounts.MaxChunksCap"/>, halved and
        /// rounded up, at least <see cref="MinChunks"/> (so at most <see cref="MaxChunks"/>).
        /// </summary>
        internal static int ChunkCount(int chunkMax)
        {
            int count = BloodFXGibCounts.MinFor(BloodFXGibCounts.ClampChunks(chunkMax));
            return count < MinChunks ? MinChunks : count;
        }

        /// <summary>
        /// Lays out <paramref name="spill"/>'s chunks into <paramref name="into"/> from 0 and returns
        /// how many it wrote: 0 without chunk prefabs (<paramref name="chunkVariants"/> at most 0),
        /// otherwise exactly <see cref="BloodFXGibSpill.ChunkCount"/>. The draw depends only on the
        /// seed, the style, the count and <paramref name="chunkVariants"/>; the spill's velocity is
        /// added to every chunk afterwards.
        /// </summary>
        internal static int Select(in BloodFXGibSpill spill, int chunkVariants, BloodFXGibSpillChunk[] into)
        {
            if (into == null || into.Length < MaxChunks)
                throw new ArgumentException($"Room for {MaxChunks} chunks is required.", nameof(into));
            if (chunkVariants <= 0)
                return 0;

            bool mouth = spill.Style == BloodFXGibSpillStyle.Mouth;
            float outwardMin = mouth ? MouthOutwardMin : BurstOutwardMin;
            float outwardMax = mouth ? MouthOutwardMax : BurstOutwardMax;
            float verticalMin = mouth ? MouthVerticalMin : BurstVerticalMin;
            float verticalMax = mouth ? MouthVerticalMax : BurstVerticalMax;
            float lateral = mouth ? MouthLateralJitter : BurstLateralJitter;
            float heightMin = mouth ? -MouthVerticalJitter : 0f;
            float heightMax = mouth ? MouthVerticalJitter : BurstHeightMax;
            BloodFXGibVec3 inherited = spill.Velocity;

            var random = new BloodFXGibRandom(spill.Seed);
            int count = spill.ChunkCount;
            for (int i = 0; i < count; i++)
            {
                int variant = random.Below(chunkVariants);
                float azimuth = random.Range(0f, TwoPi);
                float outward = random.Range(outwardMin, outwardMax);
                float vertical = random.Range(verticalMin, verticalMax);
                var offset = new BloodFXGibVec3(
                    random.Range(-lateral, lateral),
                    random.Range(heightMin, heightMax),
                    random.Range(-lateral, lateral));
                var velocity = new BloodFXGibVec3(
                    (float)Math.Sin(azimuth) * outward + inherited.X,
                    vertical + inherited.Y,
                    (float)Math.Cos(azimuth) * outward + inherited.Z);
                var spin = new BloodFXGibVec3(
                    random.Range(-MaxSpin, MaxSpin),
                    random.Range(-MaxSpin, MaxSpin),
                    random.Range(-MaxSpin, MaxSpin));
                var euler = new BloodFXGibVec3(
                    random.Range(0f, FullTurnDegrees),
                    random.Range(0f, FullTurnDegrees),
                    random.Range(0f, FullTurnDegrees));
                into[i] = new BloodFXGibSpillChunk(variant, offset, velocity, spin, euler);
            }

            return count;
        }

        /// <summary>
        /// Where the chunks launch from on this peer: the resolved anchor point when
        /// <paramref name="anchorFound"/> and it lies within <see cref="MaxAnchorDriftMetres"/> of
        /// the place of death, otherwise the place of death. That covers a giant already gone on
        /// this peer and a bloom still parked at its standby point, far below the map.
        /// </summary>
        internal static BloodFXGibVec3 Origin(
            bool anchorFound, in BloodFXGibVec3 anchorWorld, in BloodFXGibVec3 fallbackWorld, out bool usedAnchor)
        {
            usedAnchor = anchorFound
                && anchorWorld.IsFinite
                && BloodFXGibVec3.Distance(anchorWorld, fallbackWorld) <= MaxAnchorDriftMetres;
            return usedAnchor ? anchorWorld : fallbackWorld;
        }
    }
}
