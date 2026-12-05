using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The explosion-driven launch of a gib death (#1301). Unity-free and seeded like
    /// <see cref="BloodFXGibLayout"/>, so <c>tests/BloodFXGibRegression</c> proves it, and every peer
    /// that receives the same outcome flings the same pieces the same way. Nothing new travels on
    /// the wire: the outcome already carries KillPlayer's body velocity.
    ///
    /// <para><b>When.</b> An outcome whose body velocity is at least <see cref="BlastMinSpeed"/> is a
    /// blast. That velocity points away from what killed the player: a landmine passes
    /// <c>normalize(camera - explosion) * 80 / distance</c> (claims carry it up to
    /// <see cref="BloodFXGibClaim.MaxBodySpeed"/>, #1571). A slower body (most other causes)
    /// keeps the phase-2 layout and its inherited share (<see cref="BloodFXGibLayout.InheritedVelocity"/>)
    /// exactly as before.</para>
    ///
    /// <para><b>Origin.</b> The explosion is placed on the body from the blast direction alone: a
    /// body centre <see cref="CentreHeight"/> above the feet (below the pelvis anchor), moved
    /// <see cref="OriginDistance"/> back against the blast. A mine underfoot (blast straight up) puts
    /// it at the feet; a blast travelling to the victim's left puts it on their right.</para>
    ///
    /// <para><b>Launch.</b> Each piece of the <see cref="BloodFXGibLayout.Select"/> layout keeps its
    /// category, variant, spawn point and spin; only its launch velocity is replaced. It flies
    /// horizontally away from the vertical through the origin (a random heading when it sits on
    /// that vertical), turned by up to <see cref="MaxScatterDegrees"/>, with a strong upward speed.
    /// Speed bands make the trunk (torso, pelvis) fly least far and chunks farthest, all scaled by
    /// the blast strength (<see cref="Strength"/>). The randomness comes from its own stream
    /// (<c>seed ^ StreamSalt</c>), so the layout's draw stays byte-identical on every peer and for
    /// peers without this rule. At the game's gravity of -32 m/s², a full-strength chunk lands about
    /// 4-10 m out, a limb 3-7 m and the trunk 1-3 m, unless a wall or ceiling stops it.</para>
    /// </summary>
    internal static class BloodFXGibBlast
    {
        /// <summary>Slowest body velocity (m/s) that launches pieces as a blast.</summary>
        internal const float BlastMinSpeed = 5f;

        /// <summary>Height of the body centre the origin is placed from: below the pelvis anchor (1.22 m).</summary>
        internal const float CentreHeight = 1.0f;

        /// <summary>How far the origin sits back from the body centre, against the blast (m).</summary>
        internal const float OriginDistance = 1.0f;

        /// <summary>Strength at <see cref="BlastMinSpeed"/>; full strength (1) at <see cref="FullStrengthSpeed"/>.</summary>
        internal const float MinStrength = 0.6f;

        /// <summary>
        /// Body velocity (m/s) at and past which a blast launches at full strength: the claim cap
        /// before #1571 raised it, so a faster body launches its pieces exactly as it did.
        /// </summary>
        internal const float FullStrengthSpeed = 20f;

        /// <summary>Largest turn of a piece's heading away from straight out of the origin.</summary>
        internal const float MaxScatterDegrees = 35f;

        /// <summary>A piece nearer than this (m, horizontally) to the vertical through the origin flies a random heading.</summary>
        internal const float MinHeadingRadius = 0.08f;

        // Full-strength speed bands, m/s: horizontal, then upward.
        private const float ChunkOutwardMin = 6f;
        private const float ChunkOutwardMax = 11f;
        private const float ChunkUpMin = 8f;
        private const float ChunkUpMax = 13f;
        private const float LimbOutwardMin = 4.5f;
        private const float LimbOutwardMax = 8.5f;
        private const float LimbUpMin = 7f;
        private const float LimbUpMax = 11f;
        private const float TrunkOutwardMin = 2.5f;
        private const float TrunkOutwardMax = 5f;
        private const float TrunkUpMin = 5f;
        private const float TrunkUpMax = 8f;

        /// <summary>Mixed into the outcome seed: the blast draws from its own stream, never the layout's.</summary>
        private const uint StreamSalt = 0xB1A5C0DEu;

        private const float TwoPi = (float)(2.0 * Math.PI);
        private const float DegreesToRadians = (float)(Math.PI / 180.0);

        /// <summary>Fastest launch speed a blast can give a piece (the chunk band at full strength).</summary>
        internal static float MaxBlastLaunchSpeed =>
            (float)Math.Sqrt(ChunkOutwardMax * ChunkOutwardMax + ChunkUpMax * ChunkUpMax);

        /// <summary>Whether <paramref name="bodyVelocity"/> launches the pieces as a blast.</summary>
        internal static bool IsBlast(in BloodFXGibVec3 bodyVelocity)
        {
            return bodyVelocity.IsFinite && bodyVelocity.Magnitude >= BlastMinSpeed;
        }

        /// <summary>
        /// The blast strength for <paramref name="bodyVelocity"/>: <see cref="MinStrength"/> at
        /// <see cref="BlastMinSpeed"/>, rising linearly to 1 at <see cref="FullStrengthSpeed"/>
        /// and never past it.
        /// </summary>
        internal static float Strength(in BloodFXGibVec3 bodyVelocity)
        {
            float t = (bodyVelocity.Magnitude - BlastMinSpeed) / (FullStrengthSpeed - BlastMinSpeed);
            if (!(t > 0f))
                t = 0f;
            else if (t > 1f)
                t = 1f;

            return MinStrength + (1f - MinStrength) * t;
        }

        /// <summary>
        /// <paramref name="world"/> in the body frame of a victim facing <paramref name="yawDegrees"/>:
        /// Unity's <c>Quaternion.Inverse(Quaternion.Euler(0, yaw, 0)) * world</c>. Body +Z is the
        /// way they faced, +X their right, +Y up.
        /// </summary>
        internal static BloodFXGibVec3 ToBodyFrame(in BloodFXGibVec3 world, float yawDegrees)
        {
            double radians = yawDegrees * (Math.PI / 180.0);
            float cos = (float)Math.Cos(radians);
            float sin = (float)Math.Sin(radians);
            return new BloodFXGibVec3(world.X * cos - world.Z * sin, world.Y, world.X * sin + world.Z * cos);
        }

        /// <summary>The inverse of <see cref="ToBodyFrame"/>: Unity's <c>Quaternion.Euler(0, yaw, 0) * body</c>.</summary>
        internal static BloodFXGibVec3 FromBodyFrame(in BloodFXGibVec3 body, float yawDegrees)
        {
            double radians = yawDegrees * (Math.PI / 180.0);
            float cos = (float)Math.Cos(radians);
            float sin = (float)Math.Sin(radians);
            return new BloodFXGibVec3(body.X * cos + body.Z * sin, body.Y, body.Z * cos - body.X * sin);
        }

        /// <summary>
        /// The explosion origin in the body frame for a blast travelling along
        /// <paramref name="bodyBlast"/> (body frame, any length): the body centre moved
        /// <see cref="OriginDistance"/> against it. A zero blast leaves it at the centre.
        /// </summary>
        internal static BloodFXGibVec3 Origin(in BloodFXGibVec3 bodyBlast)
        {
            float length = bodyBlast.Magnitude;
            if (!(length > 0f) || !bodyBlast.IsFinite)
                return new BloodFXGibVec3(0f, CentreHeight, 0f);

            float scale = OriginDistance / length;
            return new BloodFXGibVec3(-bodyBlast.X * scale, CentreHeight - bodyBlast.Y * scale, -bodyBlast.Z * scale);
        }

        /// <summary>
        /// Replaces the launch velocities of the first <paramref name="count"/> pieces of a
        /// <see cref="BloodFXGibLayout.Select"/> layout with the blast's, when
        /// <paramref name="bodyVelocity"/> (world space, the outcome's) is a blast. Returns false and
        /// leaves every piece untouched otherwise. <paramref name="origin"/> is the explosion origin
        /// in the body frame of a victim facing <paramref name="yawDegrees"/>.
        /// </summary>
        internal static bool Apply(
            uint seed, float yawDegrees, in BloodFXGibVec3 bodyVelocity, BloodFXGibPieceSpec[] pieces, int count, out BloodFXGibVec3 origin)
        {
            if (pieces == null || count < 0 || count > pieces.Length)
                throw new ArgumentException("The pieces must hold the layout's count.", nameof(pieces));

            origin = default;
            if (!IsBlast(bodyVelocity))
                return false;

            origin = Origin(ToBodyFrame(bodyVelocity, yawDegrees));
            float strength = Strength(bodyVelocity);
            float maxScatter = MaxScatterDegrees * DegreesToRadians;
            var random = new BloodFXGibRandom(seed ^ StreamSalt);
            for (int i = 0; i < count; i++)
            {
                BloodFXGibPieceSpec piece = pieces[i];
                Band(piece.Category, out float outwardMin, out float outwardMax, out float upMin, out float upMax);

                // Every piece draws the same four numbers whichever heading it takes, so a piece on
                // the boundary of MinHeadingRadius cannot shift the stream for the pieces after it.
                float anyHeading = random.Range(0f, TwoPi);
                float scatter = random.Range(-maxScatter, maxScatter);
                float outward = random.Range(outwardMin, outwardMax) * strength;
                float up = random.Range(upMin, upMax) * strength;

                float dx = piece.Offset.X - origin.X;
                float dz = piece.Offset.Z - origin.Z;
                float heading = dx * dx + dz * dz >= MinHeadingRadius * MinHeadingRadius
                    ? (float)Math.Atan2(dx, dz)
                    : anyHeading;
                heading += scatter;

                var velocity = new BloodFXGibVec3((float)Math.Sin(heading) * outward, up, (float)Math.Cos(heading) * outward);
                pieces[i] = new BloodFXGibPieceSpec(piece.Category, piece.Variant, piece.Offset, velocity, piece.Spin);
            }

            return true;
        }

        private static void Band(BloodFXGibCategory category, out float outwardMin, out float outwardMax, out float upMin, out float upMax)
        {
            switch (category)
            {
                case BloodFXGibCategory.Chunk:
                    outwardMin = ChunkOutwardMin;
                    outwardMax = ChunkOutwardMax;
                    upMin = ChunkUpMin;
                    upMax = ChunkUpMax;
                    return;
                case BloodFXGibCategory.ArmLeft:
                case BloodFXGibCategory.ArmRight:
                case BloodFXGibCategory.LegLeft:
                case BloodFXGibCategory.LegRight:
                    outwardMin = LimbOutwardMin;
                    outwardMax = LimbOutwardMax;
                    upMin = LimbUpMin;
                    upMax = LimbUpMax;
                    return;
                default:
                    outwardMin = TrunkOutwardMin;
                    outwardMax = TrunkOutwardMax;
                    upMin = TrunkUpMin;
                    upMax = TrunkUpMax;
                    return;
            }
        }
    }
}
