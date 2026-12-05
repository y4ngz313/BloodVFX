using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The manifest categories of gib pieces (#1301). Values are on the wire (GibSnapshot.v1), so
    /// new categories are only ever appended. Head stays a category for asset indexing (the
    /// grabbable head object uses the gib_head prefabs) but the layout never draws it as a loose
    /// piece.
    /// </summary>
    internal enum BloodFXGibCategory : byte
    {
        Head = 0,
        ArmLeft = 1,
        ArmRight = 2,
        LegLeft = 3,
        LegRight = 4,
        Chunk = 5,
        Torso = 6,
        Pelvis = 7
    }

    /// <summary>
    /// One piece a gib death launches, in the victim's body frame: +X the victim's right, +Y up,
    /// +Z the way they faced, origin at their feet.
    /// </summary>
    internal readonly struct BloodFXGibPieceSpec
    {
        internal readonly BloodFXGibCategory Category;

        /// <summary>Index into that category's prefab array.</summary>
        internal readonly int Variant;

        /// <summary>Spawn point, metres from the feet.</summary>
        internal readonly BloodFXGibVec3 Offset;

        /// <summary>Launch velocity, m/s, before the inherited share of the body's own motion.</summary>
        internal readonly BloodFXGibVec3 Velocity;

        /// <summary>Angular velocity, rad/s.</summary>
        internal readonly BloodFXGibVec3 Spin;

        internal BloodFXGibPieceSpec(
            BloodFXGibCategory category, int variant, BloodFXGibVec3 offset, BloodFXGibVec3 velocity, BloodFXGibVec3 spin)
        {
            Category = category;
            Variant = variant;
            Offset = offset;
            Velocity = velocity;
            Spin = spin;
        }
    }

    /// <summary>
    /// Deterministic xorshift32 for the gib layout. System.Random's sequence is a runtime detail;
    /// this one is fixed here, so every peer lays a seed out the same way.
    /// </summary>
    internal struct BloodFXGibRandom
    {
        private const uint ZeroStateReplacement = 0x9E3779B9u;

        private uint _state;

        internal BloodFXGibRandom(uint seed)
        {
            // Mix first: neighbouring seeds must not start neighbouring sequences.
            uint x = BloodFXGibRoll.Mix(seed);
            _state = x != 0u ? x : ZeroStateReplacement;
        }

        internal uint NextUInt()
        {
            uint x = _state;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            _state = x;
            return x;
        }

        /// <summary>Uniform in [0, 1).</summary>
        internal float NextFloat()
        {
            return (NextUInt() >> 8) * (1f / 16777216f);
        }

        internal float Range(float min, float max)
        {
            return min + (max - min) * NextFloat();
        }

        /// <summary>Uniform in [0, <paramref name="count"/>); 0 when count is at most 1.</summary>
        internal int Below(int count)
        {
            return count <= 1 ? 0 : (int)(NextUInt() % (uint)count);
        }

        /// <summary>Uniform in [<paramref name="min"/>, <paramref name="max"/>], both inclusive.</summary>
        internal int Between(int min, int max)
        {
            return min + Below(max - min + 1);
        }
    }

    /// <summary>
    /// Which pieces a gib death leaves and how they fly (#1301). Unity-free and seeded, so
    /// <c>tests/BloodFXGibRegression</c> proves determinism and bounds, and every peer that
    /// receives the same outcome lays out the same pieces.
    ///
    /// <para>Recognizable survivors are drawn from the survivor categories that have prefabs
    /// (left/right arm, left/right leg, torso, pelvis; never the head, never two of one), between
    /// half (rounded up) and the host's survivor maximum. Chunks, when chunk prefabs exist, number
    /// between half (rounded up) and the host's chunk maximum (<see cref="BloodFXGibCounts"/>). A
    /// blast takes the host's survivor maximum outright and draws its chunks from the top half of
    /// that range. Each piece gets its variant, a jittered anchor on the body and a launch
    /// velocity from the seed. A category without prefabs is simply never drawn; fewer available
    /// survivor categories than the draw gives fewer survivors, never a substitute.</para>
    ///
    /// <para>Launch speeds are sized for the game's gravity of -32 m/s² (PhysicsManager), about
    /// three times Earth's: an upward 6 m/s peaks 0.56 m higher after 0.19 s, so pieces land
    /// within a few metres instead of hanging in the air.</para>
    /// </summary>
    internal static class BloodFXGibLayout
    {
        internal const int CategoryCount = 8;
        internal const int MaxPieces = BloodFXGibCounts.MaxSurvivorsCap + BloodFXGibCounts.MaxChunksCap;

        /// <summary>The categories a survivor may come from, in draw order before the shuffle.</summary>
        private static readonly BloodFXGibCategory[] SurvivorCategories =
        {
            BloodFXGibCategory.ArmLeft,
            BloodFXGibCategory.ArmRight,
            BloodFXGibCategory.LegLeft,
            BloodFXGibCategory.LegRight,
            BloodFXGibCategory.Torso,
            BloodFXGibCategory.Pelvis
        };

        /// <summary>Share of the body's velocity every piece inherits, and its cap (m/s).</summary>
        internal const float InheritedFraction = 0.35f;
        internal const float MaxInheritedSpeed = 6f;

        // Anchors on a standing vanilla player, metres from the feet (the player root). Measured
        // offline from Player.prefab, rig composed with its scale (#1301): hip about 1.17 m,
        // shoulders about 2.0 m, head bone 2.13-2.51 m; the phase-2 bundle's pieces are legs
        // 1.35-1.36 m, arms 1.00 m and head 0.55 m long, each centred on its pivot. Each anchor is
        // the piece's centre; a leg's bottom stays at or above the feet even at the lowest jitter
        // (0.72 - 0.68 - 0.04). Left is the body's -X (the rig's .L bones sit at negative local x,
        // e.g. thigh.L -0.131 on the ragdoll root).
        internal const float HeadHeight = 2.30f;
        internal const float ArmHeight = 1.50f;
        internal const float ArmLateral = 0.36f;
        internal const float LegHeight = 0.72f;
        internal const float LegLateral = 0.16f;
        internal const float ChunkHeight = 1.65f;

        // Phase 2: the trunk between the shoulders (about 2.0 m) and the hip (about 1.17 m) is the
        // torso, centred just above the arm anchor; the pelvis sits at the hip, below the top of
        // the legs (leg anchor 0.72 m plus half a 1.36 m leg is 1.40 m, hip bone about 1.17 m).
        internal const float TorsoHeight = 1.58f;
        internal const float PelvisHeight = 1.22f;

        internal const float AnchorJitter = 0.04f;
        internal const float ChunkLateralSpread = 0.22f;
        internal const float ChunkVerticalSpread = 0.3f;

        private const float SurvivorOutwardMin = 2.5f;
        private const float SurvivorOutwardMax = 5f;
        private const float SurvivorUpMin = 4.5f;
        private const float SurvivorUpMax = 7.5f;
        private const float ChunkOutwardMin = 3f;
        private const float ChunkOutwardMax = 6.5f;
        private const float ChunkUpMin = 5f;
        private const float ChunkUpMax = 9f;

        // How far a limb may veer forward or back from straight sideways, as a share of sideways.
        private const float LimbForwardVeer = 0.6f;
        private const float MaxSpin = 14f;
        private const float TwoPi = (float)(2.0 * Math.PI);

        /// <summary>Fastest launch speed a piece can get from the layout alone (before inheritance).</summary>
        internal static float MaxLaunchSpeed =>
            (float)Math.Sqrt(ChunkOutwardMax * ChunkOutwardMax + ChunkUpMax * ChunkUpMax);

        /// <summary>
        /// Lays out the pieces for <paramref name="seed"/>. <paramref name="variantCounts"/> holds
        /// the number of prefabs per <see cref="BloodFXGibCategory"/> (index = category value).
        /// <paramref name="maxSurvivors"/> and <paramref name="maxChunks"/> are the host's maxima,
        /// clamped to <see cref="BloodFXGibCounts"/>' caps. A <paramref name="blast"/> death
        /// (<see cref="BloodFXGibBlast.IsBlast"/>) lays out every survivor the maximum allows and
        /// <see cref="BloodFXGibCounts.BlastMinChunks"/> to the maximum chunks; any other death
        /// draws both between half the maximum, rounded up, and the maximum. Fills
        /// <paramref name="into"/> from 0 and returns how many pieces it wrote (at most
        /// <see cref="MaxPieces"/>): survivors first, then chunks.
        /// </summary>
        internal static int Select(uint seed, int[] variantCounts, int maxSurvivors, int maxChunks, BloodFXGibPieceSpec[] into, bool blast = false)
        {
            if (variantCounts == null || variantCounts.Length < CategoryCount)
                throw new ArgumentException("One variant count per gib category is required.", nameof(variantCounts));
            if (into == null || into.Length < MaxPieces)
                throw new ArgumentException($"Room for {MaxPieces} pieces is required.", nameof(into));

            var random = new BloodFXGibRandom(seed);

            Span<int> order = stackalloc int[BloodFXGibCounts.MaxSurvivorsCap];
            int available = 0;
            for (int i = 0; i < SurvivorCategories.Length; i++)
            {
                int category = (int)SurvivorCategories[i];
                if (variantCounts[category] > 0)
                    order[available++] = category;
            }

            for (int i = available - 1; i > 0; i--)
            {
                int j = random.Below(i + 1);
                int swap = order[i];
                order[i] = order[j];
                order[j] = swap;
            }

            int survivorMax = BloodFXGibCounts.ClampSurvivors(maxSurvivors);
            int chunkMax = BloodFXGibCounts.ClampChunks(maxChunks);
            int survivors = blast
                ? Math.Min(available, survivorMax)
                : Math.Min(available, random.Between(BloodFXGibCounts.MinFor(survivorMax), survivorMax));
            int chunkVariants = variantCounts[(int)BloodFXGibCategory.Chunk];
            int chunkMin = blast ? BloodFXGibCounts.BlastMinChunks(chunkMax) : BloodFXGibCounts.MinFor(chunkMax);
            int chunks = chunkVariants > 0 ? random.Between(chunkMin, chunkMax) : 0;

            int count = 0;
            for (int i = 0; i < survivors; i++)
            {
                var category = (BloodFXGibCategory)order[i];
                into[count++] = Survivor(category, variantCounts[order[i]], ref random);
            }

            for (int i = 0; i < chunks; i++)
                into[count++] = Chunk(chunkVariants, ref random);

            return count;
        }

        /// <summary>The share of the body's own motion every piece inherits: 35%, at most 6 m/s.</summary>
        internal static BloodFXGibVec3 InheritedVelocity(in BloodFXGibVec3 bodyVelocity)
        {
            return bodyVelocity.Scale(InheritedFraction).ClampMagnitude(MaxInheritedSpeed);
        }

        /// <summary>Where <paramref name="category"/> sits on a standing body, before jitter.</summary>
        internal static BloodFXGibVec3 AnchorOf(BloodFXGibCategory category)
        {
            switch (category)
            {
                case BloodFXGibCategory.Head:
                    return new BloodFXGibVec3(0f, HeadHeight, 0f);
                case BloodFXGibCategory.ArmLeft:
                    return new BloodFXGibVec3(-ArmLateral, ArmHeight, 0f);
                case BloodFXGibCategory.ArmRight:
                    return new BloodFXGibVec3(ArmLateral, ArmHeight, 0f);
                case BloodFXGibCategory.LegLeft:
                    return new BloodFXGibVec3(-LegLateral, LegHeight, 0f);
                case BloodFXGibCategory.LegRight:
                    return new BloodFXGibVec3(LegLateral, LegHeight, 0f);
                case BloodFXGibCategory.Torso:
                    return new BloodFXGibVec3(0f, TorsoHeight, 0f);
                case BloodFXGibCategory.Pelvis:
                    return new BloodFXGibVec3(0f, PelvisHeight, 0f);
                default:
                    return new BloodFXGibVec3(0f, ChunkHeight, 0f);
            }
        }

        private static BloodFXGibPieceSpec Survivor(BloodFXGibCategory category, int variants, ref BloodFXGibRandom random)
        {
            int variant = random.Below(variants);
            BloodFXGibVec3 anchor = AnchorOf(category);
            var offset = new BloodFXGibVec3(
                anchor.X + random.Range(-AnchorJitter, AnchorJitter),
                anchor.Y + random.Range(-AnchorJitter, AnchorJitter),
                anchor.Z + random.Range(-AnchorJitter, AnchorJitter));

            // Limbs fly out to their own side; the trunk pieces (and the head) may go any way.
            float outX;
            float outZ;
            if (anchor.X == 0f)
            {
                float angle = random.Range(0f, TwoPi);
                outX = (float)Math.Sin(angle);
                outZ = (float)Math.Cos(angle);
            }
            else
            {
                outX = anchor.X > 0f ? 1f : -1f;
                outZ = random.Range(-LimbForwardVeer, LimbForwardVeer);
            }

            float outward = random.Range(SurvivorOutwardMin, SurvivorOutwardMax);
            float up = random.Range(SurvivorUpMin, SurvivorUpMax);
            return new BloodFXGibPieceSpec(category, variant, offset, Launch(outX, outZ, outward, up), Spin(ref random));
        }

        private static BloodFXGibPieceSpec Chunk(int variants, ref BloodFXGibRandom random)
        {
            int variant = random.Below(variants);
            float x = random.Range(-ChunkLateralSpread, ChunkLateralSpread);
            float z = random.Range(-ChunkLateralSpread, ChunkLateralSpread);
            var offset = new BloodFXGibVec3(x, ChunkHeight + random.Range(-ChunkVerticalSpread, ChunkVerticalSpread), z);

            // Outward from the body axis through the spawn point; straight out of the centre goes any way.
            float outX = x;
            float outZ = z;
            if (outX * outX + outZ * outZ < 0.0001f)
            {
                float angle = random.Range(0f, TwoPi);
                outX = (float)Math.Sin(angle);
                outZ = (float)Math.Cos(angle);
            }

            float outward = random.Range(ChunkOutwardMin, ChunkOutwardMax);
            float up = random.Range(ChunkUpMin, ChunkUpMax);
            return new BloodFXGibPieceSpec(BloodFXGibCategory.Chunk, variant, offset, Launch(outX, outZ, outward, up), Spin(ref random));
        }

        private static BloodFXGibVec3 Launch(float outX, float outZ, float outward, float up)
        {
            float length = (float)Math.Sqrt(outX * outX + outZ * outZ);
            float scale = length > 0f ? outward / length : 0f;
            return new BloodFXGibVec3(outX * scale, up, outZ * scale);
        }

        private static BloodFXGibVec3 Spin(ref BloodFXGibRandom random)
        {
            return new BloodFXGibVec3(
                random.Range(-MaxSpin, MaxSpin),
                random.Range(-MaxSpin, MaxSpin),
                random.Range(-MaxSpin, MaxSpin));
        }
    }
}
