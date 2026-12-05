using UnityEngine;
using UnityEngine.VFX;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The blood plume of a gib burst (#1301 G3): one pooled <c>BloodFX_Plume_*</c> instance, the
    /// pack's <c>VFX_BurstHigh</c> VFX Graph, played at the burst origin. Called once per gib
    /// burst by <see cref="BloodFXDirector.PlayGibBurst"/>, after its viewer gate, on every machine
    /// that shows the outcome. Purely local and cosmetic: nothing is networked.
    ///
    /// <para><b>Pool.</b> <see cref="PoolSize"/> instances under one DontDestroyOnLoad root, built
    /// by the round-start prewarm (<see cref="BloodFXGibPrewarm"/>), else on the first play, while
    /// the root is inactive (the prefab's VisualEffect would otherwise
    /// start at once) and used round-robin. Activating an instance sends the graph's OnPlay;
    /// deactivating it clears every particle. An instance returns (deactivates)
    /// <see cref="PlaySeconds"/> after its play and on round clear
    /// (<see cref="BloodFXNet.RoundCleared"/>).</para>
    ///
    /// <para><b>Off switches.</b> The local "Burst Blood Cloud" setting, read at each play, and a
    /// bundle without the optional <c>plume</c> category: either way nothing is built or played.</para>
    /// </summary>
    internal static class BloodFXGibParticles
    {
        /// <summary>Gib bursts closer together than <see cref="PlaySeconds"/> are rare; a third restarts the oldest.</summary>
        internal const int PoolSize = BloodFXGibPrewarmPlan.PlumePoolSize;

        /// <summary>
        /// Seconds an instance plays before it returns. The native render (#1301 G3) showed the
        /// splats until 0.4 s and nothing from 0.8 s on, so the instance goes well after that.
        /// </summary>
        internal const float PlaySeconds = 2f;

        private const string PoolRootName = "Y4NGZCompany_BloodFXPlumePool";

        private static GameObject[] _instances;
        private static float[] _returnAt;
        private static int _cursor;
        private static int _warmSlot = -1;

        /// <summary>
        /// Round-start prewarm (#1301 G4): builds the pool now when the plume setting is on,
        /// instead of on the first gib burst. Returns the instances it built (0 when the pool
        /// already exists, the setting is off or the bundle has no plume).
        /// </summary>
        internal static int Prewarm()
        {
            if (!(BloodFXBootstrap.GibBloodPlume?.Value ?? false) || _instances != null)
                return 0;

            return EnsurePool() ? _instances.Length : 0;
        }

        /// <summary>
        /// The warm draw (#1301 G4): one idle pooled instance playing at <paramref name="position"/>,
        /// stepped a few frames so its particles exist before the draw. Null when none is idle or
        /// the pool was never built. <see cref="ReturnWarmDraw"/> gives it back.
        /// </summary>
        internal static GameObject LendWarmDraw(Vector3 position)
        {
            if (_instances == null || _warmSlot >= 0)
                return null;

            for (int slot = 0; slot < _instances.Length; slot++)
            {
                GameObject instance = _instances[slot];
                if (instance == null || _returnAt[slot] > 0f)
                    continue;

                instance.SetActive(false);
                instance.transform.SetPositionAndRotation(position, Quaternion.identity);
                instance.SetActive(true);
                VisualEffect effect = instance.GetComponent<VisualEffect>();
                if (effect != null)
                    effect.Simulate(1f / 60f, 4u);

                _warmSlot = slot;
                return instance;
            }

            return null;
        }

        /// <summary>Deactivates the instance <see cref="LendWarmDraw"/> lent, clearing its particles.</summary>
        internal static void ReturnWarmDraw()
        {
            if (_warmSlot < 0)
                return;

            int slot = _warmSlot;
            _warmSlot = -1;
            if (_instances != null && slot < _instances.Length)
                Return(slot);
        }

        /// <summary>
        /// Plays one plume at <paramref name="origin"/>, turned about the vertical toward the
        /// horizontal part of <paramref name="direction"/> so the graph stays upright whatever the
        /// blast's pitch. A zero or vertical direction keeps the authored facing.
        /// </summary>
        internal static void Play(Vector3 origin, Vector3 direction)
        {
            if (!(BloodFXBootstrap.GibBloodPlume?.Value ?? false) || !EnsurePool())
                return;

            int slot = _cursor;
            _cursor = (_cursor + 1) % _instances.Length;
            GameObject instance = _instances[slot];
            if (instance == null)
                return;

            var heading = new Vector3(direction.x, 0f, direction.z);
            Quaternion facing = heading.sqrMagnitude > 0.0001f ? Quaternion.LookRotation(heading) : Quaternion.identity;

            // A reused instance restarts from a clean graph: deactivating clears its particles.
            instance.SetActive(false);
            instance.transform.SetPositionAndRotation(origin, facing);
            instance.SetActive(true);
            _returnAt[slot] = Time.time + PlaySeconds;
            BloodFXBootstrap.Trace($"Gib: plume {instance.name} played at {origin}.");
        }

        private static bool EnsurePool()
        {
            if (_instances != null)
                return _instances.Length > 0;

            GameObject[] prefabs = BloodFXAssets.PlumePrefabs;
            if (prefabs.Length == 0)
            {
                _instances = new GameObject[0];
                return false;
            }

            var root = new GameObject(PoolRootName);
            root.SetActive(false);
            Object.DontDestroyOnLoad(root);
            _instances = new GameObject[PoolSize];
            _returnAt = new float[PoolSize];
            try
            {
                for (int i = 0; i < PoolSize; i++)
                {
                    GameObject prefab = prefabs[i % prefabs.Length];
                    GameObject instance = Object.Instantiate(prefab, root.transform, false);
                    instance.name = prefab.name + "_Pooled" + i.ToString();
                    instance.SetActive(false);
                    _instances[i] = instance;
                }
            }
            finally
            {
                root.SetActive(true);
            }

            BloodFXRuntimeDriver.AddTick(Tick);
            BloodFXNet.RoundCleared += ReturnAll;
            return true;
        }

        private static void Tick()
        {
            float now = Time.time;
            for (int i = 0; i < _instances.Length; i++)
            {
                if (_returnAt[i] > 0f && now >= _returnAt[i])
                    Return(i);
            }
        }

        private static void ReturnAll()
        {
            for (int i = 0; i < _instances.Length; i++)
            {
                if (_returnAt[i] > 0f)
                    Return(i);
            }
        }

        private static void Return(int slot)
        {
            _returnAt[slot] = 0f;
            if (_instances[slot] != null)
                _instances[slot].SetActive(false);
        }
    }
}
