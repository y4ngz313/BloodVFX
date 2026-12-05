using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The limbs a Partial, Split or Tear outcome takes off a kept body (#1414). Travels in
    /// GibPartial.v1, so the values never change. Unlike <see cref="BloodFXGibLimbs"/> (the
    /// config's head/arm/leg) each bit names one side.
    /// </summary>
    [Flags]
    internal enum BloodFXGibPartialLimb : byte
    {
        None = 0,
        Head = 1,
        ArmLeft = 2,
        ArmRight = 4,
        LegLeft = 8,
        LegRight = 16
    }

    /// <summary>Masks, sides and rig names of <see cref="BloodFXGibPartialLimb"/>. Plain BCL.</summary>
    internal static class BloodFXGibPartialLimbs
    {
        /// <summary>Every defined limb bit.</summary>
        internal const byte AllMask = 0x1F;

        /// <summary>How many limb bits exist; bit <c>i</c> (0..LimbCount-1) is <c>1 &lt;&lt; i</c>.</summary>
        internal const int LimbCount = 5;

        /// <summary>True when <paramref name="mask"/> sets no bit outside <see cref="AllMask"/>.</summary>
        internal static bool IsValidMask(byte mask)
        {
            return (mask & ~AllMask) == 0;
        }

        /// <summary>How many limb bits <paramref name="limbs"/> sets; bits outside <see cref="AllMask"/> do not count.</summary>
        internal static int Count(BloodFXGibPartialLimb limbs)
        {
            int bits = (byte)limbs & AllMask;
            int count = 0;
            while (bits != 0)
            {
                bits &= bits - 1;
                count++;
            }

            return count;
        }

        /// <summary>True when <paramref name="limb"/> is exactly one defined limb.</summary>
        internal static bool IsSingle(BloodFXGibPartialLimb limb)
        {
            return IsValidMask((byte)limb) && Count(limb) == 1;
        }

        /// <summary>The config's limb kinds spread to both sides: Arm is ArmLeft and ArmRight, Leg is LegLeft and LegRight.</summary>
        internal static BloodFXGibPartialLimb Expand(BloodFXGibLimbs allowed)
        {
            BloodFXGibPartialLimb limbs = BloodFXGibPartialLimb.None;
            if ((allowed & BloodFXGibLimbs.Head) != 0)
                limbs |= BloodFXGibPartialLimb.Head;
            if ((allowed & BloodFXGibLimbs.Arm) != 0)
                limbs |= BloodFXGibPartialLimb.ArmLeft | BloodFXGibPartialLimb.ArmRight;
            if ((allowed & BloodFXGibLimbs.Leg) != 0)
                limbs |= BloodFXGibPartialLimb.LegLeft | BloodFXGibPartialLimb.LegRight;
            return limbs;
        }

        /// <summary>
        /// The vanilla ragdoll bone whose subtree is the limb (the names
        /// <c>BloodFXWoundBones</c> already resolves on a corpse); null unless
        /// <paramref name="limb"/> is exactly one limb.
        /// </summary>
        internal static string RootBoneName(BloodFXGibPartialLimb limb)
        {
            switch (limb)
            {
                case BloodFXGibPartialLimb.Head:
                    return "spine.004";
                case BloodFXGibPartialLimb.ArmLeft:
                    return "arm.L_upper";
                case BloodFXGibPartialLimb.ArmRight:
                    return "arm.R_upper";
                case BloodFXGibPartialLimb.LegLeft:
                    return "thigh.L";
                case BloodFXGibPartialLimb.LegRight:
                    return "thigh.R";
                default:
                    return null;
            }
        }

        /// <summary>The gib piece category a torn <paramref name="limb"/> spawns. Throws unless it is exactly one limb.</summary>
        internal static BloodFXGibCategory PieceCategory(BloodFXGibPartialLimb limb)
        {
            switch (limb)
            {
                case BloodFXGibPartialLimb.Head:
                    return BloodFXGibCategory.Head;
                case BloodFXGibPartialLimb.ArmLeft:
                    return BloodFXGibCategory.ArmLeft;
                case BloodFXGibPartialLimb.ArmRight:
                    return BloodFXGibCategory.ArmRight;
                case BloodFXGibPartialLimb.LegLeft:
                    return BloodFXGibCategory.LegLeft;
                case BloodFXGibPartialLimb.LegRight:
                    return BloodFXGibCategory.LegRight;
                default:
                    throw new ArgumentOutOfRangeException(nameof(limb), limb, "A piece needs exactly one limb.");
            }
        }
    }
}
