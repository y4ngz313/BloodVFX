namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What the loader measured on one gib prefab. Gathered by BloodFXAssets.</summary>
    internal readonly struct BloodFXGibPrefabShape
    {
        /// <summary>MeshFilters anywhere in the prefab.</summary>
        internal readonly int MeshFilterCount;

        /// <summary>The (single) MeshFilter has a mesh assigned.</summary>
        internal readonly bool MeshAssigned;

        /// <summary>A MeshRenderer sits on the same GameObject as the (single) MeshFilter.</summary>
        internal readonly bool RendererBesideFilter;

        /// <summary>SkinnedMeshRenderers anywhere in the prefab.</summary>
        internal readonly int SkinnedRendererCount;

        /// <summary>Colliders anywhere in the prefab, root included.</summary>
        internal readonly int ColliderCount;

        /// <summary>Colliders on the root GameObject.</summary>
        internal readonly int RootColliderCount;

        /// <summary>The root collider is a Box, Sphere or Capsule collider.</summary>
        internal readonly bool RootColliderIsPrimitive;

        /// <summary>Rigidbodies anywhere in the prefab.</summary>
        internal readonly int RigidbodyCount;

        internal BloodFXGibPrefabShape(
            int meshFilterCount,
            bool meshAssigned,
            bool rendererBesideFilter,
            int skinnedRendererCount,
            int colliderCount,
            int rootColliderCount,
            bool rootColliderIsPrimitive,
            int rigidbodyCount)
        {
            MeshFilterCount = meshFilterCount;
            MeshAssigned = meshAssigned;
            RendererBesideFilter = rendererBesideFilter;
            SkinnedRendererCount = skinnedRendererCount;
            ColliderCount = colliderCount;
            RootColliderCount = rootColliderCount;
            RootColliderIsPrimitive = rootColliderIsPrimitive;
            RigidbodyCount = rigidbodyCount;
        }
    }

    /// <summary>
    /// The gib asset contract the loader enforces (#1301 asset contract, "Gib authoring"). Plain BCL.
    ///
    /// <para>A gib piece is one static mesh (MeshFilter with a mesh and a MeshRenderer beside it,
    /// no skinned renderer) with exactly one primitive collider on its root and no Rigidbody: the
    /// runtime adds physics, layers and lifetime itself, and a prefab that brings its own would
    /// either fight that or collide with players.</para>
    /// </summary>
    internal static class BloodFXGibPrefabContract
    {
        /// <summary>Null when the prefab meets the contract, otherwise the first violation, for the warning.</summary>
        internal static string FindViolation(in BloodFXGibPrefabShape shape)
        {
            if (shape.MeshFilterCount != 1)
                return $"needs exactly one MeshFilter, has {shape.MeshFilterCount}";
            if (!shape.MeshAssigned)
                return "its MeshFilter has no mesh";
            if (!shape.RendererBesideFilter)
                return "has no MeshRenderer beside its MeshFilter";
            if (shape.SkinnedRendererCount > 0)
                return "has a SkinnedMeshRenderer; gib pieces are static meshes";
            if (shape.ColliderCount != 1 || shape.RootColliderCount != 1)
                return $"needs exactly one collider, on the root (has {shape.ColliderCount}, {shape.RootColliderCount} on the root)";
            if (!shape.RootColliderIsPrimitive)
                return "its root collider is not a Box, Sphere or Capsule collider";
            if (shape.RigidbodyCount > 0)
                return "has a Rigidbody; the runtime adds physics itself";

            return null;
        }

        /// <summary>
        /// The kit is usable only whole: one recognizable piece for the head and each limb, plus at
        /// least one chunk. Counts are of prefabs that passed <see cref="FindViolation"/>.
        /// </summary>
        internal static bool IsCompleteKit(int head, int armLeft, int armRight, int legLeft, int legRight, int chunks)
        {
            return head > 0 && armLeft > 0 && armRight > 0 && legLeft > 0 && legRight > 0 && chunks > 0;
        }
    }
}
