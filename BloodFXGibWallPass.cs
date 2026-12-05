using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What a gib piece's first contact met, read from the contact normal's up component (#1301).</summary>
    internal enum BloodFXGibContactSurface
    {
        Floor,
        Wall,
        Ceiling
    }

    /// <summary>One ray of a gib death's blast wall pass, in world space (#1301).</summary>
    internal readonly struct BloodFXGibWallRay
    {
        internal readonly BloodFXGibVec3 Origin;

        /// <summary>Unit length.</summary>
        internal readonly BloodFXGibVec3 Direction;

        /// <summary>Metres above the feet.</summary>
        internal readonly float Height;

        /// <summary>World yaw, degrees in [0, 360): 0 is +Z, 90 is +X (Unity's <c>Quaternion.Euler(0, a, 0)</c>).</summary>
        internal readonly float AzimuthDegrees;

        /// <summary>Degrees above level; negative is below.</summary>
        internal readonly float PitchDegrees;

        internal BloodFXGibWallRay(in BloodFXGibVec3 origin, in BloodFXGibVec3 direction, float height, float azimuthDegrees, float pitchDegrees)
        {
            Origin = origin;
            Direction = direction;
            Height = height;
            AzimuthDegrees = azimuthDegrees;
            PitchDegrees = pitchDegrees;
        }
    }

    /// <summary>
    /// The blast wall pass of a gib death (#1301): where the extra wall splatter rays go after the
    /// burst ring. Unity-free and seeded, so <c>tests/BloodFXGibRegression</c> proves the geometry
    /// and every peer that renders the same outcome casts the same rays. Nothing new travels on the
    /// wire: the seed, the feet, the blast origin and the body velocity are the outcome's.
    ///
    /// <para><b>Rays.</b> <see cref="AzimuthCount"/> azimuths, each cast at <see cref="LowHeight"/>
    /// and <see cref="HighHeight"/> above the feet from the blast origin's horizontal position,
    /// within <see cref="MaxPitchDegrees"/> of level and reaching <see cref="ReachMetres"/>. The first
    /// <see cref="AzimuthCount"/> rays alternate the heights over every azimuth, so a decal budget
    /// spent early still painted all the way round.</para>
    ///
    /// <para><b>Weighting.</b> When the blast has a real horizontal part (unit heading at least
    /// <see cref="MinHorizontalHeading"/> across), at least <see cref="MinOutwardAzimuths"/> azimuths
    /// lie within <see cref="OutwardHalfAngleDegrees"/> of its horizontal heading, the way the gore
    /// flew; otherwise they are spread evenly. Either way no two neighbouring azimuths are more than
    /// <see cref="MaxGapDegrees"/> apart, so a wall behind the victim still takes blood.</para>
    /// </summary>
    internal static class BloodFXGibWallPass
    {
        internal const int AzimuthCount = 8;
        internal const int RayCount = AzimuthCount * 2;
        internal const float LowHeight = 0.6f;
        internal const float HighHeight = 1.4f;
        internal const float ReachMetres = 4f;
        internal const float MaxPitchDegrees = 15f;

        /// <summary>Most wall decals the pass places for one death.</summary>
        internal const int DecalBudget = 8;

        internal const float OutwardHalfAngleDegrees = 67.5f;
        internal const int MinOutwardAzimuths = 5;
        internal const float MaxGapDegrees = 90f;

        /// <summary>Smallest horizontal part of the unit blast heading that weights the azimuths.</summary>
        internal const float MinHorizontalHeading = 0.2f;

        /// <summary>A splatter hit whose normal points up more than this is floor (the ring's job), else wall.</summary>
        internal const float MaxWallNormalUp = 0.5f;

        /// <summary>A piece contact whose normal points up at least this much is floor (the spot probe's own limit).</summary>
        internal const float MinFloorContactUp = 0.7f;

        /// <summary>A piece contact whose normal points up at most this much is a ceiling.</summary>
        internal const float MaxCeilingContactUp = -0.5f;

        private const float PitchSpreadDegrees = 10f;
        private const float AzimuthJitterDegrees = 10f;
        private const float UniformStepDegrees = 360f / AzimuthCount;

        /// <summary>Mixed into the outcome seed: the pass draws from its own stream, never the layout's or the blast's.</summary>
        private const uint StreamSalt = 0x5A11B0D5u;

        private const double DegreesToRadians = Math.PI / 180.0;

        // Relative to the blast's horizontal heading: five within 54 degrees of it (64 with jitter),
        // three spread behind. Neighbours are at most 63 degrees apart, 83 with jitter.
        private static readonly float[] OutwardPattern = { 0f, 27f, -27f, 54f, -54f, 117f, -117f, 180f };

        /// <summary>
        /// Fills the first <see cref="RayCount"/> entries of <paramref name="rays"/> with the pass for
        /// one gib death: <paramref name="seed"/> is the outcome's, <paramref name="feet"/> and
        /// <paramref name="blastOrigin"/> are world positions and <paramref name="heading"/> is the
        /// blast direction (any length). Returns whether the azimuths were weighted outward.
        /// </summary>
        internal static bool Plan(
            uint seed, in BloodFXGibVec3 feet, in BloodFXGibVec3 blastOrigin, in BloodFXGibVec3 heading, BloodFXGibWallRay[] rays)
        {
            if (rays == null || rays.Length < RayCount)
                throw new ArgumentException("The ray buffer must hold the whole pass.", nameof(rays));

            bool outward = TryHorizontalHeading(heading, out float headingDegrees);

            // A fixed number of draws whichever way the pass goes, so the stream never shifts.
            var random = new BloodFXGibRandom(seed ^ StreamSalt);
            float phase = random.Range(0f, UniformStepDegrees);
            Span<float> azimuths = stackalloc float[AzimuthCount];
            for (int i = 0; i < AzimuthCount; i++)
            {
                float jitter = random.Range(-AzimuthJitterDegrees, AzimuthJitterDegrees);
                float azimuth = outward
                    ? headingDegrees + OutwardPattern[i] + jitter
                    : phase + i * UniformStepDegrees + jitter;
                azimuths[i] = Wrap(azimuth);
            }

            for (int k = 0; k < RayCount; k++)
            {
                int index = k % AzimuthCount;
                float height = ((k / AzimuthCount) + index) % 2 == 0 ? LowHeight : HighHeight;
                float pitch = random.Range(-PitchSpreadDegrees, PitchSpreadDegrees);
                double yaw = azimuths[index] * DegreesToRadians;
                double tilt = pitch * DegreesToRadians;
                float level = (float)Math.Cos(tilt);
                var direction = new BloodFXGibVec3(
                    level * (float)Math.Sin(yaw),
                    (float)Math.Sin(tilt),
                    level * (float)Math.Cos(yaw));
                var origin = new BloodFXGibVec3(blastOrigin.X, feet.Y + height, blastOrigin.Z);
                rays[k] = new BloodFXGibWallRay(origin, direction, height, azimuths[index], pitch);
            }

            return outward;
        }

        /// <summary>
        /// The yaw (degrees, Unity's convention) of the horizontal part of the unit
        /// <paramref name="heading"/>; false when that part is under <see cref="MinHorizontalHeading"/>
        /// or the heading is zero or not finite.
        /// </summary>
        internal static bool TryHorizontalHeading(in BloodFXGibVec3 heading, out float yawDegrees)
        {
            yawDegrees = 0f;
            float length = heading.Magnitude;
            if (!heading.IsFinite || !(length > 0f))
                return false;

            float x = heading.X / length;
            float z = heading.Z / length;
            if (Math.Sqrt((double)x * x + (double)z * z) < MinHorizontalHeading)
                return false;

            yawDegrees = Wrap((float)(Math.Atan2(x, z) / DegreesToRadians));
            return true;
        }

        /// <summary>Whether a splatter ray's hit belongs to the wall pass: normal up at most <see cref="MaxWallNormalUp"/>.</summary>
        internal static bool IsWallNormal(float normalUp)
        {
            return normalUp <= MaxWallNormalUp;
        }

        /// <summary>
        /// The surface a piece's first contact met. A normal that is not a number counts as floor,
        /// the path that probes downward for its own surface.
        /// </summary>
        internal static BloodFXGibContactSurface ClassifyContact(float normalUp)
        {
            if (!(normalUp < MinFloorContactUp))
                return BloodFXGibContactSurface.Floor;

            return normalUp <= MaxCeilingContactUp ? BloodFXGibContactSurface.Ceiling : BloodFXGibContactSurface.Wall;
        }

        private static float Wrap(float degrees)
        {
            float wrapped = degrees % 360f;
            return wrapped < 0f ? wrapped + 360f : wrapped;
        }
    }
}
