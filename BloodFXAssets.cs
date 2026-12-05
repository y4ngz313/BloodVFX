using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using UnityEngine;
using UnityEngine.VFX;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Lazy bundle + manifest loader and particle pool for the blood VFX system.
    /// Asset names come from the sidecar manifest; only the category keys are known to code.
    /// </summary>
    public static class BloodFXAssets
    {
        // NOT ".lethalbundle": LethalLevelLoader auto-loads every *.lethalbundle in the
        // plugins folder, which double-loads this bundle and makes our own
        // AssetBundle.LoadFromFile return null. The extension IS the mechanism.
        internal const string BundleFileName = "y4ngz-bloodfx.bundle";
        internal const string ManifestFileName = "y4ngz-bloodfx.manifest.json";

        // Eight: one gib burst plays its own heavy burst plus up to three cloud bursts, on top of
        // the death's burst, without recycling an instance it is still showing (#1301 phase 2).
        internal const int BurstPoolSize = 8;
        internal const int SprayPoolSize = 4;
        internal const int MistPoolSize = 2;

        private const string PoolRootName = "Y4NGZCompany_BloodFXPool";
        private const string DecalRootName = "Y4NGZCompany_BloodFXDecals";

        private static bool _loaded;
        private static AssetBundle _bundle;

        private static GameObject[] _burstPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _chutePrefabs = Array.Empty<GameObject>();
        private static GameObject[] _sprayPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _woundPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _wallPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _spotsPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _bodyPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _puddlePrefabs = Array.Empty<GameObject>();
        private static GameObject[] _vfxSpikePrefabs = Array.Empty<GameObject>();

        // #1301 gib and footprint categories. Every prefab here already passed its contract check.
        private static GameObject[] _gibHeadPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gibArmLeftPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gibArmRightPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gibLegLeftPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gibLegRightPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gibChunkPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _footprintLeftPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _footprintRightPrefabs = Array.Empty<GameObject>();

        // #1301 phase 2, optional categories: empty when the manifest does not list them.
        private static GameObject[] _gibTorsoPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gibPelvisPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _mistPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _plumePrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gushPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gushSlashPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gushDripPrefabs = Array.Empty<GameObject>();
        private static GameObject[] _gushSplashPrefabs = Array.Empty<GameObject>();
        private static AudioClip[] _gibBurstClips = Array.Empty<AudioClip>();
        private static AudioClip[] _gibLandClips = Array.Empty<AudioClip>();

        private static Transform _poolRoot;
        private static Transform _decalRoot;
        private static PooledParticle[] _burstPool = Array.Empty<PooledParticle>();
        private static PooledParticle[] _sprayPool = Array.Empty<PooledParticle>();
        private static PooledParticle[] _mistPool = Array.Empty<PooledParticle>();
        private static int _burstCursor;
        private static int _sprayCursor;
        private static int _mistCursor;

        public static bool IsAvailable
        {
            get
            {
                EnsureLoaded();
                return _bundle != null && _wallPrefabs.Length + _spotsPrefabs.Length > 0;
            }
        }

        /// <summary>
        /// The bundle load has run (it may have failed), so <see cref="IsAvailable"/> no longer opens
        /// it. Never loads. Lets the creature prewarm (#1439 W10-1) tell whether its request opened it.
        /// </summary>
        internal static bool IsLoaded => _loaded;

        /// <summary>
        /// Every prefab in the manifest's chute category. The sustained driver instantiates the
        /// small set once per finisher so a stream and its dripping accent can run together.
        /// </summary>
        internal static GameObject[] ChutePrefabs
        {
            get
            {
                EnsureLoaded();
                return _chutePrefabs;
            }
        }

        internal static GameObject WallPrefab => Pick(_wallPrefabs);
        internal static GameObject SpotsPrefab => Pick(_spotsPrefabs);
        internal static GameObject WoundPrefab => Pick(_woundPrefabs);
        internal static GameObject BodyPrefab => Pick(_bodyPrefabs);
        internal static GameObject PuddlePrefab => Pick(_puddlePrefabs);

        public static bool HasBodyPrefabs => _bodyPrefabs.Length > 0;

        /// <summary>
        /// A complete gib kit loaded and valid: head, both arms, both legs, and at least one chunk
        /// (#1301). Loads the bundle on first use. Announced to the host as the Gib capability.
        /// </summary>
        internal static bool HasGibAssets
        {
            get
            {
                EnsureLoaded();
                return BloodFXGibPrefabContract.IsCompleteKit(
                    _gibHeadPrefabs.Length,
                    _gibArmLeftPrefabs.Length,
                    _gibArmRightPrefabs.Length,
                    _gibLegLeftPrefabs.Length,
                    _gibLegRightPrefabs.Length,
                    _gibChunkPrefabs.Length);
            }
        }

        /// <summary>
        /// Left and right footprint decals loaded and valid (#1301). Loads the bundle on first use.
        /// Announced to the host as the Footprint capability.
        /// </summary>
        internal static bool HasFootprintAssets
        {
            get
            {
                EnsureLoaded();
                return _footprintLeftPrefabs.Length > 0 && _footprintRightPrefabs.Length > 0;
            }
        }

        // Category accessors (#1301). Each loads the bundle first. The arrays are the loader's
        // own: read them, never write them.
        internal static GameObject[] GibHeadPrefabs { get { EnsureLoaded(); return _gibHeadPrefabs; } }
        internal static GameObject[] GibArmLeftPrefabs { get { EnsureLoaded(); return _gibArmLeftPrefabs; } }
        internal static GameObject[] GibArmRightPrefabs { get { EnsureLoaded(); return _gibArmRightPrefabs; } }
        internal static GameObject[] GibLegLeftPrefabs { get { EnsureLoaded(); return _gibLegLeftPrefabs; } }
        internal static GameObject[] GibLegRightPrefabs { get { EnsureLoaded(); return _gibLegRightPrefabs; } }
        internal static GameObject[] GibChunkPrefabs { get { EnsureLoaded(); return _gibChunkPrefabs; } }
        internal static GameObject[] FootprintLeftPrefabs { get { EnsureLoaded(); return _footprintLeftPrefabs; } }
        internal static GameObject[] FootprintRightPrefabs { get { EnsureLoaded(); return _footprintRightPrefabs; } }
        internal static GameObject[] GibTorsoPrefabs { get { EnsureLoaded(); return _gibTorsoPrefabs; } }
        internal static GameObject[] GibPelvisPrefabs { get { EnsureLoaded(); return _gibPelvisPrefabs; } }
        internal static AudioClip[] GibBurstClips { get { EnsureLoaded(); return _gibBurstClips; } }
        internal static AudioClip[] GibLandClips { get { EnsureLoaded(); return _gibLandClips; } }
        internal static GameObject[] PlumePrefabs { get { EnsureLoaded(); return _plumePrefabs; } }
        internal static GameObject[] GushPrefabs { get { EnsureLoaded(); return _gushPrefabs; } }
        internal static GameObject[] GushSlashPrefabs { get { EnsureLoaded(); return _gushSlashPrefabs; } }
        internal static GameObject[] GushDripPrefabs { get { EnsureLoaded(); return _gushDripPrefabs; } }
        internal static GameObject[] GushSplashPrefabs { get { EnsureLoaded(); return _gushSplashPrefabs; } }

        // #1301 G4: the decal pools the Director picks from, for BloodFXDecalBank's per-prefab targets.
        internal static GameObject[] SpotsPrefabs { get { EnsureLoaded(); return _spotsPrefabs; } }
        internal static GameObject[] WallPrefabs { get { EnsureLoaded(); return _wallPrefabs; } }
        internal static GameObject[] PuddlePrefabs { get { EnsureLoaded(); return _puddlePrefabs; } }

        /// <summary>The bundle has a valid mist prefab, so <see cref="TakeMist"/> returns an instance.</summary>
        internal static bool HasMist
        {
            get
            {
                EnsureLoaded();
                return _mistPool.Length > 0;
            }
        }

        /// <summary>Container every world/body decal is parented under. Recreated if the scene unloaded it.</summary>
        internal static Transform DecalRoot
        {
            get
            {
                if (_decalRoot == null)
                {
                    var go = new GameObject(DecalRootName);
                    _decalRoot = go.transform;
                }

                return _decalRoot;
            }
        }

        /// <summary>Round-robin burst instance. Never destroyed; reused for the whole session.</summary>
        internal static PooledParticle TakeBurst()
        {
            EnsureLoaded();
            if (_burstPool.Length == 0)
                return null;

            PooledParticle taken = _burstPool[_burstCursor];
            _burstCursor = (_burstCursor + 1) % _burstPool.Length;
            return taken;
        }

        /// <summary>Round-robin spray instance. Never destroyed; reused for the whole session.</summary>
        internal static PooledParticle TakeSpray()
        {
            EnsureLoaded();
            if (_sprayPool.Length == 0)
                return null;

            PooledParticle taken = _sprayPool[_sprayCursor];
            _sprayCursor = (_sprayCursor + 1) % _sprayPool.Length;
            return taken;
        }

        /// <summary>Round-robin mist instance (#1301 phase 2). Null when the bundle has no mist.</summary>
        internal static PooledParticle TakeMist()
        {
            EnsureLoaded();
            if (_mistPool.Length == 0)
                return null;

            PooledParticle taken = _mistPool[_mistCursor];
            _mistCursor = (_mistCursor + 1) % _mistPool.Length;
            return taken;
        }

        private static GameObject Pick(GameObject[] pool)
        {
            EnsureLoaded();
            return pool.Length == 0 ? null : pool[UnityEngine.Random.Range(0, pool.Length)];
        }

        // ------------------------------------------------------------------ load

        private static void EnsureLoaded()
        {
            if (_loaded)
                return;

            _loaded = true;

            if (!TryLoadManifest(out BloodFXManifest manifest, out string manifestReason))
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] Manifest '{ManifestFileName}' unavailable ({manifestReason}); blood VFX disabled.");
                return;
            }

            _bundle = FindLoadedBundle(manifest);
            if (_bundle == null)
            {
                string bundlePath = ResolveRuntimeAssetPath(BundleFileName);
                if (string.IsNullOrWhiteSpace(bundlePath))
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        $"[Y4NGZCompany.BloodFX] Bundle '{BundleFileName}' was not found next to the plugin; blood VFX disabled.");
                    return;
                }

                _bundle = AssetBundle.LoadFromFile(bundlePath);
                if (_bundle == null)
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        $"[Y4NGZCompany.BloodFX] AssetBundle.LoadFromFile returned null for '{bundlePath}'; blood VFX disabled.");
                    return;
                }

                BloodFXBootstrap.Log?.LogInfo($"[Y4NGZCompany.BloodFX] Loaded blood VFX bundle from '{bundlePath}'.");
            }

            BloodFXManifestCategories categories = manifest.categories ?? new BloodFXManifestCategories();
            _burstPrefabs = LoadCategory(categories.burst, "burst");
            _chutePrefabs = LoadCategory(categories.chute, "chute");
            _sprayPrefabs = LoadCategory(categories.spray, "spray");
            _woundPrefabs = LoadCategory(categories.wound, "wound");
            _wallPrefabs = LoadCategory(categories.wall, "wall");
            _spotsPrefabs = LoadCategory(categories.spots, "spots");
            _bodyPrefabs = LoadCategory(categories.body, "body");
            _puddlePrefabs = LoadCategory(categories.puddle, "puddle");
            BloodFXBloodShine.Capture(_wallPrefabs, _spotsPrefabs, _puddlePrefabs, _bodyPrefabs);
            _vfxSpikePrefabs = LoadCategory(categories.vfx_spike, "vfx_spike");
            _gibHeadPrefabs = LoadGibCategory(categories.gib_head, "gib_head");
            _gibArmLeftPrefabs = LoadGibCategory(categories.gib_arm_l, "gib_arm_l");
            _gibArmRightPrefabs = LoadGibCategory(categories.gib_arm_r, "gib_arm_r");
            _gibLegLeftPrefabs = LoadGibCategory(categories.gib_leg_l, "gib_leg_l");
            _gibLegRightPrefabs = LoadGibCategory(categories.gib_leg_r, "gib_leg_r");
            _gibChunkPrefabs = LoadGibCategory(categories.gib_chunk, "gib_chunk");
            _footprintLeftPrefabs = LoadFootprintCategory(categories.footprint_l, "footprint_l");
            _footprintRightPrefabs = LoadFootprintCategory(categories.footprint_r, "footprint_r");

            // #1301 phase 2: optional categories. An absent one logs one Info line and loads
            // nothing; a listed one loads and warns like every other category.
            BloodFXManifestPlan plan = BloodFXManifestPlan.Describe(categories);
            for (int i = 0; i < plan.InfoLines.Count; i++)
                BloodFXBootstrap.Log?.LogInfo("[Y4NGZCompany.BloodFX] " + plan.InfoLines[i]);

            _gibTorsoPrefabs = plan.IsListed(BloodFXOptionalCategories.GibTorso)
                ? LoadGibCategory(categories.gib_torso, "gib_torso")
                : Array.Empty<GameObject>();
            _gibPelvisPrefabs = plan.IsListed(BloodFXOptionalCategories.GibPelvis)
                ? LoadGibCategory(categories.gib_pelvis, "gib_pelvis")
                : Array.Empty<GameObject>();
            _mistPrefabs = plan.IsListed(BloodFXOptionalCategories.Mist)
                ? KeepValid(LoadCategory(categories.mist, "mist"), "mist", DescribeMistViolation)
                : Array.Empty<GameObject>();
            _gibBurstClips = plan.IsListed(BloodFXOptionalCategories.SfxGibBurst)
                ? LoadNamed<AudioClip>(categories.sfx_gib_burst, "sfx_gib_burst")
                : Array.Empty<AudioClip>();
            _gibLandClips = plan.IsListed(BloodFXOptionalCategories.SfxGibLand)
                ? LoadNamed<AudioClip>(categories.sfx_gib_land, "sfx_gib_land")
                : Array.Empty<AudioClip>();
            _plumePrefabs = plan.IsListed(BloodFXOptionalCategories.Plume)
                ? KeepValid(LoadCategory(categories.plume, "plume"), "plume", DescribeGraphViolation)
                : Array.Empty<GameObject>();
            _gushPrefabs = LoadWoundGraphs(plan, BloodFXOptionalCategories.Gush, categories.gush, "gush");
            _gushSlashPrefabs = LoadWoundGraphs(plan, BloodFXOptionalCategories.GushSlash, categories.gush_slash, "gush_slash");
            _gushDripPrefabs = LoadWoundGraphs(plan, BloodFXOptionalCategories.GushDrip, categories.gush_drip, "gush_drip");
            _gushSplashPrefabs = LoadWoundGraphs(plan, BloodFXOptionalCategories.GushSplash, categories.gush_splash, "gush_splash");

            BuildPools();

            bool gibKit = BloodFXGibPrefabContract.IsCompleteKit(
                _gibHeadPrefabs.Length,
                _gibArmLeftPrefabs.Length,
                _gibArmRightPrefabs.Length,
                _gibLegLeftPrefabs.Length,
                _gibLegRightPrefabs.Length,
                _gibChunkPrefabs.Length);
            bool footprintPair = _footprintLeftPrefabs.Length > 0 && _footprintRightPrefabs.Length > 0;

            BloodFXBootstrap.Log?.LogInfo(
                "[Y4NGZCompany.BloodFX] Assets ready: " +
                $"burst={_burstPrefabs.Length}, chute={_chutePrefabs.Length}, " +
                $"spray={_sprayPrefabs.Length}, wound={_woundPrefabs.Length}, " +
                $"wall={_wallPrefabs.Length}, spots={_spotsPrefabs.Length}, " +
                $"body={_bodyPrefabs.Length}, puddle={_puddlePrefabs.Length}, " +
                $"vfxSpike={_vfxSpikePrefabs.Length}, " +
                $"gibHead={_gibHeadPrefabs.Length}, gibArmL={_gibArmLeftPrefabs.Length}, " +
                $"gibArmR={_gibArmRightPrefabs.Length}, gibLegL={_gibLegLeftPrefabs.Length}, " +
                $"gibLegR={_gibLegRightPrefabs.Length}, gibChunk={_gibChunkPrefabs.Length}, " +
                $"footprintL={_footprintLeftPrefabs.Length}, footprintR={_footprintRightPrefabs.Length}, " +
                $"gibTorso={_gibTorsoPrefabs.Length}, gibPelvis={_gibPelvisPrefabs.Length}, " +
                $"mist={_mistPrefabs.Length}, sfxGibBurst={_gibBurstClips.Length}, sfxGibLand={_gibLandClips.Length}, " +
                $"plume={_plumePrefabs.Length}, gush={_gushPrefabs.Length}, gushSlash={_gushSlashPrefabs.Length}, " +
                $"gushDrip={_gushDripPrefabs.Length}, gushSplash={_gushSplashPrefabs.Length}, " +
                $"gibAssets={gibKit}, footprintAssets={footprintPair}.");

            // Compatibility guard, not a fallback: without the assets the feature does not run.
            if (!gibKit)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    "[Y4NGZCompany.BloodFX] Gib deaths unavailable: the bundle has no complete gib kit "
                    + "(head, both arms, both legs and at least one chunk). Bodies stay intact, and this "
                    + "player does not announce gib support, so a lobby with it keeps gib deaths off.");
            }

            if (!footprintPair)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    "[Y4NGZCompany.BloodFX] Bloody footprints unavailable: the bundle has no left and right "
                    + "footprint decals.");
            }

            if (categories.vfx_spike != null && categories.vfx_spike.Length > 0)
            {
                BloodFXVfxGraphSpike.Arm(
                    _vfxSpikePrefabs.Length > 0 ? _vfxSpikePrefabs[0] : null,
                    categories.vfx_spike[0]);
            }
        }

        private static void BuildPools()
        {
            if (_burstPrefabs.Length == 0 && _sprayPrefabs.Length == 0 && _mistPrefabs.Length == 0)
                return;

            // Built while the root is inactive, so no instance wakes: every authored prefab is
            // playOnAwake, which would otherwise start a play at the pool's location. The root is
            // reactivated even if a build throws, so the pools already built still show.
            var rootObject = new GameObject(PoolRootName);
            rootObject.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(rootObject);
            _poolRoot = rootObject.transform;

            try
            {
                _burstPool = BuildPool(_burstPrefabs, BurstPoolSize);
                _sprayPool = BuildPool(_sprayPrefabs, SprayPoolSize);
                _mistPool = BuildPool(_mistPrefabs, MistPoolSize);
            }
            finally
            {
                rootObject.SetActive(true);
            }
        }

        private static PooledParticle[] BuildPool(GameObject[] prefabs, int count)
        {
            if (prefabs.Length == 0)
                return Array.Empty<PooledParticle>();

            var pool = new PooledParticle[count];
            for (int i = 0; i < count; i++)
            {
                GameObject prefab = prefabs[i % prefabs.Length];
                GameObject instance = UnityEngine.Object.Instantiate(prefab, _poolRoot, false);
                instance.name = prefab.name + "_Pooled" + i.ToString();
                instance.SetActive(false);
                pool[i] = new PooledParticle(instance);
            }

            return pool;
        }

        private static GameObject[] LoadCategory(string[] names, string categoryKey)
        {
            return LoadNamed<GameObject>(names, categoryKey);
        }

        /// <summary>
        /// Every asset of type <typeparamref name="T"/> a category names, in manifest order. A name
        /// the bundle lacks logs one warning and is skipped.
        /// </summary>
        private static T[] LoadNamed<T>(string[] names, string categoryKey) where T : UnityEngine.Object
        {
            if (names == null || names.Length == 0)
                return Array.Empty<T>();

            var loaded = new T[names.Length];
            int found = 0;
            for (int i = 0; i < names.Length; i++)
            {
                T asset = LoadAssetByName<T>(_bundle, names[i]);
                if (asset == null)
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        $"[Y4NGZCompany.BloodFX] Manifest category '{categoryKey}' lists '{names[i]}', which the bundle does not contain.");
                    continue;
                }

                loaded[found++] = asset;
            }

            if (found == loaded.Length)
                return loaded;

            var trimmed = new T[found];
            Array.Copy(loaded, trimmed, found);
            return trimmed;
        }

        /// <summary>
        /// #1301: a gib category keeps only prefabs that meet the gib asset contract
        /// (<see cref="BloodFXGibPrefabContract"/>). Each rejected prefab logs one warning.
        /// </summary>
        private static GameObject[] LoadGibCategory(string[] names, string categoryKey)
        {
            return KeepValid(LoadCategory(names, categoryKey), categoryKey, DescribeGibViolation);
        }

        /// <summary>#1301: a footprint category keeps only prefabs with an HDRP DecalProjector on the root.</summary>
        private static GameObject[] LoadFootprintCategory(string[] names, string categoryKey)
        {
            return KeepValid(LoadCategory(names, categoryKey), categoryKey, DescribeFootprintViolation);
        }

        private static GameObject[] KeepValid(
            GameObject[] prefabs, string categoryKey, Func<GameObject, string> describeViolation)
        {
            int kept = 0;
            for (int i = 0; i < prefabs.Length; i++)
            {
                string violation = describeViolation(prefabs[i]);
                if (violation != null)
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        $"[Y4NGZCompany.BloodFX] Manifest category '{categoryKey}' prefab '{prefabs[i].name}' "
                        + $"rejected: {violation}.");
                    continue;
                }

                prefabs[kept++] = prefabs[i];
            }

            if (kept == prefabs.Length)
                return prefabs;

            var trimmed = new GameObject[kept];
            Array.Copy(prefabs, trimmed, kept);
            return trimmed;
        }

        private static string DescribeGibViolation(GameObject prefab)
        {
            MeshFilter[] filters = prefab.GetComponentsInChildren<MeshFilter>(true);
            MeshFilter filter = filters.Length == 1 ? filters[0] : null;
            Collider[] rootColliders = prefab.GetComponents<Collider>();
            Collider rootCollider = rootColliders.Length == 1 ? rootColliders[0] : null;

            var shape = new BloodFXGibPrefabShape(
                filters.Length,
                filter != null && filter.sharedMesh != null,
                filter != null && filter.GetComponent<MeshRenderer>() != null,
                prefab.GetComponentsInChildren<SkinnedMeshRenderer>(true).Length,
                prefab.GetComponentsInChildren<Collider>(true).Length,
                rootColliders.Length,
                rootCollider is BoxCollider || rootCollider is SphereCollider || rootCollider is CapsuleCollider,
                prefab.GetComponentsInChildren<Rigidbody>(true).Length);
            return BloodFXGibPrefabContract.FindViolation(shape);
        }

        private static string DescribeFootprintViolation(GameObject prefab)
        {
            return prefab.GetComponent<UnityEngine.Rendering.HighDefinition.DecalProjector>() != null
                ? null
                : "needs an HDRP DecalProjector on its root";
        }

        /// <summary>#1301 phase 2: a mist is particles only (<see cref="BloodFXMistPrefabContract"/>).</summary>
        private static string DescribeMistViolation(GameObject prefab)
        {
            return BloodFXMistPrefabContract.FindViolation(
                prefab.GetComponentsInChildren<ParticleSystem>(true).Length,
                prefab.GetComponentsInChildren<MonoBehaviour>(true).Length);
        }

        /// <summary>
        /// #1301 G3, #1439 W9-D1: a graph prefab (the plume, the wound set) is one VFX Graph on the
        /// prefab root and no script, because a pooled instance is played by its driver, never by
        /// its own code.
        /// </summary>
        private static string DescribeGraphViolation(GameObject prefab)
        {
            VisualEffect effect = prefab.GetComponent<VisualEffect>();
            if (effect == null || effect.visualEffectAsset == null)
                return "needs a VisualEffect with its graph on the root";

            int scripts = prefab.GetComponentsInChildren<MonoBehaviour>(true).Length;
            return scripts > 0 ? $"carries {scripts} script component(s); a graph prefab is a graph only" : null;
        }

        /// <summary>
        /// #1439 W9-D1: a wound graph is a graph prefab whose graph also exposes the three colours
        /// <see cref="BloodFXTint.ApplyGraphTint"/> writes, so a green creature can never get red blood.
        /// </summary>
        private static string DescribeWoundGraphViolation(GameObject prefab)
        {
            string violation = DescribeGraphViolation(prefab);
            if (violation != null)
                return violation;

            var exposed = new List<VFXExposedProperty>();
            prefab.GetComponent<VisualEffect>().visualEffectAsset.GetExposedProperties(exposed);
            string[] required = BloodFXTint.GraphColorProperties;
            for (int i = 0; i < required.Length; i++)
            {
                if (!exposed.Exists(p => p.name == required[i] && p.type == typeof(Vector4)))
                    return $"its graph does not expose '{required[i]}' as a Vector4, so it could not take a creature's blood colour";
            }

            return null;
        }

        private static GameObject[] LoadWoundGraphs(
            BloodFXManifestPlan plan, BloodFXOptionalCategories category, string[] names, string label)
        {
            return plan.IsListed(category)
                ? KeepValid(LoadCategory(names, label), label, DescribeWoundGraphViolation)
                : Array.Empty<GameObject>();
        }

        private static AssetBundle FindLoadedBundle(BloodFXManifest manifest)
        {
            string probe = FirstName(manifest);
            if (string.IsNullOrWhiteSpace(probe))
                return null;

            foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (bundle == null)
                    continue;

                try
                {
                    if (bundle.Contains(probe) || BundleHasMatchingAsset(bundle, probe))
                        return bundle;
                }
                catch
                {
                    // Best-effort scan only; keep probing other bundles.
                }
            }

            return null;
        }

        private static string FirstName(BloodFXManifest manifest)
        {
            BloodFXManifestCategories categories = manifest?.categories;
            if (categories == null)
                return null;

            string[][] all =
            {
                categories.burst,
                categories.chute,
                categories.spray,
                categories.wound,
                categories.wall,
                categories.spots,
                categories.body,
                categories.puddle
            };
            for (int i = 0; i < all.Length; i++)
            {
                string[] names = all[i];
                if (names != null && names.Length > 0 && !string.IsNullOrWhiteSpace(names[0]))
                    return names[0];
            }

            return null;
        }

        // --------------------------------------------------------------- manifest

        private static bool TryLoadManifest(out BloodFXManifest manifest, out string reason)
        {
            manifest = null;
            reason = string.Empty;

            try
            {
                string manifestPath = ResolveRuntimeAssetPath(ManifestFileName);
                if (string.IsNullOrWhiteSpace(manifestPath))
                {
                    reason = $"file='{ManifestFileName}' not found next to the plugin";
                    return false;
                }

                manifest = JsonUtility.FromJson<BloodFXManifest>(File.ReadAllText(manifestPath));
                if (manifest == null)
                {
                    reason = "manifest_json_returned_null";
                    return false;
                }

                if (manifest.categories == null)
                {
                    reason = "manifest_missing_categories";
                    return false;
                }

                return true;
            }
            catch (Exception e)
            {
                reason = e.GetType().Name + ": " + e.Message;
                return false;
            }
        }

        /// <summary>Loose-first probe: next to the DLL, then the known plugin folders.</summary>
        private static string ResolveRuntimeAssetPath(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                return null;

            string dllDir = null;
            try
            {
                string assemblyLocation = typeof(BloodFXAssets).Assembly.Location;
                if (!string.IsNullOrWhiteSpace(assemblyLocation))
                    dllDir = Path.GetDirectoryName(assemblyLocation);
            }
            catch
            {
                dllDir = null;
            }

            // The assembly directory is the normal answer: the bundle deploys beside this DLL.
            // The named package directories are the fallbacks for a profile whose plugin folder
            // layout differs from the DLL's own location - Gale names an imported package's
            // directory after the package, hand-made profiles use the `y4ngz-` prefixed form, and
            // the two Y4NGZCompany names remain because the bundle shipped inside that package
            // before this system became its own plugin. The Y4NGZBloodFX names remain for the
            // same reason: that was the Thunderstore package name before it was renamed BloodVFX,
            // so an existing profile still has a directory under the old name.
            string[] candidates =
            {
                !string.IsNullOrWhiteSpace(dllDir) ? Path.Combine(dllDir, fileName) : null,
                Path.Combine(Paths.PluginPath, "y4ngz-BloodVFX", fileName),
                Path.Combine(Paths.PluginPath, "BloodVFX", fileName),
                Path.Combine(Paths.PluginPath, "y4ngz-Y4NGZBloodFX", fileName),
                Path.Combine(Paths.PluginPath, "Y4NGZBloodFX", fileName),
                Path.Combine(Paths.PluginPath, "y4ngz-Y4NGZCompany", fileName),
                Path.Combine(Paths.PluginPath, "Y4NGZCompany", fileName),
                Path.Combine(Paths.PluginPath, fileName)
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                string candidate = candidates[i];
                if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
                    return candidate;
            }

            return null;
        }

        // ----------------------------------------------------------- bundle lookup

        private static T LoadAssetByName<T>(AssetBundle bundle, string assetName) where T : UnityEngine.Object
        {
            if (bundle == null || string.IsNullOrWhiteSpace(assetName))
                return null;

            try
            {
                T direct = bundle.LoadAsset<T>(assetName);
                if (direct != null)
                    return direct;
            }
            catch
            {
                // Fall through to the path/name scan.
            }

            string[] names = GetBundleAssetNames(bundle);
            for (int i = 0; i < names.Length; i++)
            {
                if (!AssetNameMatches(names[i], assetName))
                    continue;

                try
                {
                    T asset = bundle.LoadAsset<T>(names[i]);
                    if (asset != null)
                        return asset;
                }
                catch
                {
                    // Keep scanning.
                }
            }

            return null;
        }

        private static bool BundleHasMatchingAsset(AssetBundle bundle, string assetName)
        {
            string[] names = GetBundleAssetNames(bundle);
            for (int i = 0; i < names.Length; i++)
            {
                if (AssetNameMatches(names[i], assetName))
                    return true;
            }

            return false;
        }

        private static string[] GetBundleAssetNames(AssetBundle bundle)
        {
            try { return bundle != null ? bundle.GetAllAssetNames() : Array.Empty<string>(); }
            catch { return Array.Empty<string>(); }
        }

        private static bool AssetNameMatches(string bundleAssetName, string requestedName)
        {
            if (string.IsNullOrWhiteSpace(bundleAssetName) || string.IsNullOrWhiteSpace(requestedName))
                return false;

            string bundleLeaf = Path.GetFileNameWithoutExtension(bundleAssetName).Replace('\\', '/');
            string requestLeaf = Path.GetFileNameWithoutExtension(requestedName).Replace('\\', '/');
            return string.Equals(bundleLeaf, requestLeaf, StringComparison.OrdinalIgnoreCase)
                   || bundleAssetName.EndsWith("/" + requestedName, StringComparison.OrdinalIgnoreCase)
                   || bundleAssetName.EndsWith("/" + requestLeaf, StringComparison.OrdinalIgnoreCase);
        }

        // ------------------------------------------------------------------ types

        // The manifest DTOs live in BloodFXManifest.cs (plain BCL, read by the regression suite).

        /// <summary>
        /// A reusable particle instance. Original burst counts, shapes and start speeds are captured
        /// once at pool build so a play writes structs only and never allocates; the per-species tint
        /// (#120, #1439) is a renderer property block written from one shared block, so it never
        /// allocates either.
        /// </summary>
        internal sealed class PooledParticle
        {
            private readonly GameObject _instance;
            private readonly ParticleSystem[] _systems;
            private readonly ParticleSystem.Burst[][] _originalBursts;
            private readonly float[][] _originalCounts;

            /// <summary>
            /// Every particle renderer of the instance, children and sub-emitters included: the
            /// blood colour lives in their material, so they are what a tint writes.
            /// </summary>
            private readonly ParticleSystemRenderer[] _renderers;

            /// <summary>
            /// Whether the renderers still carry a tint block from an earlier play. The pool is
            /// round robin and shared across species, so the next untinted play has to clear it;
            /// while it is false the untinted path writes nothing at all.
            /// </summary>
            private bool _blockSet;

            /// <summary>
            /// False for a system another system of the instance uses as a sub-emitter: its parent
            /// triggers it, and playing it by itself would add an emission the prefab never shows.
            /// </summary>
            private readonly bool[] _playsByItself;

            /// <summary>
            /// The prefab's authored local scale, captured once (#147).
            ///
            /// Same reason the authored burst counts above are captured: the pool is round robin and
            /// shared, so every value a <see cref="Play"/> overwrites has to be recoverable or the
            /// first caller to scale an instance up leaves it that size for every caller after it.
            /// Read before anything in this constructor touches the transform, so it is the authored
            /// number and not a number this class already changed.
            /// </summary>
            private readonly Vector3 _baseScale;

            /// <summary>
            /// Each system's authored shape and start speed, captured once. <see cref="PlayCone"/>
            /// rewrites them; the next <see cref="Play"/> writes them back (<see cref="_thrown"/>), so a
            /// recycled instance never keeps the cone or the speed of the play before.
            /// </summary>
            private readonly AuthoredMotion[] _authoredMotion;

            /// <summary>The last play was a <see cref="PlayCone"/>: the systems still carry its shape and speed.</summary>
            private bool _thrown;

            internal PooledParticle(GameObject instance)
            {
                _instance = instance;
                _baseScale = instance.transform.localScale;
                _systems = instance.GetComponentsInChildren<ParticleSystem>(true);
                _originalBursts = new ParticleSystem.Burst[_systems.Length][];
                _originalCounts = new float[_systems.Length][];
                _authoredMotion = new AuthoredMotion[_systems.Length];
                _renderers = instance.GetComponentsInChildren<ParticleSystemRenderer>(true);
                _playsByItself = new bool[_systems.Length];
                for (int i = 0; i < _systems.Length; i++)
                    _playsByItself[i] = !IsSubEmitterOfAnother(_systems, i);

                for (int i = 0; i < _systems.Length; i++)
                {
                    ParticleSystem system = _systems[i];

                    // Authoring contract says collision is off, but a stray prefab must not
                    // start raycasting every frame in a shipped build.
                    ParticleSystem.CollisionModule collision = system.collision;
                    collision.enabled = false;

                    // Only Play starts an instance: activating it must not start a second play,
                    // and a pooled instance is reused for the session, so it never destroys itself.
                    ParticleSystem.MainModule main = system.main;
                    main.playOnAwake = false;
                    if (main.stopAction == ParticleSystemStopAction.Destroy)
                        main.stopAction = ParticleSystemStopAction.None;

                    ParticleSystem.ShapeModule shape = system.shape;
                    _authoredMotion[i] = new AuthoredMotion(shape.enabled, shape.shapeType, shape.angle, shape.radius, shape.rotation, main.startSpeed);

                    ParticleSystem.EmissionModule emission = system.emission;
                    var bursts = new ParticleSystem.Burst[emission.burstCount];
                    emission.GetBursts(bursts);
                    _originalBursts[i] = bursts;

                    var counts = new float[bursts.Length];
                    for (int b = 0; b < bursts.Length; b++)
                        counts[b] = bursts[b].count.constant;
                    _originalCounts[i] = counts;
                }

                foreach (Light light in instance.GetComponentsInChildren<Light>(true))
                    UnityEngine.Object.Destroy(light);

                foreach (ParticleSystemRenderer renderer in _renderers)
                {
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
            }

            private static bool IsSubEmitterOfAnother(ParticleSystem[] systems, int index)
            {
                ParticleSystem candidate = systems[index];
                for (int i = 0; i < systems.Length; i++)
                {
                    if (i == index)
                        continue;

                    ParticleSystem.SubEmittersModule subEmitters = systems[i].subEmitters;
                    if (!subEmitters.enabled)
                        continue;

                    for (int s = 0; s < subEmitters.subEmittersCount; s++)
                    {
                        if (subEmitters.GetSubEmitterSystem(s) == candidate)
                            return true;
                    }
                }

                return false;
            }

            /// <summary>
            /// Fire the instance with its authored shape and start speed. <paramref name="tint"/> follows the
            /// <see cref="BloodFXTint"/> alpha sentinel: a positive alpha writes the tinted blood
            /// colours into each renderer's property block. A non-positive alpha writes nothing to
            /// a renderer that was never tinted, and clears the block a recycled instance still
            /// carries from an earlier tinted play, so the shared material draws exactly as authored
            /// again; that is what keeps human blood byte-identical to the look that already has an
            /// in-game verdict.
            ///
            /// <paramref name="scale"/> multiplies the authored size. <b>It is a separate lever from
            /// <paramref name="emissionMultiplier"/>, not a duplicate of it</b>: the emission
            /// multiplier rewrites burst COUNTS, so turning it up puts more particles in the same
            /// volume. Pass 1f for the authored size, tuned for a player wound seen at melee range.
            /// <see cref="PlayCone"/> adds the start speed and a cone along a heading.
            /// </summary>
            internal void Play(
                Vector3 position, Quaternion rotation, float emissionMultiplier, Color tint, float scale)
            {
                Fire(position, rotation, emissionMultiplier, tint, scale, false, 1f, 0f, 0f);
            }

            /// <summary>
            /// <see cref="Play"/> thrown along <paramref name="heading"/>: every system emits from a
            /// cone of <paramref name="coneHalfAngleDegrees"/> half-angle and
            /// <paramref name="coneRadius"/> base radius (local metres, so it grows with
            /// <paramref name="scale"/>) whose axis is the heading, at its authored start speed times
            /// <paramref name="speedMultiplier"/>. A zero heading keeps the identity rotation.
            /// </summary>
            internal void PlayCone(
                Vector3 position, Vector3 heading, float emissionMultiplier, Color tint, float scale,
                float speedMultiplier, float coneHalfAngleDegrees, float coneRadius)
            {
                Quaternion rotation = heading.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(heading) : Quaternion.identity;
                Fire(position, rotation, emissionMultiplier, tint, scale, true, speedMultiplier, coneHalfAngleDegrees, coneRadius);
            }

            private void Fire(
                Vector3 position, Quaternion rotation, float emissionMultiplier, Color tint, float scale,
                bool cone, float speedMultiplier, float coneHalfAngleDegrees, float coneRadius)
            {
                if (_instance == null || _systems.Length == 0)
                    return;

                Transform t = _instance.transform;
                t.SetPositionAndRotation(position, rotation);
                // Always written, never skipped when scale is 1: the instance may carry a previous
                // caller's size, and "leave it alone" would inherit that rather than reset it.
                t.localScale = _baseScale * Mathf.Max(0.01f, scale);

                bool tinted = BloodFXTint.IsTinted(tint);
                ApplyRendererTint(tinted, tint);

                for (int i = 0; i < _systems.Length; i++)
                {
                    ParticleSystem system = _systems[i];
                    if (system == null)
                        continue;

                    if (cone || _thrown)
                        WriteMotion(system, _authoredMotion[i], cone, speedMultiplier, coneHalfAngleDegrees, coneRadius);

                    ParticleSystem.Burst[] originals = _originalBursts[i];
                    if (originals.Length == 0)
                        continue;

                    float[] counts = _originalCounts[i];
                    ParticleSystem.EmissionModule emission = system.emission;
                    for (int b = 0; b < originals.Length; b++)
                    {
                        ParticleSystem.Burst burst = originals[b];
                        burst.count = new ParticleSystem.MinMaxCurve(Mathf.Max(1f, counts[b] * emissionMultiplier));
                        emission.SetBurst(b, burst);
                    }
                }

                _thrown = cone;

                _instance.SetActive(true);

                // Play alone does not restart a system that is still playing, so a recycled
                // instance would carry on past its bursts and emit nothing. Stop resets every
                // system's time and clears the particles left from its last play (world-space
                // ones included, sub-emitters too). Each system that plays by itself is then played
                // on its own, so a prefab whose root carries no system, or whose systems are
                // siblings, restarts whole; sub-emitters stay with the parent that triggers them.
                for (int i = 0; i < _systems.Length; i++)
                {
                    if (_systems[i] != null)
                        _systems[i].Stop(withChildren: false, ParticleSystemStopBehavior.StopEmittingAndClear);
                }

                for (int i = 0; i < _systems.Length; i++)
                {
                    if (_systems[i] != null && _playsByItself[i])
                        _systems[i].Play(withChildren: false);
                }
            }

            /// <summary>
            /// The authored shape and start speed, or a cone along the transform's forward axis at the
            /// authored speed times <paramref name="speedMultiplier"/>.
            /// </summary>
            private static void WriteMotion(
                ParticleSystem system, in AuthoredMotion authored, bool cone, float speedMultiplier, float coneHalfAngleDegrees, float coneRadius)
            {
                ParticleSystem.ShapeModule shape = system.shape;
                ParticleSystem.MainModule main = system.main;
                if (!cone)
                {
                    shape.enabled = authored.ShapeEnabled;
                    shape.shapeType = authored.ShapeType;
                    shape.angle = authored.Angle;
                    shape.radius = authored.Radius;
                    shape.rotation = authored.Rotation;
                    main.startSpeed = authored.StartSpeed;
                    return;
                }

                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Cone;
                shape.angle = coneHalfAngleDegrees;
                shape.radius = coneRadius;
                shape.rotation = Vector3.zero;
                main.startSpeed = Scaled(authored.StartSpeed, speedMultiplier);
            }

            /// <summary>
            /// <paramref name="curve"/> times <paramref name="factor"/> in every mode: both constants
            /// and the curve multiplier. <c>main.startSpeedMultiplier</c> would not do: it is the
            /// curve's one scalar, which Random Between Two Constants (the burst and spray prefabs)
            /// reads as its maximum alone.
            /// </summary>
            private static ParticleSystem.MinMaxCurve Scaled(ParticleSystem.MinMaxCurve curve, float factor)
            {
                curve.constantMin *= factor;
                curve.constantMax *= factor;
                curve.curveMultiplier *= factor;
                return curve;
            }

            /// <summary>
            /// Write, clear or leave the renderers' tint block, as <see cref="BloodFXTintRule.RendererStep"/>
            /// answers. The block is read at draw time, so writing it before the systems restart
            /// colours the first frame too.
            /// </summary>
            private void ApplyRendererTint(bool tinted, Color tint)
            {
                switch (BloodFXTintRule.RendererStep(tinted, _blockSet))
                {
                    case BloodFXRendererTintStep.Apply:
                        for (int i = 0; i < _renderers.Length; i++)
                        {
                            if (_renderers[i] != null && BloodFXTint.ApplyParticleTint(_renderers[i], tint))
                                _blockSet = true;
                        }

                        break;
                    case BloodFXRendererTintStep.Clear:
                        for (int i = 0; i < _renderers.Length; i++)
                        {
                            if (_renderers[i] != null)
                                BloodFXTint.ClearParticleTint(_renderers[i]);
                        }

                        _blockSet = false;
                        break;
                }
            }

            private readonly struct AuthoredMotion
            {
                internal readonly bool ShapeEnabled;
                internal readonly ParticleSystemShapeType ShapeType;
                internal readonly float Angle;
                internal readonly float Radius;
                internal readonly Vector3 Rotation;
                internal readonly ParticleSystem.MinMaxCurve StartSpeed;

                internal AuthoredMotion(
                    bool shapeEnabled, ParticleSystemShapeType shapeType, float angle, float radius, Vector3 rotation, ParticleSystem.MinMaxCurve startSpeed)
                {
                    ShapeEnabled = shapeEnabled;
                    ShapeType = shapeType;
                    Angle = angle;
                    Radius = radius;
                    Rotation = rotation;
                    StartSpeed = startSpeed;
                }
            }
        }
    }
}
