using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Sanitized inputs for one directional wall/floor impact blood splatter
    /// (<see cref="BloodFXImpactSplatterPlan.TryPrepare"/>). Plain BCL.
    /// </summary>
    internal readonly struct BloodFXImpactSplatterInputs
    {
        internal readonly BloodFXGibVec3 Point;

        /// <summary>Unit outward normal of the struck wall or floor.</summary>
        internal readonly BloodFXGibVec3 Normal;

        /// <summary>Unit tangential smear direction along the struck surface; zero when perpendicular.</summary>
        internal readonly BloodFXGibVec3 TangentDirection;

        /// <summary>True when <see cref="TangentDirection"/> comes from a meaningful glancing impact velocity.</summary>
        internal readonly bool HasTangent;

        /// <summary>Unit outward spray direction for impact blood particles (always faces out of the surface).</summary>
        internal readonly BloodFXGibVec3 SprayDirection;

        /// <summary>Clamped size multiplier in [<see cref="BloodFXImpactSplatterPlan.MinScale"/>, <see cref="BloodFXImpactSplatterPlan.MaxScale"/>].</summary>
        internal readonly float Scale;

        /// <summary>True when the struck surface is wall-like (|<see cref="Normal"/>.Y| at most <see cref="BloodFXImpactSplatterPlan.WallNormalMaxAbsY"/>).</summary>
        internal readonly bool IsWall;

        internal BloodFXImpactSplatterInputs(
            in BloodFXGibVec3 point,
            in BloodFXGibVec3 normal,
            in BloodFXGibVec3 tangentDirection,
            bool hasTangent,
            in BloodFXGibVec3 sprayDirection,
            float scale,
            bool isWall)
        {
            Point = point;
            Normal = normal;
            TangentDirection = tangentDirection;
            HasTangent = hasTangent;
            SprayDirection = sprayDirection;
            Scale = scale;
            IsWall = isWall;
        }
    }

    /// <summary>
    /// Validation, directional spray heading, decal budget and ray-fan geometry for
    /// <c>BloodFXCreatureBlood.PlayImpactSplatter</c>. Plain BCL so <c>tests/BloodFXGibRegression</c>
    /// proves the rules headlessly; <c>BloodFXDirector.OnImpactSplatter</c> runs the Unity raycasts,
    /// surface decal repair and particles.
    /// </summary>
    internal static class BloodFXImpactSplatterPlan
    {
        internal const float MinScale = 0.25f;
        internal const float MaxScale = 4f;
        internal const float MinNormalSqrLength = 0.0001f;
        internal const float MinTangentSpeed = 0.5f;

        /// <summary>Distance off the struck surface along +normal where the primary decal probe starts, in metres.</summary>
        internal const float ProbeStandOff = 0.25f;

        /// <summary>Reach of the primary decal probe along -normal, in metres.</summary>
        internal const float ProbeReach = 0.9f;

        /// <summary>Distance off the struck surface along +normal where the satellite fan rays start, in metres.</summary>
        internal const float FanStandOff = 0.35f;

        /// <summary>Maximum reach of each satellite fan ray, in metres.</summary>
        internal const float FanReach = 2.4f;

        /// <summary>Distance off the struck surface along +normal where impact particles spawn, in metres.</summary>
        internal const float ParticleStandOff = 0.08f;

        /// <summary>Smallest dot product between hit normal and caller surface normal for the primary surface hit.</summary>
        internal const float MinHitNormalAlignment = 0.25f;

        /// <summary>Decal budget at default Blood Amount (1.0), including the primary surface mark.</summary>
        internal const int BaseDecalBudget = 5;

        /// <summary>Upper bound on decals placed by one impact call so a single throw never churns the world cap.</summary>
        internal const int MaxDecalBudget = 8;

        /// <summary>Number of satellite rays planned by <see cref="PlanFanRays"/>: 6 surface rays plus 2 secondary rays.</summary>
        internal const int FanRayCount = 8;

        /// <summary>Number of primary surface-fan rays (indices 0..5) guaranteed to aim into the struck surface.</summary>
        internal const int SurfaceFanRayCount = 6;

        /// <summary>A surface normal with |Y| at most this counts as wall-like (same threshold as <see cref="BloodFXGibWallPass.MaxWallNormalUp"/>).</summary>
        internal const float WallNormalMaxAbsY = BloodFXGibWallPass.MaxWallNormalUp;

        /// <summary>Clamped world-space projector size limits (m) so large caller scales cannot bleed through thin rooms.</summary>
        internal const float MinDecalSize = 0.25f;
        internal const float MaxDecalSize = 3.2f;

        private const float SprayNormalWeight = 0.65f;
        private const float SprayTangentWeight = 0.75f;
        private const float CloseTiltMinDegrees = 28f;
        private const float CloseTiltMaxDegrees = 44f;
        private const float WideTiltMinDegrees = 48f;
        private const float WideTiltMaxDegrees = 66f;
        private const float FloorExtraTiltMinDegrees = 52f;
        private const float FloorExtraTiltMaxDegrees = 70f;
        private const float AngleJitterDegrees = 10f;
        private const uint StreamSalt = 0x7410A9C3u;
        private const double DegreesToRadians = Math.PI / 180.0;

        // Glancing impact azimuths relative to the tangent smear direction: five fan forward along the smear, one behind.
        private static readonly float[] GlancingAnglesDegrees = { 0f, 22f, -22f, 48f, -48f, 155f };

        /// <summary>
        /// Validates and normalizes impact splatter inputs. False when <paramref name="point"/>,
        /// <paramref name="surfaceNormal"/> or <paramref name="impactVelocity"/> has a NaN/infinite
        /// component, or when <paramref name="surfaceNormal"/> is zero / near-zero. Zero
        /// <paramref name="impactVelocity"/> is valid and yields a perpendicular radial splash.
        /// Non-finite <paramref name="scale"/> reads as 1, then clamps to
        /// [<see cref="MinScale"/>, <see cref="MaxScale"/>].
        /// </summary>
        internal static bool TryPrepare(
            in BloodFXGibVec3 point,
            in BloodFXGibVec3 surfaceNormal,
            in BloodFXGibVec3 impactVelocity,
            float scale,
            out BloodFXImpactSplatterInputs prepared)
        {
            prepared = default;
            if (!point.IsFinite || !surfaceNormal.IsFinite || !impactVelocity.IsFinite)
                return false;

            float normalSqr = SqrMagnitude(surfaceNormal);
            if (!(normalSqr > MinNormalSqrLength))
                return false;

            BloodFXGibVec3 normal = surfaceNormal.Scale(1f / (float)Math.Sqrt(normalSqr));
            float clampedScale = SanitizeScale(scale);

            float normalDot = Dot(impactVelocity, normal);
            var tangent = new BloodFXGibVec3(
                impactVelocity.X - normal.X * normalDot,
                impactVelocity.Y - normal.Y * normalDot,
                impactVelocity.Z - normal.Z * normalDot);
            float tangentSpeed = tangent.Magnitude;
            bool hasTangent = tangentSpeed >= MinTangentSpeed;
            BloodFXGibVec3 tangentDir = hasTangent ? tangent.Scale(1f / tangentSpeed) : default;

            BloodFXGibVec3 sprayDir;
            if (hasTangent)
            {
                var combined = new BloodFXGibVec3(
                    normal.X * SprayNormalWeight + tangentDir.X * SprayTangentWeight,
                    normal.Y * SprayNormalWeight + tangentDir.Y * SprayTangentWeight,
                    normal.Z * SprayNormalWeight + tangentDir.Z * SprayTangentWeight);
                sprayDir = NormalizeOr(combined, normal);
            }
            else
            {
                sprayDir = normal;
            }

            bool isWall = Math.Abs(normal.Y) <= WallNormalMaxAbsY;
            prepared = new BloodFXImpactSplatterInputs(point, normal, tangentDir, hasTangent, sprayDir, clampedScale, isWall);
            return true;
        }

        /// <summary>Clamps <paramref name="scale"/> into [<see cref="MinScale"/>, <see cref="MaxScale"/>]; NaN/infinity reads as 1.</summary>
        internal static float SanitizeScale(float scale)
        {
            if (!BloodFXGibVec3.IsFiniteValue(scale))
                return 1f;

            return scale < MinScale ? MinScale : scale > MaxScale ? MaxScale : scale;
        }

        /// <summary>
        /// Maximum decals one impact splatter may place under <paramref name="intensity"/> (Blood
        /// Amount) and <paramref name="worldCap"/> (Max Wall And Floor Blood). 0 when the cap is 0.
        /// </summary>
        internal static int DecalBudget(float intensity, int worldCap)
        {
            if (worldCap <= 0)
                return 0;

            float safeIntensity = BloodFXGibVec3.IsFiniteValue(intensity) && intensity > 0f ? intensity : 1f;
            int scaled = (int)Math.Round(BaseDecalBudget * safeIntensity, MidpointRounding.AwayFromZero);
            int clamped = scaled < 1 ? 1 : scaled > MaxDecalBudget ? MaxDecalBudget : scaled;
            return Math.Min(worldCap, clamped);
        }

        /// <summary>Clamps a scaled decal size to [<see cref="MinDecalSize"/>, <see cref="MaxDecalSize"/>].</summary>
        internal static float ClampDecalSize(float size)
        {
            if (!BloodFXGibVec3.IsFiniteValue(size))
                return 1f;

            return size < MinDecalSize ? MinDecalSize : size > MaxDecalSize ? MaxDecalSize : size;
        }

        /// <summary>
        /// Fills the first <see cref="FanRayCount"/> entries of <paramref name="rays"/> with unit
        /// ray directions for one impact splatter. Indices 0..<see cref="SurfaceFanRayCount"/>-1
        /// fan into the struck surface (<c>Dot(ray, -Normal) &gt; 0</c>), biased along the glancing
        /// tangent when <see cref="BloodFXImpactSplatterInputs.HasTangent"/> is true and evenly
        /// around the normal otherwise. Indices 6..7 splash downward toward the floor beneath a
        /// wall impact, or widen the surface fan on a floor/ceiling impact.
        /// </summary>
        internal static void PlanFanRays(in BloodFXImpactSplatterInputs inputs, uint seed, BloodFXGibVec3[] rays)
        {
            if (rays == null || rays.Length < FanRayCount)
                throw new ArgumentException($"The ray buffer must hold at least {FanRayCount} rays.", nameof(rays));

            BloodFXGibVec3 normal = inputs.Normal;
            BloodFXGibVec3 into = normal.Scale(-1f);

            BloodFXGibVec3 basisU;
            if (inputs.HasTangent)
            {
                // Re-orthogonalize against normal to guard against tiny floating-point drift.
                float dot = Dot(inputs.TangentDirection, normal);
                var ortho = new BloodFXGibVec3(
                    inputs.TangentDirection.X - normal.X * dot,
                    inputs.TangentDirection.Y - normal.Y * dot,
                    inputs.TangentDirection.Z - normal.Z * dot);
                basisU = NormalizeOr(ortho, FallbackTangent(normal));
            }
            else
            {
                basisU = FallbackTangent(normal);
            }

            BloodFXGibVec3 basisV = NormalizeOr(Cross(normal, basisU), FallbackTangent(basisU));
            var random = new BloodFXGibRandom(seed ^ StreamSalt);
            float radialPhase = random.Range(0f, 360f / SurfaceFanRayCount);

            for (int i = 0; i < SurfaceFanRayCount; i++)
            {
                float azimuthDeg = inputs.HasTangent
                    ? GlancingAnglesDegrees[i] + random.Range(-AngleJitterDegrees, AngleJitterDegrees)
                    : radialPhase + i * (360f / SurfaceFanRayCount) + random.Range(-AngleJitterDegrees, AngleJitterDegrees);
                float tiltDeg = i % 2 == 0
                    ? random.Range(CloseTiltMinDegrees, CloseTiltMaxDegrees)
                    : random.Range(WideTiltMinDegrees, WideTiltMaxDegrees);
                rays[i] = ConeRay(into, basisU, basisV, azimuthDeg, tiltDeg);
            }

            if (inputs.IsWall)
            {
                // Two downward-biased rays so wall slams also spatter the floor / baseboard below.
                for (int i = SurfaceFanRayCount; i < FanRayCount; i++)
                {
                    float inwardBias = random.Range(0.15f, 0.45f);
                    float lateral = i == SurfaceFanRayCount ? random.Range(-0.35f, -0.05f) : random.Range(0.05f, 0.35f);
                    float tangentBias = inputs.HasTangent ? random.Range(0.15f, 0.4f) : 0f;
                    var raw = new BloodFXGibVec3(
                        into.X * inwardBias + basisU.X * tangentBias + basisV.X * lateral,
                        -1f + into.Y * inwardBias + basisU.Y * tangentBias + basisV.Y * lateral,
                        into.Z * inwardBias + basisU.Z * tangentBias + basisV.Z * lateral);
                    rays[i] = NormalizeOr(raw, new BloodFXGibVec3(0f, -1f, 0f));
                }
            }
            else
            {
                for (int i = SurfaceFanRayCount; i < FanRayCount; i++)
                {
                    float baseAz = inputs.HasTangent
                        ? (i == SurfaceFanRayCount ? 14f : -14f)
                        : radialPhase + (i - SurfaceFanRayCount) * 180f + 30f;
                    float azimuthDeg = baseAz + random.Range(-AngleJitterDegrees, AngleJitterDegrees);
                    float tiltDeg = random.Range(FloorExtraTiltMinDegrees, FloorExtraTiltMaxDegrees);
                    rays[i] = ConeRay(into, basisU, basisV, azimuthDeg, tiltDeg);
                }
            }
        }

        private static BloodFXGibVec3 ConeRay(
            in BloodFXGibVec3 axis, in BloodFXGibVec3 basisU, in BloodFXGibVec3 basisV, float azimuthDegrees, float tiltDegrees)
        {
            double az = azimuthDegrees * DegreesToRadians;
            double tilt = tiltDegrees * DegreesToRadians;
            float cosTilt = (float)Math.Cos(tilt);
            float sinTilt = (float)Math.Sin(tilt);
            float cosAz = (float)Math.Cos(az);
            float sinAz = (float)Math.Sin(az);
            var raw = new BloodFXGibVec3(
                axis.X * cosTilt + (basisU.X * cosAz + basisV.X * sinAz) * sinTilt,
                axis.Y * cosTilt + (basisU.Y * cosAz + basisV.Y * sinAz) * sinTilt,
                axis.Z * cosTilt + (basisU.Z * cosAz + basisV.Z * sinAz) * sinTilt);
            return NormalizeOr(raw, axis);
        }

        private static BloodFXGibVec3 FallbackTangent(in BloodFXGibVec3 normal)
        {
            BloodFXGibVec3 reference = Math.Abs(normal.Y) < 0.9f
                ? new BloodFXGibVec3(0f, 1f, 0f)
                : new BloodFXGibVec3(1f, 0f, 0f);
            return NormalizeOr(Cross(reference, normal), new BloodFXGibVec3(1f, 0f, 0f));
        }

        internal static float Dot(in BloodFXGibVec3 a, in BloodFXGibVec3 b)
        {
            return a.X * b.X + a.Y * b.Y + a.Z * b.Z;
        }

        private static float SqrMagnitude(in BloodFXGibVec3 v)
        {
            return v.X * v.X + v.Y * v.Y + v.Z * v.Z;
        }

        private static BloodFXGibVec3 Cross(in BloodFXGibVec3 a, in BloodFXGibVec3 b)
        {
            return new BloodFXGibVec3(
                a.Y * b.Z - a.Z * b.Y,
                a.Z * b.X - a.X * b.Z,
                a.X * b.Y - a.Y * b.X);
        }

        private static BloodFXGibVec3 NormalizeOr(in BloodFXGibVec3 v, in BloodFXGibVec3 fallback)
        {
            float sqr = SqrMagnitude(v);
            return sqr > 1e-8f ? v.Scale(1f / (float)Math.Sqrt(sqr)) : fallback;
        }
    }

    /// <summary>
    /// Bounded per-key rate gate for <c>BloodFXCreatureBlood.PlayImpactSplatter</c>. Plain BCL so
    /// <c>tests/BloodFXGibRegression</c> proves suppression, recovery, key independence, eviction
    /// and round reset without Unity.
    /// </summary>
    internal sealed class BloodFXImpactSplatterGate
    {
        /// <summary>Keys tracked at once; when full, the stalest entry is overwritten.</summary>
        internal const int TrackedKeys = 16;

        /// <summary>Smallest interval between two impact splatters on one key, in seconds.</summary>
        internal const double MinIntervalFloorSeconds = 0.12;

        private readonly int[] _keys = new int[TrackedKeys];
        private readonly double[] _times = new double[TrackedKeys];
        private int _count;

        internal int Count => _count;

        /// <summary>
        /// Admits one impact splatter for <paramref name="key"/> at <paramref name="now"/> when
        /// that key has not fired within <paramref name="minIntervalSeconds"/> (floored at
        /// <see cref="MinIntervalFloorSeconds"/>). Non-finite timestamps are refused.
        /// </summary>
        internal bool TryAccept(int key, double now, double minIntervalSeconds)
        {
            if (double.IsNaN(now) || double.IsInfinity(now))
                return false;

            double interval = double.IsNaN(minIntervalSeconds) || double.IsInfinity(minIntervalSeconds) || minIntervalSeconds < MinIntervalFloorSeconds
                ? MinIntervalFloorSeconds
                : minIntervalSeconds;

            int known = IndexOf(key);
            if (known >= 0)
            {
                double elapsed = now - _times[known];
                if (elapsed >= 0.0 && elapsed < interval)
                    return false;
            }

            Remember(known, key, now);
            return true;
        }

        /// <summary>Round clear: forgets every key so reused instance IDs start fresh.</summary>
        internal void Reset()
        {
            _count = 0;
        }

        private int IndexOf(int key)
        {
            for (int i = 0; i < _count; i++)
            {
                if (_keys[i] == key)
                    return i;
            }

            return -1;
        }

        private void Remember(int known, int key, double now)
        {
            int index = known;
            if (index < 0 && _count < TrackedKeys)
                index = _count++;
            else if (index < 0)
                index = Stalest();

            _keys[index] = key;
            _times[index] = now;
        }

        private int Stalest()
        {
            int stalest = 0;
            for (int i = 1; i < _count; i++)
            {
                if (_times[i] < _times[stalest])
                    stalest = i;
            }

            return stalest;
        }
    }
}
