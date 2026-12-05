using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Inactive HDRP blood decals kept per prefab (#1301 G4), so a gib's, a death's or a pool's
    /// decal reuses a banked instance instead of paying <c>Object.Instantiate</c> in the frame it
    /// lands, and the round-start prewarm can fill the bank before the first gib. The rules live in
    /// <see cref="BloodFXInstanceBank{TKey,TItem}"/>, the per-prefab targets in
    /// <see cref="BloodFXDecalBankPlan"/>; a target is also that prefab's cap.
    ///
    /// <para>Every Director decal comes from <see cref="Rent"/>, and every decal the registry or the
    /// fade lets go goes to <see cref="Return"/>: banked while its prefab is under its cap, destroyed
    /// past it. A decal this bank did not make (a wound from <see cref="BloodFXBodyWounds"/>) is
    /// destroyed as before. A rented decal is in the state <c>Object.Instantiate(prefab, position,
    /// rotation, parent)</c> gives, because Return puts back everything placement or the fade
    /// changes: the projectors' material (tint or dissolve clone), size, pivot, scale mode, decal
    /// layers, angle fade and fade factor, with the rest of the projector values and the local
    /// scale; nothing adds components or children to a decal.</para>
    ///
    /// <para>The bank root is inactive (set before anything is parented under it, so a banked decal
    /// never registers with HDRP's decal system), hidden and DontDestroyOnLoad. A root or a decal
    /// destroyed elsewhere (a scene unload, a despawned parent) is pruned, never thrown on, and the
    /// root is made again on next use. Before the first prewarm or rent sizes the bank, and whenever
    /// it cannot make an instance, Rent is a plain <c>Object.Instantiate</c>. Client-local and purely
    /// visual, like every decal.</para>
    /// </summary>
    internal static class BloodFXDecalBank
    {
        private const string RootName = "Y4NGZCompany_BloodFXDecalBank";

        private static readonly BloodFXInstanceBank<GameObject, BankedDecal> Bank =
            new BloodFXInstanceBank<GameObject, BankedDecal>(Create, IsAlive, Discard);

        // Scratch for restoring projector state; emptied before RestorePrefabState returns.
        private static readonly List<DecalProjector> InstanceProjectors = new List<DecalProjector>(2);
        private static readonly List<DecalProjector> PrefabProjectors = new List<DecalProjector>(2);

        private static Transform _root;
        private static bool _sized;

        /// <summary>Inactive decals currently banked, after forgetting any something else destroyed.</summary>
        internal static int BankedTotal
        {
            get
            {
                Bank.Prune();
                return Bank.BankedTotal;
            }
        }

        private static bool Usable => (BloodFXBootstrap.Enabled?.Value ?? false) && BloodFXAssets.IsAvailable;

        /// <summary>
        /// Sizes every decal prefab from the current config and tops each up to its target. Returns
        /// the instances added: 0 when the bank is already full, and 0 with nothing banked when blood
        /// is off or the decal assets are missing.
        /// </summary>
        internal static int Prewarm()
        {
            if (!Usable)
                return 0;

            Bank.Prune();
            return Size(true);
        }

        /// <summary>
        /// A decal of <paramref name="prefab"/> at <paramref name="position"/>/<paramref name="rotation"/>
        /// under <paramref name="parent"/>, as <c>Object.Instantiate</c> would place it: a banked one
        /// when the prefab has one, otherwise a new one. Hand it back with <see cref="Return"/>.
        /// </summary>
        internal static GameObject Rent(GameObject prefab, Vector3 position, Quaternion rotation, Transform parent)
        {
            if (prefab == null)
                return null;

            // A null parent would leave the decal in the bank root's DontDestroyOnLoad scene.
            if (parent == null)
                return Object.Instantiate(prefab, position, rotation);

            if (!_sized)
                Size(false);

            BankedDecal banked = Bank.Rent(prefab);
            if (banked == null)
                return Object.Instantiate(prefab, position, rotation, parent);

            banked.InBank = false;
            GameObject instance = banked.gameObject;
            Transform placed = instance.transform;
            placed.SetParent(parent, false);
            placed.SetPositionAndRotation(position, rotation);
            instance.SetActive(prefab.activeSelf);
            return instance;
        }

        /// <summary>
        /// Takes one inactive decal of every spots, wall and puddle prefab out of the bank (making one
        /// for a prefab with none banked), detached from the bank root and in prefab state, and
        /// appends them to <paramref name="into"/>. The caller positions and activates them and must
        /// <see cref="Return"/> each. Returns how many it appended.
        /// </summary>
        internal static int TakeWarmDrawSet(List<GameObject> into)
        {
            if (into == null || !Usable)
                return 0;

            if (!_sized)
                Size(false);

            return TakeOneEach(BloodFXAssets.SpotsPrefabs, into)
                   + TakeOneEach(BloodFXAssets.WallPrefabs, into)
                   + TakeOneEach(BloodFXAssets.PuddlePrefabs, into);
        }

        /// <summary>
        /// Takes back a decal something placed: deactivated, under the bank root and in its prefab's
        /// state while that prefab is under its cap. Otherwise (no bank target, shelf full, or a
        /// decal this bank did not make) it is destroyed as placed, without deactivating or
        /// reparenting it first, since its parent may be mid-destroy. One already destroyed or
        /// already banked is left alone.
        /// </summary>
        internal static void Return(GameObject instance)
        {
            if (instance == null)
                return;

            BankedDecal banked = instance.GetComponent<BankedDecal>();
            if (banked == null)
            {
                Object.Destroy(instance);
                return;
            }

            if (banked.InBank)
                return;

            GameObject prefab = banked.Prefab;
            Transform root = prefab != null && Bank.HasRoomFor(prefab) ? Root() : null;
            if (root == null)
            {
                Object.Destroy(instance);
                return;
            }

            instance.SetActive(false);
            instance.transform.SetParent(root, false);
            RestorePrefabState(instance, prefab);
            banked.InBank = true;
            Bank.Return(prefab, banked);
        }

        /// <summary>
        /// Sets every spots, wall and puddle prefab's target from <see cref="BloodFXDecalBankPlan"/>
        /// and, when <paramref name="fill"/>, tops each up. Returns the instances added.
        /// </summary>
        private static int Size(bool fill)
        {
            _sized = true;
            GameObject[] spots = BloodFXAssets.SpotsPrefabs;
            GameObject[] wall = BloodFXAssets.WallPrefabs;
            GameObject[] puddle = BloodFXAssets.PuddlePrefabs;
            BloodFXDirector.GibSplatterMix(out int sprayDecals, out float wallWeight);
            BloodFXDecalBankQuota quota = BloodFXDecalBankPlan.Quotas(
                Mathf.Max(0, BloodFXBootstrap.WorldDecalCap?.Value ?? 48),
                sprayDecals,
                wallWeight,
                spots.Length,
                wall.Length,
                puddle.Length);

            return SizePool(spots, quota.Spots, fill)
                   + SizePool(wall, quota.Wall, fill)
                   + SizePool(puddle, quota.Puddle, fill);
        }

        private static int SizePool(GameObject[] prefabs, int quota, bool fill)
        {
            int added = 0;
            for (int i = 0; i < prefabs.Length; i++)
            {
                GameObject prefab = prefabs[i];
                if (prefab == null)
                    continue;

                int target = BloodFXDecalBankPlan.Spread(quota, prefabs.Length, i);
                if (fill)
                    added += Bank.Fill(prefab, target);
                else
                    Bank.SetTarget(prefab, target);
            }

            return added;
        }

        private static int TakeOneEach(GameObject[] prefabs, List<GameObject> into)
        {
            int taken = 0;
            for (int i = 0; i < prefabs.Length; i++)
            {
                BankedDecal banked = prefabs[i] != null ? Bank.Rent(prefabs[i]) : null;
                if (banked == null)
                    continue;

                banked.InBank = false;
                banked.transform.SetParent(null, false);
                into.Add(banked.gameObject);
                taken++;
            }

            return taken;
        }

        /// <summary>
        /// Puts back on <paramref name="instance"/> every projector value and the local scale of
        /// <paramref name="prefab"/>. Runs on an inactive decal, so no setter reaches HDRP's decal
        /// system. A dissolve clone the fade swapped on is destroyed by the fade, which owns it; a
        /// tint material is BloodFXTint's shared cache and must not be.
        /// </summary>
        private static void RestorePrefabState(GameObject instance, GameObject prefab)
        {
            instance.transform.localScale = prefab.transform.localScale;

            instance.GetComponentsInChildren(true, InstanceProjectors);
            prefab.GetComponentsInChildren(true, PrefabProjectors);
            int count = Mathf.Min(InstanceProjectors.Count, PrefabProjectors.Count);
            for (int i = 0; i < count; i++)
            {
                DecalProjector projector = InstanceProjectors[i];
                DecalProjector authored = PrefabProjectors[i];
                projector.material = authored.material;
                projector.drawDistance = authored.drawDistance;
                projector.fadeScale = authored.fadeScale;
                projector.startAngleFade = authored.startAngleFade;
                projector.endAngleFade = authored.endAngleFade;
                projector.uvScale = authored.uvScale;
                projector.uvBias = authored.uvBias;
                projector.decalLayerMask = authored.decalLayerMask;
                projector.scaleMode = authored.scaleMode;
                projector.pivot = authored.pivot;
                projector.size = authored.size;
                projector.fadeFactor = authored.fadeFactor;
                projector.enabled = authored.enabled;
            }

            InstanceProjectors.Clear();
            PrefabProjectors.Clear();
        }

        /// <summary>The bank root, made again if something destroyed it (its banked decals went with it and are pruned).</summary>
        private static Transform Root()
        {
            if (_root != null)
                return _root;

            var go = new GameObject(RootName);
            go.SetActive(false);
            go.hideFlags = HideFlags.HideAndDontSave;
            Object.DontDestroyOnLoad(go);
            _root = go.transform;
            return _root;
        }

        private static BankedDecal Create(GameObject prefab)
        {
            Transform root = Root();
            if (prefab == null || root == null)
                return null;

            GameObject instance = Object.Instantiate(prefab, root, false);
            instance.SetActive(false);
            BankedDecal banked = instance.AddComponent<BankedDecal>();
            banked.Prefab = prefab;
            banked.InBank = true;
            return banked;
        }

        private static bool IsAlive(BankedDecal banked)
        {
            return banked != null;
        }

        private static void Discard(BankedDecal banked)
        {
            if (banked != null)
                Object.Destroy(banked.gameObject);
        }

        /// <summary>
        /// Added once when the bank makes a decal: which prefab it is, and whether it is banked now
        /// (so a second Return cannot bank it twice). No per-frame work.
        /// </summary>
        private sealed class BankedDecal : MonoBehaviour
        {
            internal GameObject Prefab;
            internal bool InBank;
        }
    }
}
