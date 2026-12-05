using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What a ragdoll prefab already lacks, classified by its name (#1414).</summary>
    internal enum BloodFXGibRagdollVariant : byte
    {
        /// <summary>Any other ragdoll (burnt, electrocuted, spring, ...), or an unknown name.</summary>
        Other = 0,

        /// <summary>The ordinary ragdoll, exactly <c>PlayerRagdoll</c>.</summary>
        Plain = 1,

        /// <summary>Cut at the waist (the Barber's).</summary>
        SlicedInHalf = 2,

        /// <summary>Spawns without a head.</summary>
        HeadGone = 3,

        /// <summary>Its head bursts off on its own.</summary>
        HeadBurst = 4
    }

    /// <summary>The variants <see cref="BloodFXGibRagdollIndices.Resolve"/> could not find.</summary>
    [Flags]
    internal enum BloodFXGibRagdollMissing : byte
    {
        None = 0,
        Plain = 1,
        Sliced = 2,
        HeadGone = 4,
        HeadBurst = 8
    }

    /// <summary>
    /// The indices into <c>StartOfRound.playerRagdolls</c> of the ragdolls the Partial outcomes
    /// swap to (#1414). Resolved by prefab name, never by a hard-coded index: another mod may
    /// append or reorder ragdolls. -1 is a variant that did not resolve; that sub-mode is then
    /// unavailable and the death keeps its own ragdoll.
    /// </summary>
    internal readonly struct BloodFXGibRagdollIndices
    {
        internal const string PlainName = "PlayerRagdoll";
        internal const string SlicedPrefix = "PlayerRagdollSlicedInHalf";
        internal const string HeadGonePrefix = "PlayerRagdollHeadGone";
        internal const string HeadBurstPrefix = "PlayerRagdollHeadBurst";

        /// <summary>Nothing resolved.</summary>
        internal static readonly BloodFXGibRagdollIndices Unresolved = new BloodFXGibRagdollIndices(-1, -1, -1, -1);

        internal readonly int Plain;
        internal readonly int Sliced;
        internal readonly int HeadGone;
        internal readonly int HeadBurst;

        internal BloodFXGibRagdollIndices(int plain, int sliced, int headGone, int headBurst)
        {
            Plain = plain;
            Sliced = sliced;
            HeadGone = headGone;
            HeadBurst = headBurst;
        }

        /// <summary>Every variant that did not resolve; the caller logs them once.</summary>
        internal BloodFXGibRagdollMissing Missing
        {
            get
            {
                BloodFXGibRagdollMissing missing = BloodFXGibRagdollMissing.None;
                if (Plain < 0)
                    missing |= BloodFXGibRagdollMissing.Plain;
                if (Sliced < 0)
                    missing |= BloodFXGibRagdollMissing.Sliced;
                if (HeadGone < 0)
                    missing |= BloodFXGibRagdollMissing.HeadGone;
                if (HeadBurst < 0)
                    missing |= BloodFXGibRagdollMissing.HeadBurst;
                return missing;
            }
        }

        /// <summary>The resolved index of <paramref name="variant"/>; -1 when it did not resolve or is <see cref="BloodFXGibRagdollVariant.Other"/>.</summary>
        internal int IndexOf(BloodFXGibRagdollVariant variant)
        {
            switch (variant)
            {
                case BloodFXGibRagdollVariant.Plain:
                    return Plain;
                case BloodFXGibRagdollVariant.SlicedInHalf:
                    return Sliced;
                case BloodFXGibRagdollVariant.HeadGone:
                    return HeadGone;
                case BloodFXGibRagdollVariant.HeadBurst:
                    return HeadBurst;
                default:
                    return -1;
            }
        }

        /// <summary>
        /// Finds each variant in <paramref name="prefabNames"/> (the names of
        /// <c>playerRagdolls</c>, in order): plain is the exact name, the others the first name
        /// that starts with their prefix (ordinal). Null or empty names are skipped; a null list
        /// resolves nothing.
        /// </summary>
        internal static BloodFXGibRagdollIndices Resolve(IReadOnlyList<string> prefabNames)
        {
            if (prefabNames == null)
                return Unresolved;

            int plain = -1;
            int sliced = -1;
            int headGone = -1;
            int headBurst = -1;
            for (int i = 0; i < prefabNames.Count; i++)
            {
                string name = prefabNames[i];
                if (string.IsNullOrEmpty(name))
                    continue;

                switch (Match(name))
                {
                    case BloodFXGibRagdollVariant.Plain:
                        if (plain < 0)
                            plain = i;
                        break;
                    case BloodFXGibRagdollVariant.SlicedInHalf:
                        if (sliced < 0)
                            sliced = i;
                        break;
                    case BloodFXGibRagdollVariant.HeadGone:
                        if (headGone < 0)
                            headGone = i;
                        break;
                    case BloodFXGibRagdollVariant.HeadBurst:
                        if (headBurst < 0)
                            headBurst = i;
                        break;
                }
            }

            return new BloodFXGibRagdollIndices(plain, sliced, headGone, headBurst);
        }

        internal static BloodFXGibRagdollVariant Match(string prefabName)
        {
            if (string.Equals(prefabName, PlainName, StringComparison.Ordinal))
                return BloodFXGibRagdollVariant.Plain;
            if (prefabName.StartsWith(SlicedPrefix, StringComparison.Ordinal))
                return BloodFXGibRagdollVariant.SlicedInHalf;
            if (prefabName.StartsWith(HeadGonePrefix, StringComparison.Ordinal))
                return BloodFXGibRagdollVariant.HeadGone;
            if (prefabName.StartsWith(HeadBurstPrefix, StringComparison.Ordinal))
                return BloodFXGibRagdollVariant.HeadBurst;
            return BloodFXGibRagdollVariant.Other;
        }
    }

    /// <summary>Which ragdoll a Partial death spawns, and what a spawned ragdoll already lacks (#1414). Plain BCL.</summary>
    internal static class BloodFXGibPartialVariants
    {
        private const string CloneSuffix = "(Clone)";

        // Vanilla spawns no grab item for this index (PlayerControllerB.cs:6903) and parents its
        // ragdoll to mapPropsContainer (:6999), so a body at 9 cannot be carried: a swap never
        // starts from it or lands on it.
        private const int NoGrabItemDeathAnimation = 9;

        /// <summary>
        /// A spawned ragdoll's variant from its instance name: Unity's trailing
        /// <c>(Clone)</c> is stripped, then the prefab rules of
        /// <see cref="BloodFXGibRagdollIndices.Resolve"/> apply (ordinal). Null or empty is Other.
        /// </summary>
        internal static BloodFXGibRagdollVariant Classify(string instanceName)
        {
            if (string.IsNullOrEmpty(instanceName))
                return BloodFXGibRagdollVariant.Other;

            string name = instanceName;
            while (name.EndsWith(CloneSuffix, StringComparison.Ordinal))
                name = name.Substring(0, name.Length - CloneSuffix.Length).TrimEnd();

            return name.Length == 0 ? BloodFXGibRagdollVariant.Other : BloodFXGibRagdollIndices.Match(name);
        }

        /// <summary>
        /// The <c>deathAnimation</c> the owner's KillPlayer prefix hands vanilla (#1414 D-d, D-e).
        /// Split: the sliced ragdoll when it resolved. Partial taking the head: a head variant
        /// (seeded pick among the resolved ones) only when <paramref name="originalDeathAnimation"/>
        /// is the resolved plain ragdoll, so a special ragdoll (burnt, electrocuted, spring, ...)
        /// is never replaced. Vanilla's index 9 is never left or taken. Anything else keeps the
        /// original.
        /// </summary>
        internal static int ChooseDeathAnimation(
            BloodFXGibKind kind,
            BloodFXGibPartialLimb limb,
            int originalDeathAnimation,
            in BloodFXGibRagdollIndices indices,
            uint rollSeed)
        {
            if (originalDeathAnimation == NoGrabItemDeathAnimation)
                return originalDeathAnimation;

            if (kind == BloodFXGibKind.Split)
                return indices.Sliced >= 0 && indices.Sliced != NoGrabItemDeathAnimation ? indices.Sliced : originalDeathAnimation;

            if (kind != BloodFXGibKind.Partial
                || limb != BloodFXGibPartialLimb.Head
                || indices.Plain < 0
                || originalDeathAnimation != indices.Plain)
            {
                return originalDeathAnimation;
            }

            BloodFXGibRagdollVariant variant = BloodFXGibPartialPlan.PickHeadVariant(rollSeed, indices.HeadGone >= 0, indices.HeadBurst >= 0);
            int index = indices.IndexOf(variant);
            return variant == BloodFXGibRagdollVariant.Plain || index < 0 || index == NoGrabItemDeathAnimation
                ? originalDeathAnimation
                : index;
        }

        /// <summary>
        /// The <c>deathAnimation</c> of a head crush: the head-gone ragdoll for every original
        /// except vanilla's index 9, which is never left, and an unresolved head-gone ragdoll,
        /// which keeps the original. There is no roll: a crush never picks the head-burst ragdoll.
        /// </summary>
        internal static bool TryCrushDeathAnimation(int originalDeathAnimation, in BloodFXGibRagdollIndices indices, out int deathAnimation)
        {
            bool swap = originalDeathAnimation != NoGrabItemDeathAnimation
                && indices.HeadGone >= 0
                && indices.HeadGone != NoGrabItemDeathAnimation;
            deathAnimation = swap ? indices.HeadGone : originalDeathAnimation;
            return swap;
        }
    }
}
