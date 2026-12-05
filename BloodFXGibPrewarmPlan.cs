namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// What the round-start gib prewarm (#1301 G4) banks on this machine. All zero when gib
    /// deaths are off here or the bundle has no complete gib kit.
    /// </summary>
    internal readonly struct BloodFXGibPrewarmTargets
    {
        /// <summary>Gib deaths can show here and the kit is complete: pieces and decals are banked.</summary>
        internal readonly bool Enabled;

        /// <summary>Plume pool instances.</summary>
        internal readonly int Plume;

        /// <summary>Routed gib AudioSources.</summary>
        internal readonly int Audio;

        /// <summary>Pre-built grabbable-head visuals.</summary>
        internal readonly int HeadVisual;

        internal BloodFXGibPrewarmTargets(bool enabled, int plume, int audio, int headVisual)
        {
            Enabled = enabled;
            Plume = plume;
            Audio = audio;
            HeadVisual = headVisual;
        }

        /// <summary>The warm draw plays one plume instance only when a plume is banked.</summary>
        internal bool DrawPlume => Plume > 0;

        /// <summary>The warm draw shows the head mesh (through the head visual) only when one is banked.</summary>
        internal bool DrawHead => HeadVisual > 0;
    }

    /// <summary>
    /// The round-start gib prewarm's numbers (#1301 G4). Plain BCL, so
    /// <c>tests/BloodFXGibRegression</c> proves the bank covers what the layout draws.
    ///
    /// <para><b>Pieces.</b> One blast at the caps draws every survivor category at most once (one
    /// variant each, so every variant banks one) and up to <see cref="BloodFXGibCounts.MaxChunksCap"/>
    /// chunks over the chunk variants. The layout draws each chunk's variant uniformly with
    /// replacement (<see cref="BloodFXGibLayout"/>), so the bank spreads the chunk cap evenly over
    /// the variants; a death that draws more of one variant than its share creates the extra
    /// through the pool's ordinary path, from a prefab that is already warm. The layout never draws
    /// a loose head, so no head piece is banked; the grabbable head visual warms the head mesh.</para>
    /// </summary>
    internal static class BloodFXGibPrewarmPlan
    {
        /// <summary>Plume pool size (<c>BloodFXGibParticles</c> builds exactly this many).</summary>
        internal const int PlumePoolSize = 2;

        /// <summary>Gib AudioSources the sound pool grows to (<c>BloodFXGibAudio</c>).</summary>
        internal const int AudioSourceCount = 8;

        /// <summary>Grabbable-head visuals kept ready: one death at a time builds one.</summary>
        internal const int HeadVisualCount = 1;

        internal static BloodFXGibPrewarmTargets Targets(bool gibDeaths, bool gibKit, bool plumeSetting, int plumePrefabs)
        {
            bool enabled = gibDeaths && gibKit;
            if (!enabled)
                return default;

            return new BloodFXGibPrewarmTargets(
                true,
                plumeSetting && plumePrefabs > 0 ? PlumePoolSize : 0,
                AudioSourceCount,
                HeadVisualCount);
        }

        /// <summary>
        /// Inactive pieces to keep banked for one prefab: <paramref name="variant"/> of
        /// <paramref name="category"/>, with <paramref name="variantCounts"/> prefabs per category
        /// (index = category value). 0 for a variant the kit does not have.
        /// </summary>
        internal static int PieceTarget(in BloodFXGibPrewarmTargets targets, int[] variantCounts, BloodFXGibCategory category, int variant)
        {
            int index = (int)category;
            if (!targets.Enabled || variantCounts == null || index >= variantCounts.Length)
                return 0;

            int variants = variantCounts[index];
            if (variant < 0 || variant >= variants)
                return 0;

            switch (category)
            {
                case BloodFXGibCategory.Head:
                    return 0;
                case BloodFXGibCategory.Chunk:
                    return ChunkTarget(variants);
                default:
                    return 1;
            }
        }

        /// <summary>
        /// Chunks banked per chunk variant: the chunk cap spread evenly over the variants, rounded
        /// up, so the chunk bank holds at least one full-cap blast's chunks (exactly, when the cap
        /// divides evenly).
        /// </summary>
        internal static int ChunkTarget(int chunkVariants)
        {
            // Bank matches blast draw: the chunk cap over the variants, rounded up.
            return chunkVariants <= 0 ? 0 : (BloodFXGibCounts.MaxChunksCap + chunkVariants - 1) / chunkVariants;
        }

        /// <summary>Instances to add so <paramref name="current"/> reaches <paramref name="target"/>; never negative.</summary>
        internal static int TopUp(int target, int current)
        {
            return target > current ? target - current : 0;
        }
    }
}
