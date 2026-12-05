using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// What KillPlayer was told about a death beyond its cause (#1571), carried by GibClaim.v3 so
    /// the host judges the velocity rules on the same facts the victim did.
    /// </summary>
    [Flags]
    internal enum BloodFXGibDeathFlags : byte
    {
        None = 0,

        /// <summary>KillPlayer's <c>spawnBody</c> was true before any gib kind edited it: the death keeps a body.</summary>
        BodyKept = 1,

        /// <summary>KillPlayer's <c>deathAnimation</c> was the sliced ragdoll (the Barber's, vanilla index 7).</summary>
        Sliced = 2
    }

    /// <summary>
    /// The facts the velocity rules judge a death on (#1571): the body velocity KillPlayer hands
    /// every ragdoll rigidbody, quantised by <see cref="BloodFXGibClaim.QuantizeVelocity"/>, in the
    /// claim's frame with the claim's yaw, and whether the death drew the sliced ragdoll. The
    /// victim builds it from its own claim and the host from the claim it received, so both read
    /// the same bits. Plain BCL.
    ///
    /// <para><see cref="None"/> is a death the velocity rules do not judge: one that leaves no
    /// body, or one decided under rules without them (Policy.v2, GibClaim.v2).</para>
    /// </summary>
    internal readonly struct BloodFXGibMotion
    {
        /// <summary>The velocity rules do not apply to the death.</summary>
        internal static BloodFXGibMotion None => default;

        /// <summary>The velocity rules judge the death; false for <see cref="None"/>.</summary>
        internal readonly bool Applies;

        /// <summary>The quantised body velocity, m/s, in the claim's frame.</summary>
        internal readonly BloodFXGibVec3 Velocity;

        /// <summary>The body's yaw in the claim's frame, degrees.</summary>
        internal readonly float Yaw;

        /// <summary>The death drew the sliced ragdoll: a Partial-speed death splits instead of losing a limb.</summary>
        internal readonly bool Sliced;

        internal BloodFXGibMotion(in BloodFXGibVec3 velocity, float yaw, bool sliced)
        {
            Applies = true;
            Velocity = velocity;
            Yaw = yaw;
            Sliced = sliced;
        }

        /// <summary>The body speed the thresholds compare against, m/s.</summary>
        internal float Speed => Velocity.Magnitude;

        /// <summary>The body velocity in the victim's body frame (+X their right, +Y up, +Z the way they faced).</summary>
        internal BloodFXGibVec3 BodyFrameVelocity => BloodFXGibBlast.ToBodyFrame(Velocity, Yaw);
    }
}
