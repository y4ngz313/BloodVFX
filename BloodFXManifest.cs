using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The sidecar manifest <c>y4ngz-bloodfx.manifest.json</c>: asset names per category. Plain
    /// BCL. Read by Unity's <c>JsonUtility</c> in the loader (public fields, [Serializable]) and by
    /// System.Text.Json in <c>tests/BloodFXGibRegression</c>; a key the file does not name keeps
    /// its empty default.
    /// </summary>
    [Serializable]
    internal sealed class BloodFXManifest
    {
        public int version = 0;
        public BloodFXManifestCategories categories = null;
    }

    [Serializable]
    internal sealed class BloodFXManifestCategories
    {
        public string[] burst = new string[0];
        public string[] chute = new string[0];
        public string[] spray = new string[0];
        public string[] wound = new string[0];
        public string[] wall = new string[0];
        public string[] spots = new string[0];
        public string[] body = new string[0];
        public string[] puddle = new string[0];
        public string[] vfx_spike = new string[0];

        // #1301 asset contract categories.
        public string[] gib_head = new string[0];
        public string[] gib_arm_l = new string[0];
        public string[] gib_arm_r = new string[0];
        public string[] gib_leg_l = new string[0];
        public string[] gib_leg_r = new string[0];
        public string[] gib_chunk = new string[0];
        public string[] footprint_l = new string[0];
        public string[] footprint_r = new string[0];

        // #1301 phase 2, optional: a bundle without them keeps working.
        public string[] gib_torso = new string[0];
        public string[] gib_pelvis = new string[0];
        public string[] mist = new string[0];
        public string[] sfx_gib_burst = new string[0];
        public string[] sfx_gib_land = new string[0];

        // #1301 G3, optional: the pack's VFX Graph blood plume at a gib burst.
        public string[] plume = new string[0];

        // #1439 W9-D1, optional: the creature wound set, four pack VFX Graphs: the arterial gush that
        // rides the bone, the slash fired along each cut, the drip under the gush and its floor splash.
        public string[] gush = new string[0];
        public string[] gush_slash = new string[0];
        public string[] gush_drip = new string[0];
        public string[] gush_splash = new string[0];
    }

    /// <summary>The optional phase-2 categories (#1301), as flags.</summary>
    [Flags]
    internal enum BloodFXOptionalCategories
    {
        None = 0,
        GibTorso = 1 << 0,
        GibPelvis = 1 << 1,
        Mist = 1 << 2,
        SfxGibBurst = 1 << 3,
        SfxGibLand = 1 << 4,
        Plume = 1 << 5,
        Gush = 1 << 6,
        GushSlash = 1 << 7,
        GushDrip = 1 << 8,
        GushSplash = 1 << 9
    }

    /// <summary>
    /// What the loader makes of a manifest's categories before it touches the bundle (#1301
    /// phase 2). Plain BCL.
    ///
    /// <para>The optional categories (torso, pelvis, mist, gib sounds, plume, the four wound graphs) may be absent: each absent
    /// or empty one gives exactly one Info line saying what goes without it. Absence is never a
    /// warning. A listed asset the bundle lacks, or a prefab the contract rejects, still warns in
    /// the loader as for every category.</para>
    /// </summary>
    internal sealed class BloodFXManifestPlan
    {
        private static readonly OptionalCategory[] Optional =
        {
            new OptionalCategory(BloodFXOptionalCategories.GibTorso, "gib_torso", "no torso pieces"),
            new OptionalCategory(BloodFXOptionalCategories.GibPelvis, "gib_pelvis", "no pelvis pieces"),
            new OptionalCategory(BloodFXOptionalCategories.Mist, "mist", "gib bursts play without the blood mist"),
            new OptionalCategory(BloodFXOptionalCategories.SfxGibBurst, "sfx_gib_burst", "gib bursts are silent"),
            new OptionalCategory(BloodFXOptionalCategories.SfxGibLand, "sfx_gib_land", "gib pieces land silently"),
            new OptionalCategory(BloodFXOptionalCategories.Plume, "plume", "gib bursts play without the blood plume"),
            new OptionalCategory(BloodFXOptionalCategories.Gush, "gush", "creature wounds are not drawn"),
            new OptionalCategory(BloodFXOptionalCategories.GushSlash, "gush_slash", "creature cuts play without the slash spray"),
            new OptionalCategory(BloodFXOptionalCategories.GushDrip, "gush_drip", "creature wounds play without the drip"),
            new OptionalCategory(BloodFXOptionalCategories.GushSplash, "gush_splash", "creature wounds play without the floor splash")
        };

        private readonly List<string> _infoLines = new List<string>(Optional.Length);

        private BloodFXManifestPlan()
        {
        }

        /// <summary>The optional categories the manifest lists at least one name for.</summary>
        internal BloodFXOptionalCategories Listed { get; private set; }

        /// <summary>The Info lines to log, in order: one per absent or empty optional category.</summary>
        internal IReadOnlyList<string> InfoLines => _infoLines;

        internal bool IsListed(BloodFXOptionalCategories category)
        {
            return (Listed & category) == category;
        }

        internal static BloodFXManifestPlan Describe(BloodFXManifestCategories categories)
        {
            var plan = new BloodFXManifestPlan();
            if (categories == null)
                categories = new BloodFXManifestCategories();

            for (int i = 0; i < Optional.Length; i++)
            {
                OptionalCategory optional = Optional[i];
                if (CountOf(NamesOf(categories, optional.Flag)) > 0)
                {
                    plan.Listed |= optional.Flag;
                    continue;
                }

                plan._infoLines.Add($"Optional category '{optional.Key}' absent: {optional.Without}.");
            }

            return plan;
        }

        private static string[] NamesOf(BloodFXManifestCategories categories, BloodFXOptionalCategories category)
        {
            switch (category)
            {
                case BloodFXOptionalCategories.GibTorso:
                    return categories.gib_torso;
                case BloodFXOptionalCategories.GibPelvis:
                    return categories.gib_pelvis;
                case BloodFXOptionalCategories.Mist:
                    return categories.mist;
                case BloodFXOptionalCategories.SfxGibBurst:
                    return categories.sfx_gib_burst;
                case BloodFXOptionalCategories.SfxGibLand:
                    return categories.sfx_gib_land;
                case BloodFXOptionalCategories.Plume:
                    return categories.plume;
                case BloodFXOptionalCategories.Gush:
                    return categories.gush;
                case BloodFXOptionalCategories.GushSlash:
                    return categories.gush_slash;
                case BloodFXOptionalCategories.GushDrip:
                    return categories.gush_drip;
                case BloodFXOptionalCategories.GushSplash:
                    return categories.gush_splash;
                default:
                    return null;
            }
        }

        /// <summary>Names that could name an asset: blank entries do not count.</summary>
        private static int CountOf(string[] names)
        {
            if (names == null)
                return 0;

            int count = 0;
            for (int i = 0; i < names.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(names[i]))
                    count++;
            }

            return count;
        }

        private readonly struct OptionalCategory
        {
            internal readonly BloodFXOptionalCategories Flag;
            internal readonly string Key;
            internal readonly string Without;

            internal OptionalCategory(BloodFXOptionalCategories flag, string key, string without)
            {
                Flag = flag;
                Key = key;
                Without = without;
            }
        }
    }

    /// <summary>
    /// The mist prefab contract (#1301 phase 2). Plain BCL. A mist is pure particles: at least one
    /// ParticleSystem and no script, because a pooled instance is played by the pool, never by its
    /// own code.
    /// </summary>
    internal static class BloodFXMistPrefabContract
    {
        /// <summary>Null when the prefab meets the contract, otherwise the violation, for the warning.</summary>
        internal static string FindViolation(int particleSystemCount, int scriptCount)
        {
            if (particleSystemCount <= 0)
                return "needs at least one ParticleSystem";
            if (scriptCount > 0)
                return $"carries {scriptCount} script component(s); a mist is particles only";

            return null;
        }
    }
}
