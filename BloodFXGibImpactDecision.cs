using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What the host decided about one ragdoll limb contact (#1571 Track B). Only <see cref="Tear"/> tears.</summary>
    internal enum BloodFXGibImpactVerdict : byte
    {
        Tear = 0,

        /// <summary>The policy's impact tear rules are off.</summary>
        Off,

        /// <summary>The contact came after the arming window (or before the corpse spawned).</summary>
        OutsideWindow,

        /// <summary>The contact's part belongs to no limb, or the limb is not exactly one limb.</summary>
        NotALimb,

        /// <summary>The limb is already gone (an earlier impact, a Partial, or the dog).</summary>
        LimbTorn,

        /// <summary>The corpse already lost <see cref="BloodFXGibImpactRules.MaxLimbs"/> limbs to impacts.</summary>
        CapReached,

        /// <summary>The corpse hangs from something (<c>attachedTo</c>) or a player holds it.</summary>
        BodyHeld,

        /// <summary>The limb's chain holds the pin limb (<c>bodyParts[5]</c>) or the attached limb while pinned.</summary>
        PinChain,

        /// <summary>The part's Rigidbody is kinematic: something else moves it.</summary>
        Kinematic,

        /// <summary>The other collider is a gib piece or another part of the same corpse.</summary>
        IgnoredCollider,

        /// <summary>The speed along the contact normal is below <see cref="BloodFXGibImpactRules.Velocity"/>.</summary>
        TooSlow
    }

    /// <summary>One limb contact's facts, gathered by the host's sentinel without allocating.</summary>
    internal readonly struct BloodFXGibImpactContact
    {
        /// <summary>The limb the struck part belongs to (exactly one bit).</summary>
        internal readonly BloodFXGibPartialLimb Limb;

        /// <summary>Seconds since the corpse spawned.</summary>
        internal readonly float SecondsSinceSpawn;

        /// <summary>Limbs the corpse already lost, to any cause.</summary>
        internal readonly BloodFXGibPartialLimb TornLimbs;

        /// <summary>Limbs the corpse already lost to impacts (the cap counts these).</summary>
        internal readonly int ImpactTears;

        internal readonly bool BodyHeld;
        internal readonly bool ChainHoldsPin;
        internal readonly bool Kinematic;
        internal readonly bool OtherIgnored;

        /// <summary><c>Collision.relativeVelocity</c>, world space.</summary>
        internal readonly BloodFXGibVec3 RelativeVelocity;

        /// <summary>The first contact's normal, world space (zero when there is no contact point).</summary>
        internal readonly BloodFXGibVec3 Normal;

        internal BloodFXGibImpactContact(
            BloodFXGibPartialLimb limb,
            float secondsSinceSpawn,
            BloodFXGibPartialLimb tornLimbs,
            int impactTears,
            bool bodyHeld,
            bool chainHoldsPin,
            bool kinematic,
            bool otherIgnored,
            BloodFXGibVec3 relativeVelocity,
            BloodFXGibVec3 normal)
        {
            Limb = limb;
            SecondsSinceSpawn = secondsSinceSpawn;
            TornLimbs = tornLimbs;
            ImpactTears = impactTears;
            BodyHeld = bodyHeld;
            ChainHoldsPin = chainHoldsPin;
            Kinematic = kinematic;
            OtherIgnored = otherIgnored;
            RelativeVelocity = relativeVelocity;
            Normal = normal;
        }
    }

    /// <summary>
    /// The host's impact tear decision (#1571 Track B). Plain BCL, allocation-free: the sentinel
    /// calls it on every contact of an armed corpse.
    ///
    /// <para>A limb tears when the policy's rules are on, the contact is inside the arming window,
    /// the limb is still there, the corpse has impact tears left, nothing holds or pins it, the
    /// part is not kinematic, the other collider is not a gib piece or part of the same corpse, and
    /// the relative velocity projected on the contact normal (its magnitude) reaches the rules'
    /// velocity. The checks run in that order and the first that fails names the verdict.</para>
    /// </summary>
    internal static class BloodFXGibImpactDecision
    {
        // A contact normal shorter than this has no direction to project on.
        private const float MinNormalLength = 0.0001f;

        internal static BloodFXGibImpactVerdict Decide(in BloodFXGibImpactRules rules, in BloodFXGibImpactContact contact)
        {
            if (!rules.IsOn)
                return BloodFXGibImpactVerdict.Off;
            if (!(contact.SecondsSinceSpawn >= 0f && contact.SecondsSinceSpawn <= rules.WindowSeconds))
                return BloodFXGibImpactVerdict.OutsideWindow;
            if (!BloodFXGibPartialLimbs.IsSingle(contact.Limb))
                return BloodFXGibImpactVerdict.NotALimb;
            if ((contact.TornLimbs & contact.Limb) != 0)
                return BloodFXGibImpactVerdict.LimbTorn;
            if (contact.ImpactTears >= rules.MaxLimbs)
                return BloodFXGibImpactVerdict.CapReached;
            if (contact.BodyHeld)
                return BloodFXGibImpactVerdict.BodyHeld;
            if (contact.ChainHoldsPin)
                return BloodFXGibImpactVerdict.PinChain;
            if (contact.Kinematic)
                return BloodFXGibImpactVerdict.Kinematic;
            if (contact.OtherIgnored)
                return BloodFXGibImpactVerdict.IgnoredCollider;

            return NormalSpeed(contact.RelativeVelocity, contact.Normal) >= rules.Velocity
                ? BloodFXGibImpactVerdict.Tear
                : BloodFXGibImpactVerdict.TooSlow;
        }

        /// <summary>
        /// |relativeVelocity · normal| / |normal|, m/s: how hard the contact was along the hit. 0 for
        /// a normal with no direction or any value that is not finite.
        /// </summary>
        internal static float NormalSpeed(in BloodFXGibVec3 relativeVelocity, in BloodFXGibVec3 normal)
        {
            if (!relativeVelocity.IsFinite || !normal.IsFinite)
                return 0f;

            float length = normal.Magnitude;
            if (length < MinNormalLength)
                return 0f;

            double dot = (double)relativeVelocity.X * normal.X + (double)relativeVelocity.Y * normal.Y + (double)relativeVelocity.Z * normal.Z;
            float speed = (float)(System.Math.Abs(dot) / length);
            return BloodFXGibVec3.IsFiniteValue(speed) ? speed : 0f;
        }

        /// <summary>
        /// The limb a ragdoll part belongs to: the first name in <paramref name="namesUpward"/> (the
        /// part's own transform name, then each parent's up to the corpse root) that is a limb's
        /// root bone (<see cref="BloodFXGibPartialLimbs.RootBoneName"/>), so a lower arm or a shin
        /// counts for its limb. None when no name is.
        /// </summary>
        internal static BloodFXGibPartialLimb LimbOf(IReadOnlyList<string> namesUpward)
        {
            if (namesUpward == null)
                return BloodFXGibPartialLimb.None;

            for (int i = 0; i < namesUpward.Count; i++)
            {
                string name = namesUpward[i];
                if (name == null)
                    continue;

                for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
                {
                    var limb = (BloodFXGibPartialLimb)(1 << bit);
                    if (string.Equals(name, BloodFXGibPartialLimbs.RootBoneName(limb), System.StringComparison.Ordinal))
                        return limb;
                }
            }

            return BloodFXGibPartialLimb.None;
        }
    }
}
