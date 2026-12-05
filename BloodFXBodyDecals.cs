using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Shared geometry and lifetime primitive for blood decals attached to an articulated body.
    /// Callers own material preparation, choose an isolated registry channel, and supply geometry
    /// appropriate to the target bone.
    /// </summary>
    public static class BloodFXBodyDecals
    {
        public readonly struct Profile
        {
            public readonly float Radius;
            public readonly float MinWidth;
            public readonly float MaxWidth;
            public readonly float Depth;
            public readonly float FrontMargin;
            public readonly float HeavyScale;

            public Profile(
                float radius,
                float minWidth,
                float maxWidth,
                float depth,
                float frontMargin,
                float heavyScale)
            {
                Radius = radius;
                MinWidth = minWidth;
                MaxWidth = maxWidth;
                Depth = depth;
                FrontMargin = frontMargin;
                HeavyScale = heavyScale;
            }
        }

        /// <summary>
        /// Place at an already-resolved world-space contact point while parenting the projector to
        /// the matched bone. Used for replicated creature hits: every client receives the same
        /// position, while prefab choice, roll, and size remain cosmetic local variation.
        /// </summary>
        public static GameObject PlaceAt(
            long channelKey,
            Transform anchor,
            Vector3 surface,
            Vector3 direction,
            in Profile profile,
            bool final,
            int cap,
            string label,
            GameObject prefabOverride = null)
        {
            cap = Mathf.Max(0, cap);
            if (cap == 0 || anchor == null)
                return null;

            GameObject prefab = prefabOverride != null ? prefabOverride : BloodFXAssets.BodyPrefab;
            if (prefab == null)
                return null;

            GameObject instance = SpawnAt(anchor, surface, direction, in profile, final, true, prefab, out float size);
            BloodFXDecalRegistry.RegisterBodyDecal(channelKey, instance, cap);

            BloodFXBootstrap.Trace(
                $"body decal {label} bone='{anchor.name}' "
                + $"pos={BloodFXDirector.Format(surface)} prefab='{prefab.name}' "
                + $"size={size:0.###}x{size:0.###}x{profile.Depth:0.###} frontMargin={profile.FrontMargin:0.###} "
                + "path=creature-contact "
                + $"count={BloodFXDecalRegistry.BodyCount(channelKey)}/{cap} "
                + BloodFXDirector.DescribeProjector(instance) + ".");

            return instance;
        }

        /// <summary>
        /// The placement half of <see cref="PlaceAt"/> with no registration: instantiate
        /// <paramref name="prefab"/> at <paramref name="surface"/> parented to <paramref name="anchor"/>,
        /// projecting along <paramref name="direction"/> (incoming; zero means "towards the anchor"),
        /// and size it from <paramref name="profile"/>. The caller registers the instance in whichever
        /// store owns it. <paramref name="heavy"/> applies <see cref="Profile.HeavyScale"/> to a
        /// non-final decal; the final slot is always full heavy width.
        /// </summary>
        internal static GameObject SpawnAt(
            Transform anchor,
            Vector3 surface,
            Vector3 direction,
            in Profile profile,
            bool final,
            bool heavy,
            GameObject prefab,
            out float size)
        {
            Vector3 outward = direction.sqrMagnitude > 0.0001f
                ? -direction.normalized
                : surface - anchor.position;
            if (outward.sqrMagnitude <= 0.0001f)
                outward = anchor.forward;
            if (outward.sqrMagnitude <= 0.0001f)
                outward = Vector3.forward;
            outward.Normalize();

            Quaternion rotation = BloodFXDirector.ProjectAlong(-outward)
                                  * Quaternion.AngleAxis(Random.Range(0f, 360f), Vector3.forward);
            GameObject instance = Object.Instantiate(prefab, surface, rotation, anchor);
            size = final
                ? profile.MaxWidth * profile.HeavyScale
                : Random.Range(profile.MinWidth, profile.MaxWidth) * (heavy ? profile.HeavyScale : 1f);

            BloodFXDirector.ApplyProjectorScale(instance, size, profile.Depth, profile.FrontMargin);
            return instance;
        }

        /// <summary>
        /// A contact point on the surface of the limb or torso segment that runs from
        /// <paramref name="bone"/> to <paramref name="segmentEnd"/>, <paramref name="along"/> of the way
        /// down it and <paramref name="radius"/> out from its axis. The outward side faces where a
        /// known <paramref name="hitDirection"/> came from, otherwise a random side of the segment.
        /// <paramref name="inward"/> is the projection direction back into the segment.
        ///
        /// This is not a hit point and does not pretend to be one: vanilla replicates no contact
        /// position for player damage, so this only places a plausible wound on the chosen bone. With
        /// no segment end (a rig missing that joint) it degrades to the bone's own position around a
        /// vertical axis, which is the single-torso-stamp geometry this replaced.
        /// </summary>
        internal static Vector3 SegmentSurface(
            Transform bone,
            Transform segmentEnd,
            float along,
            Vector3 hitDirection,
            float radius,
            out Vector3 inward)
        {
            Vector3 start = bone.position;
            Vector3 axis = segmentEnd != null ? segmentEnd.position - start : Vector3.zero;
            float length = axis.magnitude;
            Vector3 point = start;
            if (length > 0.0001f)
            {
                axis /= length;
                point = start + axis * (length * Mathf.Clamp01(along));
            }
            else
            {
                axis = Vector3.up;
            }

            Vector3 outward = hitDirection.sqrMagnitude > 0.0001f ? -hitDirection : Vector3.zero;
            outward -= axis * Vector3.Dot(outward, axis);
            if (outward.sqrMagnitude <= 0.0001f)
                outward = RandomPerpendicular(axis);
            outward.Normalize();

            inward = -outward;
            return point + outward * radius;
        }

        /// <summary>
        /// Move a body decal onto the same-named bone of another rig (the corpse), keeping its pose
        /// relative to the bone. The rigs share bone names and bone frames, so the local pose is the
        /// same spot on the same mesh.
        /// </summary>
        internal static void MoveToBone(Transform decal, Transform bone)
        {
            decal.SetParent(bone, false);
        }

        /// <summary>
        /// Clone a body decal onto the same-named bone of another rig (the first-person arms), with
        /// the same pose relative to that bone. The clone carries the original's projector size,
        /// pivot, layer mask, material and enabled state, so clone before the local body gate
        /// (#1843) switches the original off.
        /// </summary>
        internal static GameObject MirrorOnto(GameObject decal, Transform bone)
        {
            return Object.Instantiate(decal, bone, false);
        }

        /// <summary>
        /// Switch a body decal's projector on or off (#1843), found the way
        /// <see cref="BloodFXDirector.ApplyProjectorScale"/> finds it. Writes only on a change; a
        /// destroyed decal or one without a projector is left alone. Called on gate changes only.
        /// </summary>
        internal static void SetProjectorEnabled(GameObject decal, bool enabled)
        {
            if (decal == null)
                return;

            DecalProjector projector = decal.GetComponent<DecalProjector>();
            if (projector == null)
                projector = decal.GetComponentInChildren<DecalProjector>(true);
            if (projector != null && projector.enabled != enabled)
                projector.enabled = enabled;
        }

        private static Vector3 RandomPerpendicular(Vector3 axis)
        {
            for (int i = 0; i < 4; i++)
            {
                Vector3 sample = Random.onUnitSphere;
                sample -= axis * Vector3.Dot(sample, axis);
                if (sample.sqrMagnitude > 0.0001f)
                    return sample;
            }

            return Vector3.Cross(axis, Mathf.Abs(axis.y) < 0.9f ? Vector3.up : Vector3.forward);
        }
    }
}
