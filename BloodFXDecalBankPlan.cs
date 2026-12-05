using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>How many decals of each prefab pool the decal bank keeps; see <see cref="BloodFXDecalBankPlan"/>.</summary>
    internal readonly struct BloodFXDecalBankQuota
    {
        internal readonly int Spots;
        internal readonly int Wall;
        internal readonly int Puddle;

        internal BloodFXDecalBankQuota(int spots, int wall, int puddle)
        {
            Spots = spots;
            Wall = wall;
            Puddle = puddle;
        }

        internal int Total => Spots + Wall + Puddle;
    }

    /// <summary>
    /// The decal bank's size (#1301 G4): one full gib death's decal share
    /// (<see cref="BloodFXGibDecalShare.ShareFor"/>), <see cref="DeathDecals"/> decals of a death's
    /// own spray and <see cref="Puddles"/> death puddles, split over the prefab pools the way the
    /// Director draws them. Plain BCL so the arithmetic is testable.
    ///
    /// <para>The gib's ring and wall pass and every death spray pick a wall prefab with the heavy
    /// tier's wall weight and a spots prefab otherwise; a gib piece's floor spot or wall smear is
    /// always a spots prefab. So the wall pool's quota is the wall-weighted share of the spray
    /// decals and the spots pool takes the rest of the splatter. A pool without prefabs hands its
    /// quota to the other, as the Director's prefab fallback does. Each pool's quota is spread
    /// evenly over its prefabs (each prefab is equally likely), the remainder on the first ones,
    /// so the per-prefab targets sum to exactly the quota. A target is also that prefab's cap.</para>
    /// </summary>
    internal static class BloodFXDecalBankPlan
    {
        /// <summary>Spray decals of a death's own splatter banked beyond the gib share.</summary>
        internal const int DeathDecals = 4;

        /// <summary>Death puddles banked: one per player death, four deaths' worth.</summary>
        internal const int Puddles = 4;

        /// <summary>
        /// Pool quotas at 'Max Wall And Floor Blood' <paramref name="worldDecalCap"/>. <paramref name="gibSprayDecals"/>
        /// is the most the gib's ring and wall pass may place, <paramref name="wallWeight"/> the chance
        /// a spray decal picks a wall prefab. Nothing is banked at cap 0 (no world blood at all) or
        /// for a pool without prefabs.
        /// </summary>
        internal static BloodFXDecalBankQuota Quotas(
            int worldDecalCap, int gibSprayDecals, float wallWeight, int spotsPrefabs, int wallPrefabs, int puddlePrefabs)
        {
            if (worldDecalCap <= 0)
                return default;

            int gibShare = BloodFXGibDecalShare.ShareFor(worldDecalCap);
            int splatter = gibShare + DeathDecals;
            int puddle = puddlePrefabs > 0 ? Puddles : 0;
            if (spotsPrefabs <= 0 && wallPrefabs <= 0)
                return new BloodFXDecalBankQuota(0, 0, puddle);
            if (wallPrefabs <= 0)
                return new BloodFXDecalBankQuota(splatter, 0, puddle);
            if (spotsPrefabs <= 0)
                return new BloodFXDecalBankQuota(0, splatter, puddle);

            int spray = Math.Min(gibShare, Math.Max(0, gibSprayDecals)) + DeathDecals;
            float weight = Math.Min(1f, Math.Max(0f, wallWeight));
            int wall = Math.Min(splatter, (int)Math.Floor(weight * spray + 0.5f));
            return new BloodFXDecalBankQuota(splatter - wall, wall, puddle);
        }

        /// <summary>Prefab <paramref name="index"/>'s even part of a pool quota over <paramref name="prefabCount"/> prefabs.</summary>
        internal static int Spread(int quota, int prefabCount, int index)
        {
            if (quota <= 0 || prefabCount <= 0 || index < 0 || index >= prefabCount)
                return 0;

            return quota / prefabCount + (index < quota % prefabCount ? 1 : 0);
        }
    }
}
