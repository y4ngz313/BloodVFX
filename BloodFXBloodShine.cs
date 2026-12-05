using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// 'Blood Shine': how glossy wall, floor, pool and body blood looks, as a share of the
    /// authored <c>_Smoothness</c> of the decal materials the wall, spots, puddle and body prefabs
    /// project. The shared bundle materials change in place, so every decal drawing one follows a
    /// change at once: the decal bank hands a rented decal its prefab's material back, and a fade
    /// clone copies the material it fades (one fading during a change keeps its old shine). A
    /// tinted copy (creature blood) follows from its source's authored value. While the setting is
    /// 1 and nothing was scaled, nothing is written; the default 0.1 scales every followed material
    /// once at bundle load. Footprints write no smoothness, and particles,
    /// gib pieces and the head use other shaders, so none of them change.
    /// </summary>
    internal static class BloodFXBloodShine
    {
        private static readonly int SmoothnessId = Shader.PropertyToID("_Smoothness");

        /// <summary>Each followed material and its authored <c>_Smoothness</c>, recorded once.</summary>
        private static readonly Dictionary<Material, float> Authored = new Dictionary<Material, float>();

        private static bool _scaled;

        /// <summary>At bundle load: records the decal materials of <paramref name="categories"/>' prefabs and applies the setting.</summary>
        internal static void Capture(params GameObject[][] categories)
        {
            for (int c = 0; c < categories.Length; c++)
            {
                GameObject[] prefabs = categories[c];
                for (int p = 0; p < prefabs.Length; p++)
                {
                    if (prefabs[p] == null)
                        continue;

                    DecalProjector[] projectors = prefabs[p].GetComponentsInChildren<DecalProjector>(true);
                    for (int i = 0; i < projectors.Length; i++)
                    {
                        Material material = projectors[i].material;
                        if (material != null && material.HasProperty(SmoothnessId) && !Authored.ContainsKey(material))
                            Authored.Add(material, material.GetFloat(SmoothnessId));
                    }
                }
            }

            Apply();
        }

        /// <summary>
        /// <paramref name="copy"/> was just made from <paramref name="source"/>, so it already
        /// carries the current shine; it follows later changes from the source's authored value.
        /// </summary>
        internal static void TrackCopy(Material source, Material copy)
        {
            if (source != null && copy != null && Authored.TryGetValue(source, out float authored))
                Authored[copy] = authored;
        }

        /// <summary>Every followed material to its authored value times 'Blood Shine'. Also runs on the setting's change.</summary>
        internal static void Apply()
        {
            float factor = BloodFXBootstrap.BloodShine?.Value ?? 1f;
            if (factor == 1f && !_scaled)
                return;

            foreach (KeyValuePair<Material, float> entry in Authored)
            {
                if (entry.Key != null)
                    entry.Key.SetFloat(SmoothnessId, entry.Value * factor);
            }

            _scaled = factor != 1f;
        }
    }
}
