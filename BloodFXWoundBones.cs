using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Which half of the body a bone, or the side a hit came from, belongs to.</summary>
    internal enum BloodFXBodySide
    {
        Center,
        Left,
        Right
    }

    /// <summary>Selects the decal geometry profile for a wound bone.</summary>
    internal enum BloodFXWoundRegion
    {
        Torso,
        Arm,
        Leg
    }

    /// <summary>
    /// The player rig bones a body wound may land on, and the choice between them (#1301).
    /// Unity-free so <c>tests/BloodFXBodyBloodRegression</c> can drive the selector with a seeded RNG.
    ///
    /// Names are the vanilla v81 rig names. The live player (<c>Player.prefab</c> under
    /// <c>metarig &gt; spine</c>), the first-person arms rig (<c>playerModelArmsMetarig</c>) and the
    /// corpse (<c>PlayerRagdoll.prefab</c>) all use the same strings, which is what lets a wound move
    /// to the corpse and mirror onto the first-person arms by name.
    ///
    /// The head (<c>spine.004</c>) is deliberately not a wound bone: the helmet covers it. It is a rig
    /// slot only because it ends the chest segment. Hands and feet likewise only end limb segments.
    ///
    /// The selector never invents a hit point. A known direction only narrows WHICH bone; where on
    /// that bone is a cosmetic choice made by the caller along the bone's own segment.
    /// </summary>
    internal static class BloodFXWoundBones
    {
        // ---- wound bones: slots 0..WoundBoneCount-1 ---------------------------------------
        internal const int Chest = 0;
        internal const int UpperAbdomen = 1;
        internal const int LowerAbdomen = 2;
        internal const int UpperArmLeft = 3;
        internal const int LowerArmLeft = 4;
        internal const int UpperArmRight = 5;
        internal const int LowerArmRight = 6;
        internal const int ThighLeft = 7;
        internal const int ShinLeft = 8;
        internal const int ThighRight = 9;
        internal const int ShinRight = 10;
        internal const int WoundBoneCount = 11;

        // ---- joints that only end a wound segment -----------------------------------------
        internal const int Neck = 11;
        internal const int HandLeft = 12;
        internal const int HandRight = 13;
        internal const int FootLeft = 14;
        internal const int FootRight = 15;
        internal const int RigSlotCount = 16;

        /// <summary>
        /// A hit counts as coming from one side once the cosine between the direction it came from
        /// and the body's right axis passes this. Below it the hit is frontal or from behind, and no
        /// side faces it more than the other.
        /// </summary>
        internal const double SideThreshold = 0.35;

        /// <summary>
        /// Weight multiplier for limbs on the side that faces the hit. The opposite side's limbs are
        /// excluded outright: a blow from the right does not reach the far arm through the torso.
        /// </summary>
        private const double FacingSideBoost = 2.0;

        private static readonly string[] Names =
        {
            "spine.003",
            "spine.002",
            "spine.001",
            "arm.L_upper",
            "arm.L_lower",
            "arm.R_upper",
            "arm.R_lower",
            "thigh.L",
            "shin.L",
            "thigh.R",
            "shin.R",
            "spine.004",
            "hand.L",
            "hand.R",
            "foot.L",
            "foot.R",
        };

        private static readonly BloodFXBodySide[] Sides =
        {
            BloodFXBodySide.Center,
            BloodFXBodySide.Center,
            BloodFXBodySide.Center,
            BloodFXBodySide.Left,
            BloodFXBodySide.Left,
            BloodFXBodySide.Right,
            BloodFXBodySide.Right,
            BloodFXBodySide.Left,
            BloodFXBodySide.Left,
            BloodFXBodySide.Right,
            BloodFXBodySide.Right,
            BloodFXBodySide.Center,
            BloodFXBodySide.Left,
            BloodFXBodySide.Right,
            BloodFXBodySide.Left,
            BloodFXBodySide.Right,
        };

        // Joint that ends each wound bone's segment: the next bone down the chain.
        private static readonly int[] SegmentEnds =
        {
            Neck,
            Chest,
            UpperAbdomen,
            LowerArmLeft,
            HandLeft,
            LowerArmRight,
            HandRight,
            ShinLeft,
            FootLeft,
            ShinRight,
            FootRight,
        };

        private static readonly BloodFXWoundRegion[] Regions =
        {
            BloodFXWoundRegion.Torso,
            BloodFXWoundRegion.Torso,
            BloodFXWoundRegion.Torso,
            BloodFXWoundRegion.Arm,
            BloodFXWoundRegion.Arm,
            BloodFXWoundRegion.Arm,
            BloodFXWoundRegion.Arm,
            BloodFXWoundRegion.Leg,
            BloodFXWoundRegion.Leg,
            BloodFXWoundRegion.Leg,
            BloodFXWoundRegion.Leg,
        };

        // Roughly the visible area each bone carries: the chest reads best and is hit most.
        private static readonly double[] Weights =
        {
            3.0,
            2.0,
            1.5,
            1.0,
            1.0,
            1.0,
            1.0,
            1.25,
            1.0,
            1.25,
            1.0,
        };

        internal static string NameOf(int slot)
        {
            return Names[slot];
        }

        /// <summary>Rig slot for a bone name, or -1 when the name is not one this system uses.</summary>
        internal static int SlotOf(string boneName)
        {
            if (string.IsNullOrEmpty(boneName))
                return -1;

            for (int i = 0; i < Names.Length; i++)
            {
                if (string.Equals(Names[i], boneName, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        internal static bool IsWoundBone(int slot)
        {
            return slot >= 0 && slot < WoundBoneCount;
        }

        internal static BloodFXBodySide SideOf(int slot)
        {
            return Sides[slot];
        }

        internal static BloodFXWoundRegion RegionOf(int wound)
        {
            return Regions[wound];
        }

        /// <summary>
        /// Arm wounds are the only ones with a first-person counterpart: the
        /// <c>playerModelArmsMetarig</c> rig carries arms and hands, nothing else.
        /// </summary>
        internal static bool IsArm(int wound)
        {
            return IsWoundBone(wound) && Regions[wound] == BloodFXWoundRegion.Arm;
        }

        /// <summary>The rig slot of the joint that ends <paramref name="wound"/>'s segment.</summary>
        internal static int SegmentEndOf(int wound)
        {
            return SegmentEnds[wound];
        }

        /// <summary>
        /// Fraction of the segment a wound may sit on. Torso segments keep to the lower part so a
        /// chest wound never climbs into the collar and onto the helmet; limbs stay clear of the joints.
        /// </summary>
        internal static void SegmentSpan(int wound, out float from, out float to)
        {
            if (Regions[wound] == BloodFXWoundRegion.Torso)
            {
                from = 0.1f;
                to = 0.6f;
                return;
            }

            from = 0.2f;
            to = 0.8f;
        }

        /// <summary>
        /// Whether a wound on <paramref name="wound"/> keeps its whole projector box above the joint
        /// that ends its segment (#1843). Only the shins: their segment ends at the ankle, 0.079 m
        /// above the floor on the vanilla rig, so a box reaching past it projects blood onto the
        /// floor. Every other segment ends at a joint with more body beyond it.
        /// </summary>
        internal static bool KeepsBoxAboveSegmentEnd(int wound)
        {
            return wound == ShinLeft || wound == ShinRight;
        }

        /// <summary>
        /// The furthest a square projector box of side <paramref name="width"/>, centred on its wound
        /// point, reaches along the bone: half its diagonal. The box projects across the bone and is
        /// rolled to a random angle about that axis, so at the worst roll a corner points straight
        /// along the bone. The vanilla heavy leg box (0.26 m x 1.15 = 0.299 m) reaches 0.211 m.
        /// </summary>
        internal static float BoxReachAlongBone(float width)
        {
            return width * 0.70710678f;
        }

        /// <summary>
        /// Pull the end of a wound span back so a box reaching <paramref name="clearance"/> along the
        /// bone from any point of it stays short of the segment's end joint (#1843): the span ends at
        /// most at <c>1 - clearance / segmentLength</c> and its start never passes its end. A segment
        /// shorter than the clearance collapses the span to its start joint (0), never past the end.
        /// Without a positive length and clearance the span is unchanged. The vanilla shin is 0.586 m
        /// from knee to ankle, so a 0.211 m reach turns its 0.2-0.8 span into 0.2-0.64. The caller
        /// limits the span before drawing from it, so wounds still spread over the whole of it.
        /// </summary>
        internal static void LimitSpanToEndClearance(ref float from, ref float to, float segmentLength, float clearance)
        {
            if (segmentLength <= 0f || clearance <= 0f)
                return;

            float limit = Math.Max(0f, 1f - clearance / segmentLength);
            to = Math.Min(to, limit);
            from = Math.Min(from, to);
        }

        /// <summary>
        /// The span a wound on <paramref name="wound"/> is drawn from, as placement uses it:
        /// <see cref="SegmentSpan"/>, and on a shin (<see cref="KeepsBoxAboveSegmentEnd"/>) limited so
        /// a box of side <paramref name="widestBox"/> stays above the ankle (#1843). The span is
        /// limited before the draw, so wounds still spread instead of stacking at its end. Pass a
        /// <paramref name="segmentLength"/> of 0 when the segment's end joint is unknown: the span is
        /// then unchanged.
        /// </summary>
        internal static void DrawSpan(int wound, float segmentLength, float widestBox, out float from, out float to)
        {
            SegmentSpan(wound, out from, out to);
            if (KeepsBoxAboveSegmentEnd(wound))
                LimitSpanToEndClearance(ref from, ref to, segmentLength, BoxReachAlongBone(widestBox));
        }

        /// <summary>
        /// The side of the body that faces a hit. <paramref name="lateral"/> is the cosine between the
        /// horizontal direction the hit came FROM and the body's right axis (+1 = from the right).
        /// Without a known direction no side is preferred.
        /// </summary>
        internal static BloodFXBodySide FacingSide(bool directionKnown, double lateral)
        {
            if (!directionKnown)
                return BloodFXBodySide.Center;
            if (lateral > SideThreshold)
                return BloodFXBodySide.Right;
            if (lateral < -SideThreshold)
                return BloodFXBodySide.Left;

            return BloodFXBodySide.Center;
        }

        /// <summary>Selection weight of one wound bone for a hit facing <paramref name="facing"/>.</summary>
        internal static double WeightOf(int wound, BloodFXBodySide facing)
        {
            BloodFXBodySide side = Sides[wound];
            if (facing == BloodFXBodySide.Center || side == BloodFXBodySide.Center)
                return Weights[wound];

            return side == facing ? Weights[wound] * FacingSideBoost : 0.0;
        }

        /// <summary>
        /// Pick a wound bone from one uniform roll in [0, 1]. The caller owns the randomness (the game
        /// passes <c>UnityEngine.Random.value</c>, tests a seeded <see cref="System.Random"/>), so the
        /// same roll always yields the same bone. A roll of exactly 1 maps to the last eligible bone.
        /// </summary>
        internal static int Select(double roll, BloodFXBodySide facing)
        {
            double total = 0.0;
            for (int i = 0; i < WoundBoneCount; i++)
                total += WeightOf(i, facing);

            if (roll < 0.0)
                roll = 0.0;
            else if (roll > 1.0)
                roll = 1.0;

            double target = roll * total;
            double accumulated = 0.0;
            int last = Chest;
            for (int i = 0; i < WoundBoneCount; i++)
            {
                double weight = WeightOf(i, facing);
                if (weight <= 0.0)
                    continue;

                last = i;
                accumulated += weight;
                if (target < accumulated)
                    return i;
            }

            return last;
        }
    }
}
