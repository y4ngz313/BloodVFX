using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Why a host post-death corpse impact gib request was accepted or refused.</summary>
    internal enum BloodFXGibCorpseVerdict : byte
    {
        Accepted,
        NotHost,
        Unavailable,
        NoPolicy,
        BadSlot,
        BadSourceKey,
        BadGeometry,
        NoCorpse,
        CorpseHeld,
        AlreadyGibbed,
        SourceOff,
        KindNotAllowed,
        NoCapablePeers,
        ChanceMissed
    }

    /// <summary>Outcome of the host's post-death corpse impact gib decision. Plain BCL.</summary>
    internal readonly struct BloodFXGibCorpseDecision
    {
        internal readonly BloodFXGibCorpseVerdict Verdict;
        internal readonly BloodFXGibKind Kind;
        internal readonly string CanonicalKey;
        internal readonly BloodFXGibPartialLimb TearLimb;

        internal BloodFXGibCorpseDecision(
            BloodFXGibCorpseVerdict verdict,
            BloodFXGibKind kind,
            string canonicalKey,
            BloodFXGibPartialLimb tearLimb)
        {
            Verdict = verdict;
            Kind = kind;
            CanonicalKey = canonicalKey ?? string.Empty;
            TearLimb = tearLimb;
        }

        internal bool Accepted => Verdict == BloodFXGibCorpseVerdict.Accepted;
    }

    /// <summary>Host-side facts fed into <see cref="BloodFXGibCorpsePlan.Decide"/>. Plain BCL.</summary>
    internal readonly struct BloodFXGibCorpseContext
    {
        internal readonly bool IsHost;
        internal readonly bool GibKitReady;
        internal readonly int Slot;
        internal readonly bool HasIntactCorpse;
        internal readonly bool CorpseHeld;
        internal readonly bool AlreadyGibbed;
        internal readonly bool CanDetonateFull;
        internal readonly bool CanTearPartial;
        internal readonly BloodFXGibPartialLimb TearableLimbs;
        internal readonly float CorpseYaw;
        internal readonly uint RollSeed;

        internal BloodFXGibCorpseContext(
            bool isHost,
            bool gibKitReady,
            int slot,
            bool hasIntactCorpse,
            bool corpseHeld,
            bool alreadyGibbed,
            bool canDetonateFull,
            bool canTearPartial,
            BloodFXGibPartialLimb tearableLimbs,
            float corpseYaw,
            uint rollSeed)
        {
            IsHost = isHost;
            GibKitReady = gibKitReady;
            Slot = slot;
            HasIntactCorpse = hasIntactCorpse;
            CorpseHeld = corpseHeld;
            AlreadyGibbed = alreadyGibbed;
            CanDetonateFull = canDetonateFull;
            CanTearPartial = canTearPartial;
            TearableLimbs = tearableLimbs;
            CorpseYaw = corpseYaw;
            RollSeed = rollSeed;
        }
    }

    /// <summary>
    /// Host-authoritative policy decision, rebound-plane launch geometry and limb choice for
    /// post-death corpse detonation on hard wall/floor impact (<c>Creature.ThrowImpact</c>). Plain
    /// BCL so <c>tests/BloodFXGibRegression</c> proves every rule and invariant deterministically.
    /// </summary>
    internal static class BloodFXGibCorpsePlan
    {
        /// <summary>Minimum squared length of a valid impact surface normal.</summary>
        internal const float MinNormalSqrMagnitude = 0.0001f;

        /// <summary>Outward offset from the struck surface so spawned pieces clear the wall/floor (m).</summary>
        internal const float SurfaceStandOffMetres = 0.35f;

        /// <summary>Cluster radius parallel to the struck wall/floor plane (m).</summary>
        internal const float ClusterPlaneRadius = 0.26f;

        /// <summary>Cluster depth outward from the struck surface, strictly non-negative (m).</summary>
        internal const float ClusterOutwardDepth = 0.22f;

        /// <summary>Fraction of inward impact speed reflected back along the surface normal.</summary>
        internal const float ReboundRestitution = 0.45f;

        /// <summary>Minimum outward normal rebound speed (m/s) so pieces always clear the surface.</summary>
        internal const float MinReboundNormalSpeed = 4.5f;

        /// <summary>Fraction of tangential glancing velocity carried into the rebound plane.</summary>
        internal const float TangentialRetention = 0.6f;

        /// <summary>Minimum outward normal velocity (m/s) guaranteed for every launched piece.</summary>
        internal const float MinPieceNormalSpeed = 1.5f;

        /// <summary>Vertical normal threshold separating wall impacts from floor/ceiling impacts.</summary>
        internal const float WallNormalUpLimit = 0.7f;

        private const float TangentialCarryFraction = 0.35f;
        private const float MaxTangentialCarry = 4.5f;
        private const float WallUpLiftMin = 2.5f;
        private const float WallUpLiftMax = 5.5f;

        // Full-strength speed bands (m/s): tangent plane, then outward normal.
        private const float ChunkPlaneMin = 5.5f;
        private const float ChunkPlaneMax = 11f;
        private const float ChunkNormalMin = 3.5f;
        private const float ChunkNormalMax = 7.5f;
        private const float LimbPlaneMin = 4f;
        private const float LimbPlaneMax = 8f;
        private const float LimbNormalMin = 2.5f;
        private const float LimbNormalMax = 5.5f;
        private const float TrunkPlaneMin = 2f;
        private const float TrunkPlaneMax = 4.5f;
        private const float TrunkNormalMin = 1.5f;
        private const float TrunkNormalMax = 3.5f;

        private const uint BothSplitSalt = 0xD370A7E1u;
        private const uint CorpseLaunchSalt = 0xC0495E1Du;
        private const uint LimbPickSalt = 0x7E48C0DEu;
        private const float TwoPi = (float)(2.0 * Math.PI);

        private const double AimTieTolerance = 0.01;

        // Same body-frame unit limb directions as BloodFXGibPartialPlan (Head, ArmL, ArmR, LegL, LegR).
        private static readonly BloodFXGibVec3[] LimbDirections =
        {
            new BloodFXGibVec3(0f, 1f, 0f),
            new BloodFXGibVec3(-0.64f, 0.77f, 0f),
            new BloodFXGibVec3(0.64f, 0.77f, 0f),
            new BloodFXGibVec3(-0.26f, -0.97f, 0f),
            new BloodFXGibVec3(0.26f, -0.97f, 0f)
        };

        /// <summary>Validates impact point, normal and velocity (finite; normal non-zero and non-overflowing).</summary>
        internal static bool IsValidGeometry(
            in BloodFXGibVec3 impactPoint, in BloodFXGibVec3 impactNormal, in BloodFXGibVec3 impactVelocity)
        {
            if (!impactPoint.IsFinite || !impactNormal.IsFinite || !impactVelocity.IsFinite)
                return false;

            double sqr = (double)impactNormal.X * impactNormal.X
                + (double)impactNormal.Y * impactNormal.Y
                + (double)impactNormal.Z * impactNormal.Z;
            return sqr > MinNormalSqrMagnitude && sqr <= float.MaxValue;
        }

        /// <summary>Unit-length copy of <paramref name="normal"/>; falls back to +Y if invalid.</summary>
        internal static BloodFXGibVec3 NormalizeNormal(in BloodFXGibVec3 normal)
        {
            if (!normal.IsFinite)
                return new BloodFXGibVec3(0f, 1f, 0f);

            double sqr = (double)normal.X * normal.X + (double)normal.Y * normal.Y + (double)normal.Z * normal.Z;
            if (!(sqr > MinNormalSqrMagnitude) || sqr > float.MaxValue)
                return new BloodFXGibVec3(0f, 1f, 0f);

            double inv = 1.0 / Math.Sqrt(sqr);
            return new BloodFXGibVec3((float)(normal.X * inv), (float)(normal.Y * inv), (float)(normal.Z * inv));
        }

        /// <summary>
        /// Decides whether the host authorizes a post-death Full corpse detonation or Partial limb
        /// tear under <paramref name="policy"/> for <paramref name="sourceKey"/>. Under <c>Both</c>,
        /// rolls 50/50 when both paths are capable; falls back to whichever path is capable if only
        /// one can run (for example, a mixed-version lobby lacking <c>GibCorpseDetonate</c> degrades
        /// cleanly to <c>Partial</c> when <c>GibImpactTear</c> is available).
        /// </summary>
        internal static BloodFXGibCorpseDecision Decide(
            in BloodFXGibCorpseContext context,
            in BloodFXPolicy policy,
            string sourceKey,
            in BloodFXGibVec3 impactPoint,
            in BloodFXGibVec3 impactNormal,
            in BloodFXGibVec3 impactVelocity)
        {
            if (!context.IsHost)
                return Refused(BloodFXGibCorpseVerdict.NotHost);
            if (!context.GibKitReady)
                return Refused(BloodFXGibCorpseVerdict.Unavailable);
            if (!policy.GibAllowed || !policy.HasRules)
                return Refused(BloodFXGibCorpseVerdict.NoPolicy);
            if (context.Slot < 0 || context.Slot >= BloodFXGibLedger.MaxSlots)
                return Refused(BloodFXGibCorpseVerdict.BadSlot);
            if (!BloodFXGibSourceTable.IsValidKey(sourceKey))
                return Refused(BloodFXGibCorpseVerdict.BadSourceKey);
            if (!IsValidGeometry(impactPoint, impactNormal, impactVelocity))
                return Refused(BloodFXGibCorpseVerdict.BadGeometry);
            if (!context.HasIntactCorpse)
                return Refused(BloodFXGibCorpseVerdict.NoCorpse);
            if (context.CorpseHeld)
                return Refused(BloodFXGibCorpseVerdict.CorpseHeld);
            if (context.AlreadyGibbed)
                return Refused(BloodFXGibCorpseVerdict.AlreadyGibbed);

            byte allowedMask;
            byte chance;
            string canonicalKey;
            if (policy.TryGetAllowance(sourceKey, out BloodFXGibSourceAllowance allowance))
            {
                canonicalKey = allowance.SourceKey;
                if (allowance.KindMask == 0)
                    return Refused(BloodFXGibCorpseVerdict.SourceOff, canonicalKey);

                allowedMask = (byte)(allowance.KindMask & BloodFXGibSourceAllowances.ThrowImpactKindMask);
                if (allowedMask == 0)
                    return Refused(BloodFXGibCorpseVerdict.KindNotAllowed, canonicalKey);

                chance = allowance.Chance;
            }
            else
            {
                int ruleIndex = BloodFXGibSourceTable.RuleIndexFor(sourceKey);
                canonicalKey = BloodFXGibSourceTable.Canonical(sourceKey);
                BloodFXGibSourceRule rule = policy.Rules.Source(ruleIndex);
                if (rule.Kind == BloodFXGibKind.None || !BloodFXGibSourceTable.Allows(ruleIndex, rule.Kind))
                    return Refused(BloodFXGibCorpseVerdict.SourceOff, canonicalKey);

                byte bit = BloodFXGibKinds.Bit(rule.Kind);
                if ((bit & BloodFXGibSourceAllowances.ThrowImpactKindMask) == 0)
                    return Refused(BloodFXGibCorpseVerdict.KindNotAllowed, canonicalKey);

                allowedMask = bit;
                chance = rule.Chance;
            }

            bool fullAllowed = (allowedMask & BloodFXGibKinds.Bit(BloodFXGibKind.Full)) != 0;
            bool partialAllowed = (allowedMask & BloodFXGibKinds.Bit(BloodFXGibKind.Partial)) != 0;
            bool canFull = fullAllowed && context.CanDetonateFull;
            bool canPartial = partialAllowed && context.CanTearPartial && context.TearableLimbs != BloodFXGibPartialLimb.None;
            if (!canFull && !canPartial)
                return Refused(BloodFXGibCorpseVerdict.NoCapablePeers, canonicalKey);

            if (!BloodFXGibRoll.Passes(context.RollSeed, BloodFXGibRollChannel.Source, chance))
                return Refused(BloodFXGibCorpseVerdict.ChanceMissed, canonicalKey);

            BloodFXGibKind chosen;
            if (canFull && canPartial)
                chosen = (BloodFXGibRoll.Mix(context.RollSeed ^ BothSplitSalt) & 1u) == 0u ? BloodFXGibKind.Full : BloodFXGibKind.Partial;
            else
                chosen = canFull ? BloodFXGibKind.Full : BloodFXGibKind.Partial;

            BloodFXGibPartialLimb tearLimb = BloodFXGibPartialLimb.None;
            if (chosen == BloodFXGibKind.Partial)
            {
                BloodFXGibVec3 bodyAim = BloodFXGibBlast.ToBodyFrame(impactVelocity, context.CorpseYaw);
                tearLimb = PickTearLimb(context.RollSeed, context.TearableLimbs, bodyAim);
                if (tearLimb == BloodFXGibPartialLimb.None)
                {
                    if (!canFull)
                        return Refused(BloodFXGibCorpseVerdict.NoCapablePeers, canonicalKey);

                    chosen = BloodFXGibKind.Full;
                }
            }

            return new BloodFXGibCorpseDecision(BloodFXGibCorpseVerdict.Accepted, chosen, canonicalKey, tearLimb);
        }

        /// <summary>
        /// Picks one single intact limb from <paramref name="tearableLimbs"/>, aligned with
        /// <paramref name="bodyFrameAim"/> when non-zero (matching <see cref="BloodFXGibPartialPlan.AimedLimb"/>),
        /// with ties broken deterministically from <paramref name="rollSeed"/>.
        /// </summary>
        internal static BloodFXGibPartialLimb PickTearLimb(
            uint rollSeed, BloodFXGibPartialLimb tearableLimbs, in BloodFXGibVec3 bodyFrameAim)
        {
            BloodFXGibPartialLimb set = tearableLimbs & (BloodFXGibPartialLimb)BloodFXGibPartialLimbs.AllMask;
            int total = BloodFXGibPartialLimbs.Count(set);
            if (total == 0)
                return BloodFXGibPartialLimb.None;
            if (total == 1)
                return set;

            double speed = bodyFrameAim.Magnitude;
            if (!bodyFrameAim.IsFinite || !(speed > 0.0))
                return NthBit(set, (int)(BloodFXGibRoll.Mix(rollSeed ^ LimbPickSalt) % (uint)total));

            double best = double.NegativeInfinity;
            for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
            {
                if ((set & (BloodFXGibPartialLimb)(1 << bit)) != 0)
                    best = Math.Max(best, Alignment(bit, bodyFrameAim, speed));
            }

            BloodFXGibPartialLimb aligned = BloodFXGibPartialLimb.None;
            for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
            {
                var limb = (BloodFXGibPartialLimb)(1 << bit);
                if ((set & limb) != 0 && Alignment(bit, bodyFrameAim, speed) >= best - AimTieTolerance)
                    aligned |= limb;
            }

            int count = BloodFXGibPartialLimbs.Count(aligned);
            return count == 1 ? aligned : NthBit(aligned, (int)(BloodFXGibRoll.Mix(rollSeed ^ LimbPickSalt) % (uint)count));
        }

        /// <summary>Detonation center lifted off the struck wall/floor along <paramref name="unitNormal"/>.</summary>
        internal static BloodFXGibVec3 DetonationCenter(in BloodFXGibVec3 impactPoint, in BloodFXGibVec3 unitNormal)
        {
            return new BloodFXGibVec3(
                impactPoint.X + unitNormal.X * SurfaceStandOffMetres,
                impactPoint.Y + unitNormal.Y * SurfaceStandOffMetres,
                impactPoint.Z + unitNormal.Z * SurfaceStandOffMetres);
        }

        /// <summary>
        /// Rebound-biased velocity leaving the struck surface: reflects inward impact velocity back
        /// along <paramref name="unitNormal"/> (at least <see cref="MinReboundNormalSpeed"/>) while
        /// retaining tangential glancing velocity along the wall/floor plane.
        /// </summary>
        internal static BloodFXGibVec3 ReboundVelocity(in BloodFXGibVec3 unitNormal, in BloodFXGibVec3 impactVelocity)
        {
            float vn = Dot(impactVelocity, unitNormal);
            float tx = impactVelocity.X - unitNormal.X * vn;
            float ty = impactVelocity.Y - unitNormal.Y * vn;
            float tz = impactVelocity.Z - unitNormal.Z * vn;

            float inward = vn < 0f ? -vn : 0f;
            float reboundNormal = Math.Max(MinReboundNormalSpeed, inward * ReboundRestitution);
            var raw = new BloodFXGibVec3(
                tx * TangentialRetention + unitNormal.X * reboundNormal,
                ty * TangentialRetention + unitNormal.Y * reboundNormal,
                tz * TangentialRetention + unitNormal.Z * reboundNormal);
            return raw.ClampMagnitude(BloodFXGibClaim.MaxBodySpeed);
        }

        /// <summary>
        /// Heading for <see cref="BloodFXGibWallPass"/>: wall impacts aim into the struck wall
        /// (<c>-unitNormal</c>) so the 5 weighted rays paint it heavily while 3 paint opposite walls;
        /// floor/ceiling impacts follow the horizontal rebound direction.
        /// </summary>
        internal static BloodFXGibVec3 WallPassHeading(in BloodFXGibVec3 unitNormal, in BloodFXGibVec3 reboundVelocity)
        {
            return Math.Abs(unitNormal.Y) < WallNormalUpLimit
                ? new BloodFXGibVec3(-unitNormal.X, -unitNormal.Y, -unitNormal.Z)
                : reboundVelocity;
        }

        /// <summary>
        /// Deterministic world-space piece layout around <see cref="DetonationCenter"/>: reuses
        /// <see cref="BloodFXGibLayout.Select"/> for piece counts, variants and spin, then places
        /// every piece strictly in front of the struck surface and launches it along the rebound /
        /// wall plane with outward normal speed at least <see cref="MinPieceNormalSpeed"/>.
        /// Returned <see cref="BloodFXGibPieceSpec.Offset"/> and <see cref="BloodFXGibPieceSpec.Velocity"/>
        /// are in world space (offset relative to <see cref="DetonationCenter"/>).
        /// </summary>
        internal static int LayoutPieces(
            uint seed,
            in BloodFXGibVec3 unitNormal,
            in BloodFXGibVec3 reboundVelocity,
            int[] variantCounts,
            int survivorMax,
            int chunkMax,
            BloodFXGibPieceSpec[] into)
        {
            int count = BloodFXGibLayout.Select(seed, variantCounts, survivorMax, chunkMax, into, blast: true);
            if (count <= 0)
                return 0;

            BuildSurfaceBasis(unitNormal, out BloodFXGibVec3 tangentU, out BloodFXGibVec3 tangentV);
            float strength = BloodFXGibBlast.Strength(reboundVelocity);

            // Tangential glancing bias carried into each piece's velocity.
            float vn = Dot(reboundVelocity, unitNormal);
            var tangential = new BloodFXGibVec3(
                reboundVelocity.X - unitNormal.X * vn,
                reboundVelocity.Y - unitNormal.Y * vn,
                reboundVelocity.Z - unitNormal.Z * vn);
            BloodFXGibVec3 tangentCarry = tangential.Scale(TangentialCarryFraction).ClampMagnitude(MaxTangentialCarry);
            bool isWall = Math.Abs(unitNormal.Y) < WallNormalUpLimit;

            var random = new BloodFXGibRandom(seed ^ CorpseLaunchSalt);
            for (int i = 0; i < count; i++)
            {
                BloodFXGibPieceSpec piece = into[i];
                Band(piece.Category, out float planeMin, out float planeMax, out float normalMin, out float normalMax);

                float ou = random.Range(-ClusterPlaneRadius, ClusterPlaneRadius);
                float ov = random.Range(-ClusterPlaneRadius, ClusterPlaneRadius);
                float on = random.Range(0f, ClusterOutwardDepth);
                var offset = new BloodFXGibVec3(
                    tangentU.X * ou + tangentV.X * ov + unitNormal.X * on,
                    tangentU.Y * ou + tangentV.Y * ov + unitNormal.Y * on,
                    tangentU.Z * ou + tangentV.Z * ov + unitNormal.Z * on);

                float angle = random.Range(0f, TwoPi);
                float planeSpeed = random.Range(planeMin, planeMax) * strength;
                float normalSpeed = random.Range(normalMin, normalMax) * strength;
                float upLift = isWall ? random.Range(WallUpLiftMin, WallUpLiftMax) * strength : 0f;

                float cos = (float)Math.Cos(angle);
                float sin = (float)Math.Sin(angle);
                float vx = (tangentU.X * cos + tangentV.X * sin) * planeSpeed + unitNormal.X * normalSpeed + tangentCarry.X;
                float vy = (tangentU.Y * cos + tangentV.Y * sin) * planeSpeed + unitNormal.Y * normalSpeed + tangentCarry.Y + upLift;
                float vz = (tangentU.Z * cos + tangentV.Z * sin) * planeSpeed + unitNormal.Z * normalSpeed + tangentCarry.Z;

                // Guarantee every piece clears the struck surface cleanly.
                float outDot = vx * unitNormal.X + vy * unitNormal.Y + vz * unitNormal.Z;
                if (outDot < MinPieceNormalSpeed)
                {
                    float push = MinPieceNormalSpeed - outDot;
                    vx += unitNormal.X * push;
                    vy += unitNormal.Y * push;
                    vz += unitNormal.Z * push;
                }

                into[i] = new BloodFXGibPieceSpec(
                    piece.Category, piece.Variant, offset, new BloodFXGibVec3(vx, vy, vz), piece.Spin);
            }

            return count;
        }

        internal static string Explain(BloodFXGibCorpseVerdict verdict)
        {
            switch (verdict)
            {
                case BloodFXGibCorpseVerdict.Accepted:
                    return "accepted";
                case BloodFXGibCorpseVerdict.NotHost:
                    return "only the host authorizes post-death corpse impact gibs";
                case BloodFXGibCorpseVerdict.Unavailable:
                    return "BloodFX is off here or the gib assets are not loaded";
                case BloodFXGibCorpseVerdict.NoPolicy:
                    return "the host grants no gib deaths now";
                case BloodFXGibCorpseVerdict.BadSlot:
                    return "the player slot is out of range";
                case BloodFXGibCorpseVerdict.BadSourceKey:
                    return "the source key must be 1-32 characters of A-Z a-z 0-9 . _ -";
                case BloodFXGibCorpseVerdict.BadGeometry:
                    return "the impact point, normal or velocity is invalid";
                case BloodFXGibCorpseVerdict.NoCorpse:
                    return "the slot has no active intact corpse";
                case BloodFXGibCorpseVerdict.CorpseHeld:
                    return "the corpse is currently held by a player or enemy";
                case BloodFXGibCorpseVerdict.AlreadyGibbed:
                    return "that death was already gibbed";
                case BloodFXGibCorpseVerdict.SourceOff:
                    return "the host's rule for that source is Off";
                case BloodFXGibCorpseVerdict.KindNotAllowed:
                    return "the host's rule for that source allows neither Full nor Partial";
                case BloodFXGibCorpseVerdict.NoCapablePeers:
                    return "the lobby or corpse cannot show any allowed kind";
                default:
                    return "the source chance roll missed";
            }
        }

        private static void BuildSurfaceBasis(
            in BloodFXGibVec3 unitNormal, out BloodFXGibVec3 tangentU, out BloodFXGibVec3 tangentV)
        {
            BloodFXGibVec3 refAxis = Math.Abs(unitNormal.Y) < 0.9f
                ? new BloodFXGibVec3(0f, 1f, 0f)
                : new BloodFXGibVec3(1f, 0f, 0f);
            BloodFXGibVec3 rawU = Cross(refAxis, unitNormal);
            float len = rawU.Magnitude;
            float inv = len > 0.0001f ? 1f / len : 1f;
            tangentU = new BloodFXGibVec3(rawU.X * inv, rawU.Y * inv, rawU.Z * inv);
            tangentV = Cross(unitNormal, tangentU);
        }

        private static float Dot(in BloodFXGibVec3 a, in BloodFXGibVec3 b)
        {
            return a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        }

        private static BloodFXGibVec3 Cross(in BloodFXGibVec3 a, in BloodFXGibVec3 b)
        {
            return new BloodFXGibVec3(
                a.Y * b.Z - a.Z * b.Y,
                a.Z * b.X - a.X * b.Z,
                a.X * b.Y - a.Y * b.X);
        }

        private static void Band(
            BloodFXGibCategory category, out float planeMin, out float planeMax, out float normalMin, out float normalMax)
        {
            switch (category)
            {
                case BloodFXGibCategory.Chunk:
                    planeMin = ChunkPlaneMin;
                    planeMax = ChunkPlaneMax;
                    normalMin = ChunkNormalMin;
                    normalMax = ChunkNormalMax;
                    return;
                case BloodFXGibCategory.ArmLeft:
                case BloodFXGibCategory.ArmRight:
                case BloodFXGibCategory.LegLeft:
                case BloodFXGibCategory.LegRight:
                    planeMin = LimbPlaneMin;
                    planeMax = LimbPlaneMax;
                    normalMin = LimbNormalMin;
                    normalMax = LimbNormalMax;
                    return;
                default:
                    planeMin = TrunkPlaneMin;
                    planeMax = TrunkPlaneMax;
                    normalMin = TrunkNormalMin;
                    normalMax = TrunkNormalMax;
                    return;
            }
        }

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

        private static double Alignment(int bit, in BloodFXGibVec3 aim, double speed)
        {
            BloodFXGibVec3 direction = LimbDirections[bit];
            double length = direction.Magnitude;
            return ((double)direction.X * aim.X + (double)direction.Y * aim.Y + (double)direction.Z * aim.Z) / (length * speed);
        }

        private static BloodFXGibCorpseDecision Refused(BloodFXGibCorpseVerdict verdict, string canonicalKey = "")
        {
            return new BloodFXGibCorpseDecision(verdict, BloodFXGibKind.None, canonicalKey, BloodFXGibPartialLimb.None);
        }
    }
}
