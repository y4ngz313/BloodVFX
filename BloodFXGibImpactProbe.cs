using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The first impact of one gib piece (#1301). Added once per pooled instance, armed by
    /// <see cref="BloodFXGibPieces"/> with the piece's deathId when the piece is launched and
    /// disarmed when it settles or returns to the pool.
    ///
    /// <para>One chance per launch (<see cref="BloodFXGibLaunchLatch"/>): the first contact with
    /// the world plays the landing sound (<see cref="BloodFXGibAudio.PlayLand"/>, budgeted across all
    /// pieces; a chunk's plays quieter, see <see cref="IsChunk"/>) and tries one blood mark from the
    /// death's decal share (<see cref="BloodFXDirector.PlaceGibImpactSpot"/>: a floor spot, or a
    /// smaller smear on a wall; never on players, enemies or items), then disarms, so a piece lands
    /// audibly at most once and leaves at most one mark. Touching another gib piece is not an
    /// impact. Snapshot pieces are placed at rest and never armed.</para>
    /// </summary>
    internal sealed class BloodFXGibImpactProbe : MonoBehaviour
    {
        private BloodFXGibLaunchLatch _latch;
        private uint _deathId;

        /// <summary>A chunk rather than a recognizable piece: its landing sound plays quieter.</summary>
        internal bool IsChunk;

        internal void Arm(uint deathId)
        {
            _deathId = deathId;
            _latch.Arm();
        }

        internal void Disarm()
        {
            _latch.Disarm();
        }

        private void OnCollisionEnter(Collision collision)
        {
            if (!_latch.IsArmed || collision == null)
                return;

            GameObject other = collision.gameObject;
            if (other != null && other.layer == BloodFXGibPieces.GibLayer)
                return;

            if (!_latch.TryFire())
                return;

            if (collision.contactCount == 0)
            {
                BloodFXGibAudio.PlayLand(transform.position, chunk: IsChunk);
                return;
            }

            ContactPoint contact = collision.GetContact(0);
            BloodFXGibAudio.PlayLand(contact.point, chunk: IsChunk);
            BloodFXDirector.PlaceGibImpactSpot(_deathId, contact.point, contact.normal);
        }
    }
}
