using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Rigid (position and rotation only) frames for pools and footprints that travel between
    /// machines (#1301). A null parent is the world. Scale is ignored on purpose: a pose local to
    /// the ship or a NetworkObject must mean the same metres on every machine, and the projectors
    /// are scale-invariant anyway.
    /// </summary>
    internal static class BloodFXRigidFrame
    {
        internal static Vector3 ToLocal(Transform parent, Vector3 world)
        {
            return parent == null ? world : Quaternion.Inverse(parent.rotation) * (world - parent.position);
        }

        internal static Vector3 ToWorld(Transform parent, Vector3 local)
        {
            return parent == null ? local : parent.position + parent.rotation * local;
        }

        internal static Quaternion ToLocal(Transform parent, Quaternion world)
        {
            return parent == null ? world : Quaternion.Inverse(parent.rotation) * world;
        }

        internal static Quaternion ToWorld(Transform parent, Quaternion local)
        {
            return parent == null ? local : parent.rotation * local;
        }
    }
}
