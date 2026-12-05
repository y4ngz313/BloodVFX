using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The manifest's dedicated chute particles under a driver transform, shared by the finisher
    /// chute (#322) and the creature streams (#1439) so both run the same authored stream.
    /// </summary>
    internal static class BloodFXChuteRig
    {
        /// <summary>
        /// Instantiate every chute prefab as a looping, collision-free child of
        /// <paramref name="parent"/> and start it. Each instance is named prefab +
        /// <paramref name="nameSuffix"/>; an instance without a particle system is discarded. When
        /// <paramref name="collected"/> is given, every started particle system is appended to it.
        /// Returns how many prefabs were started.
        /// </summary>
        internal static int Spawn(Transform parent, string nameSuffix, List<ParticleSystem> collected)
        {
            GameObject[] prefabs = BloodFXAssets.ChutePrefabs;
            if (prefabs == null || prefabs.Length == 0)
                return 0;

            int spawned = 0;
            for (int prefabIndex = 0; prefabIndex < prefabs.Length; prefabIndex++)
            {
                GameObject prefab = prefabs[prefabIndex];
                if (prefab == null)
                    continue;

                GameObject instance = Object.Instantiate(prefab, parent, false);
                instance.name = prefab.name + nameSuffix;
                instance.SetActive(false);

                Transform instanceTransform = instance.transform;
                instanceTransform.localPosition = Vector3.zero;
                instanceTransform.localRotation = Quaternion.identity;
                instanceTransform.localScale = prefab.transform.localScale;

                ParticleSystem[] systems = instance.GetComponentsInChildren<ParticleSystem>(true);
                if (systems.Length == 0)
                {
                    Object.Destroy(instance);
                    continue;
                }

                for (int systemIndex = 0; systemIndex < systems.Length; systemIndex++)
                {
                    ParticleSystem system = systems[systemIndex];
                    ParticleSystem.MainModule main = system.main;
                    main.loop = true;
                    main.stopAction = ParticleSystemStopAction.None;
                    main.playOnAwake = true;

                    ParticleSystem.CollisionModule collision = system.collision;
                    collision.enabled = false;
                    system.Clear(withChildren: false);
                    collected?.Add(system);
                }

                instance.SetActive(true);
                systems[0].Play(withChildren: true);
                spawned++;
            }

            return spawned;
        }

        /// <summary>Put the driver at the wound, facing out of it, at <paramref name="scale"/> x authored size.</summary>
        internal static void ApplyPose(Transform driver, Vector3 origin, Vector3 direction, float scale)
        {
            Vector3 forward = Normalize(direction);
            Vector3 up = Mathf.Abs(Vector3.Dot(forward, Vector3.up)) > 0.95f
                ? Vector3.forward
                : Vector3.up;
            driver.SetPositionAndRotation(origin, Quaternion.LookRotation(forward, up));
            driver.localScale = Vector3.one * scale;
        }

        internal static Vector3 Normalize(Vector3 value)
        {
            return value.sqrMagnitude > 0.0001f && IsFinite(value) ? value.normalized : Vector3.forward;
        }

        internal static bool IsFinite(Vector3 value)
        {
            return !float.IsNaN(value.x) && !float.IsInfinity(value.x)
                   && !float.IsNaN(value.y) && !float.IsInfinity(value.y)
                   && !float.IsNaN(value.z) && !float.IsInfinity(value.z);
        }
    }
}
