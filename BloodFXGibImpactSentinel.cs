using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The host's ear on one ragdoll part (#1571 Track B), added at <c>DeadBodyInfo.Start</c> to
    /// every limb part (a limb's root and its lower parts) of a corpse armed for impact tears.
    /// Vanilla ragdoll parts have no MonoBehaviour and <c>DeadBodyInfo</c> no collision callbacks,
    /// so this is where the contacts arrive. Everything a contact needs is cached here when the
    /// sentinel is added; the contact itself allocates nothing.
    ///
    /// <para>Unity sends collision messages to disabled behaviours too, so disarming destroys the
    /// sentinel (<see cref="BloodFXGibImpactCorpse.Disarm"/>) and a contact checks
    /// <see cref="BloodFXGibImpactCorpse.Armed"/> first.</para>
    /// </summary>
    internal sealed class BloodFXGibImpactSentinel : MonoBehaviour
    {
        internal BloodFXGibImpactCorpse Corpse;
        internal Rigidbody Part;
        internal BloodFXGibPartialLimb Limb;

        /// <summary>The <c>bodyParts</c> indices (bit i for index i) of every part of this limb.</summary>
        internal int ChainMask;

        internal void Init(BloodFXGibImpactCorpse corpse, Rigidbody part, BloodFXGibPartialLimb limb, int chainMask)
        {
            Corpse = corpse;
            Part = part;
            Limb = limb;
            ChainMask = chainMask;
        }

        private void OnCollisionEnter(Collision collision)
        {
            BloodFXGibImpactCorpse corpse = Corpse;
            if (corpse == null || !corpse.Armed || collision == null)
                return;

            BloodFXGibImpactNetwork.OnHostContact(this, collision);
        }
    }
}
