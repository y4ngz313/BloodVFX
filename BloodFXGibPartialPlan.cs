using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// A dog's tear plan (#1414): one or two distinct limbs, the first never the head, each torn
    /// at its own offset into the 2 s rotate window that starts when the dog takes the body in its
    /// mouth. Offsets are whole milliseconds so every peer derives the same times from the seed.
    /// </summary>
    internal readonly struct BloodFXGibDogTearPlan
    {
        /// <summary>Earliest tear offset, ms after the pin.</summary>
        internal const int MinOffsetMs = 250;

        /// <summary>Latest tear offset, ms after the pin; inside the 2 s window.</summary>
        internal const int MaxOffsetMs = 1850;

        /// <summary>Least gap between two tears, ms.</summary>
        internal const int MinGapMs = 300;

        private readonly BloodFXGibPartialLimb _limb0;
        private readonly BloodFXGibPartialLimb _limb1;
        private readonly int _offset0Ms;
        private readonly int _offset1Ms;

        /// <summary>1 or 2.</summary>
        internal readonly int Count;

        internal BloodFXGibDogTearPlan(BloodFXGibPartialLimb limb0, int offset0Ms, BloodFXGibPartialLimb limb1, int offset1Ms, int count)
        {
            _limb0 = limb0;
            _offset0Ms = offset0Ms;
            _limb1 = limb1;
            _offset1Ms = offset1Ms;
            Count = count;
        }

        /// <summary>Every planned limb.</summary>
        internal BloodFXGibPartialLimb Mask => Count > 1 ? _limb0 | _limb1 : _limb0;

        /// <summary>Tear <paramref name="index"/> (0..Count-1), in time order.</summary>
        internal BloodFXGibPartialLimb Limb(int index)
        {
            return index == 0 ? _limb0 : _limb1;
        }

        /// <summary>Tear <paramref name="index"/>'s offset after the pin, ms.</summary>
        internal int OffsetMilliseconds(int index)
        {
            return index == 0 ? _offset0Ms : _offset1Ms;
        }

        /// <summary>Tear <paramref name="index"/>'s offset after the pin, seconds.</summary>
        internal float Offset(int index)
        {
            return OffsetMilliseconds(index) / 1000f;
        }

        /// <summary>The offset of <paramref name="limb"/>, ms; -1 when the plan does not tear it.</summary>
        internal int OffsetMillisecondsOf(BloodFXGibPartialLimb limb)
        {
            if (limb == _limb0)
                return _offset0Ms;
            if (Count > 1 && limb == _limb1)
                return _offset1Ms;
            return -1;
        }
    }

    /// <summary>
    /// The seeded choices of the Partial outcomes (#1414): which limb a generic Partial takes,
    /// the dog's tears, the Barber split's chunk count and the head variant. Plain BCL. Every
    /// draw mixes its seed with its own salt through <see cref="BloodFXGibRoll.Mix"/>, so the
    /// owner, the host and every peer get the same answer from the same seed and no draw follows
    /// another (nor the roll's percent channels).
    /// </summary>
    internal static class BloodFXGibPartialPlan
    {
        private const uint GenericLimbSalt = 0x3C6EF372u;
        private const uint DogCountSalt = 0xA54FF53Au;
        private const uint DogFirstSalt = 0x510E527Fu;
        private const uint DogSecondSalt = 0x9B05688Cu;
        private const uint DogOffset0Salt = 0x1F83D9ABu;
        private const uint DogOffset1Salt = 0x5BE0CD19u;
        private const uint ChunkSalt = 0xCBBB9D5Du;
        private const uint HeadVariantSalt = 0x629A292Au;

        /// <summary>Fewest and most chunks a split throws.</summary>
        internal const int MinSplitChunks = 2;
        internal const int MaxSplitChunks = 4;

        // The dog's first tear is never the head (#1414 D-d); a second tear may be.
        private static readonly BloodFXGibPartialLimb[] DogFirstLimbs =
        {
            BloodFXGibPartialLimb.ArmLeft, BloodFXGibPartialLimb.ArmRight, BloodFXGibPartialLimb.LegLeft, BloodFXGibPartialLimb.LegRight
        };

        // The cosine within which two limbs count as equally aligned with the aim.
        private const double AimTieTolerance = 0.01;

        // Body-frame unit direction (+X the victim's right, +Y up, +Z the way they faced) from the
        // pelvis to the middle of each limb of the standing rig, by limb bit: Head, ArmLeft,
        // ArmRight, LegLeft, LegRight. The arms hang beside the chest, above and out from the
        // pelvis; the legs run down from it, slightly apart.
        private static readonly BloodFXGibVec3[] LimbDirections =
        {
            new BloodFXGibVec3(0f, 1f, 0f),
            new BloodFXGibVec3(-0.64f, 0.77f, 0f),
            new BloodFXGibVec3(0.64f, 0.77f, 0f),
            new BloodFXGibVec3(-0.26f, -0.97f, 0f),
            new BloodFXGibVec3(0.26f, -0.97f, 0f)
        };

        /// <summary>
        /// The one limb a generic Partial takes: uniform over <paramref name="allowed"/> spread to
        /// both sides; None when nothing is allowed. The owner and the host both call it with the
        /// death's roll seed and the policy's "Limbs That Can Come Off".
        /// </summary>
        internal static BloodFXGibPartialLimb GenericLimb(uint rollSeed, BloodFXGibLimbs allowed)
        {
            BloodFXGibPartialLimb set = BloodFXGibPartialLimbs.Expand(allowed);
            int count = BloodFXGibPartialLimbs.Count(set);
            if (count == 0)
                return BloodFXGibPartialLimb.None;

            return NthBit(set, (int)(Draw(rollSeed, GenericLimbSalt) % (uint)count));
        }

        /// <summary>
        /// The one limb a velocity-rule Partial takes (#1571): of <paramref name="allowed"/> spread
        /// to both sides, the limb whose direction from the pelvis is most aligned with
        /// <paramref name="aim"/>, the body-frame velocity
        /// (<see cref="BloodFXGibResolver.PartialLimbAim"/>). Limbs within a hair of the best
        /// tie, and the <see cref="GenericLimb"/> draw picks among them; a zero or non-finite aim
        /// ties every limb, which is exactly <see cref="GenericLimb"/>. None when nothing is allowed.
        /// </summary>
        internal static BloodFXGibPartialLimb AimedLimb(uint rollSeed, BloodFXGibLimbs allowed, in BloodFXGibVec3 aim)
        {
            BloodFXGibPartialLimb set = BloodFXGibPartialLimbs.Expand(allowed);
            double speed = aim.Magnitude;
            if (set == BloodFXGibPartialLimb.None || !aim.IsFinite || !(speed > 0.0))
                return GenericLimb(rollSeed, allowed);

            double best = double.NegativeInfinity;
            for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
            {
                if ((set & (BloodFXGibPartialLimb)(1 << bit)) != 0)
                    best = Math.Max(best, Alignment(bit, aim, speed));
            }

            BloodFXGibPartialLimb aligned = BloodFXGibPartialLimb.None;
            for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
            {
                var limb = (BloodFXGibPartialLimb)(1 << bit);
                if ((set & limb) != 0 && Alignment(bit, aim, speed) >= best - AimTieTolerance)
                    aligned |= limb;
            }

            int count = BloodFXGibPartialLimbs.Count(aligned);
            return count == 1 ? aligned : NthBit(aligned, (int)(Draw(rollSeed, GenericLimbSalt) % (uint)count));
        }

        /// <summary>The dog's tear plan, from the host's outcome seed.</summary>
        internal static BloodFXGibDogTearPlan DogTears(uint outcomeSeed)
        {
            int count = 1 + (int)(Draw(outcomeSeed, DogCountSalt) & 1u);
            BloodFXGibPartialLimb first = DogFirstLimbs[Draw(outcomeSeed, DogFirstSalt) % (uint)DogFirstLimbs.Length];

            if (count == 1)
            {
                int only = Between(outcomeSeed, DogOffset0Salt, BloodFXGibDogTearPlan.MinOffsetMs, BloodFXGibDogTearPlan.MaxOffsetMs);
                return new BloodFXGibDogTearPlan(first, only, BloodFXGibPartialLimb.None, -1, 1);
            }

            BloodFXGibPartialLimb rest = (BloodFXGibPartialLimb)BloodFXGibPartialLimbs.AllMask & ~first;
            BloodFXGibPartialLimb second = NthBit(rest, (int)(Draw(outcomeSeed, DogSecondSalt) % (uint)BloodFXGibPartialLimbs.Count(rest)));

            int offset0 = Between(
                outcomeSeed, DogOffset0Salt,
                BloodFXGibDogTearPlan.MinOffsetMs, BloodFXGibDogTearPlan.MaxOffsetMs - BloodFXGibDogTearPlan.MinGapMs);
            int offset1 = Between(
                outcomeSeed, DogOffset1Salt,
                offset0 + BloodFXGibDogTearPlan.MinGapMs, BloodFXGibDogTearPlan.MaxOffsetMs);
            return new BloodFXGibDogTearPlan(first, offset0, second, offset1, 2);
        }

        /// <summary><see cref="MinSplitChunks"/>..<see cref="MaxSplitChunks"/> chunks for a split, from the outcome seed.</summary>
        internal static int SplitChunkCount(uint seed)
        {
            return MinSplitChunks + (int)(Draw(seed, ChunkSalt) % (uint)(MaxSplitChunks - MinSplitChunks + 1));
        }

        /// <summary>
        /// Which head variant replaces a plain ragdoll: a seeded pick when both resolved, the one
        /// that resolved otherwise, <see cref="BloodFXGibRagdollVariant.Plain"/> (no swap) when neither did.
        /// </summary>
        internal static BloodFXGibRagdollVariant PickHeadVariant(uint rollSeed, bool headGone, bool headBurst)
        {
            if (headGone && headBurst)
            {
                return (Draw(rollSeed, HeadVariantSalt) & 1u) == 0u
                    ? BloodFXGibRagdollVariant.HeadGone
                    : BloodFXGibRagdollVariant.HeadBurst;
            }

            if (headGone)
                return BloodFXGibRagdollVariant.HeadGone;
            if (headBurst)
                return BloodFXGibRagdollVariant.HeadBurst;
            return BloodFXGibRagdollVariant.Plain;
        }

        private static uint Draw(uint seed, uint salt)
        {
            unchecked
            {
                return BloodFXGibRoll.Mix(BloodFXGibRoll.Mix(seed ^ salt) + salt);
            }
        }

        // min..max inclusive.
        private static int Between(uint seed, uint salt, int min, int max)
        {
            return min + (int)(Draw(seed, salt) % (uint)(max - min + 1));
        }

        // The index-th set bit of limbs, lowest first.
        private static BloodFXGibPartialLimb NthBit(BloodFXGibPartialLimb limbs, int index)
        {
            for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
            {
                var limb = (BloodFXGibPartialLimb)(1 << bit);
                if ((limbs & limb) == 0)
                    continue;
                if (index == 0)
                    return limb;
                index--;
            }

            return BloodFXGibPartialLimb.None;
        }

        // The cosine between the limb at bit and the aim, whose magnitude is speed.
        private static double Alignment(int bit, in BloodFXGibVec3 aim, double speed)
        {
            BloodFXGibVec3 direction = LimbDirections[bit];
            double length = direction.Magnitude;
            return ((double)direction.X * aim.X + (double)direction.Y * aim.Y + (double)direction.Z * aim.Z) / (length * speed);
        }
    }
}
