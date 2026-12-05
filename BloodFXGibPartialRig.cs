using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One transform of a ragdoll, flattened for <see cref="BloodFXGibPartialRig.PlanTear"/>.
    /// </summary>
    internal readonly struct BloodFXGibRigBone
    {
        /// <summary>The transform's name.</summary>
        internal readonly string Name;

        /// <summary>Index of the parent bone in the same list; -1 (or any index outside it) for a root.</summary>
        internal readonly int Parent;

        /// <summary>Index into <c>DeadBodyInfo.bodyParts</c> of the Rigidbody on this transform; -1 when none.</summary>
        internal readonly int BodyPartIndex;

        internal BloodFXGibRigBone(string name, int parent, int bodyPartIndex)
        {
            Name = name;
            Parent = parent;
            BodyPartIndex = bodyPartIndex;
        }
    }

    internal enum BloodFXGibTearPlanResult
    {
        /// <summary>The chain is in the lists; tear it.</summary>
        Planned = 0,

        /// <summary>The rig has no bone of the limb's name (or the limb is not exactly one limb).</summary>
        NoBone = 1,

        /// <summary>The chain holds the pin limb or the body's current attached limb; skip this tear.</summary>
        ChainHoldsPin = 2
    }

    /// <summary>
    /// Which bones a tear takes off a ragdoll (#1414 D-d, D-h). Plain BCL: the Unity side flattens
    /// the corpse's transforms (parent-first, as <c>GetComponentsInChildren&lt;Transform&gt;</c>
    /// yields them) and tags each with its <c>DeadBodyInfo.bodyParts</c> index.
    /// </summary>
    internal static class BloodFXGibPartialRig
    {
        /// <summary>
        /// Plans the tear of <paramref name="limb"/>. The chain is the bone whose name is the
        /// limb's root bone name (first exact match, ordinal) and every bone under it, the anchor
        /// first and the rest in list order. <paramref name="chainBodyParts"/> gets the
        /// <c>bodyParts</c> indices in the chain, in the same order.
        ///
        /// <para>Pin rule: a chain holding <paramref name="pinBodyPart"/> (vanilla's universal pin
        /// limb, <c>bodyParts[5]</c>) or <paramref name="attachedBodyPart"/> (the body's current
        /// <c>attachedLimb</c>), either one when it is 0 or more, is refused: tearing it would drop
        /// the body out of the jaw, the grab or the spike.</para>
        ///
        /// <para><paramref name="velocityBodyPart"/> is the body part whose velocity the torn piece
        /// inherits: the anchor's own, else the first chain bone (list order) that has one, else
        /// -1. Both lists are cleared first; on any result but Planned they stay empty and both
        /// outs are -1.</para>
        /// </summary>
        internal static BloodFXGibTearPlanResult PlanTear(
            IReadOnlyList<BloodFXGibRigBone> bones,
            BloodFXGibPartialLimb limb,
            int pinBodyPart,
            int attachedBodyPart,
            List<int> chainBones,
            List<int> chainBodyParts,
            out int anchorBone,
            out int velocityBodyPart)
        {
            chainBones.Clear();
            chainBodyParts.Clear();
            anchorBone = -1;
            velocityBodyPart = -1;

            string rootName = BloodFXGibPartialLimbs.RootBoneName(limb);
            if (rootName == null || bones == null)
                return BloodFXGibTearPlanResult.NoBone;

            int anchor = -1;
            for (int i = 0; i < bones.Count; i++)
            {
                if (string.Equals(bones[i].Name, rootName, System.StringComparison.Ordinal))
                {
                    anchor = i;
                    break;
                }
            }

            if (anchor < 0)
                return BloodFXGibTearPlanResult.NoBone;

            chainBones.Add(anchor);
            for (int i = 0; i < bones.Count; i++)
            {
                if (i != anchor && HasAncestor(bones, i, anchor))
                    chainBones.Add(i);
            }

            for (int i = 0; i < chainBones.Count; i++)
            {
                int part = bones[chainBones[i]].BodyPartIndex;
                if (part < 0)
                    continue;

                if ((pinBodyPart >= 0 && part == pinBodyPart) || (attachedBodyPart >= 0 && part == attachedBodyPart))
                {
                    chainBones.Clear();
                    chainBodyParts.Clear();
                    return BloodFXGibTearPlanResult.ChainHoldsPin;
                }

                chainBodyParts.Add(part);
            }

            anchorBone = anchor;
            velocityBodyPart = chainBodyParts.Count > 0 ? chainBodyParts[0] : -1;
            return BloodFXGibTearPlanResult.Planned;
        }

        // Walks the parents of bone; a parent index outside the list ends the walk, and the walk
        // never takes more steps than there are bones, so a malformed (cyclic) list cannot hang.
        private static bool HasAncestor(IReadOnlyList<BloodFXGibRigBone> bones, int bone, int ancestor)
        {
            int current = bones[bone].Parent;
            for (int steps = 0; steps < bones.Count && current >= 0 && current < bones.Count; steps++)
            {
                if (current == ancestor)
                    return true;
                current = bones[current].Parent;
            }

            return false;
        }
    }
}
