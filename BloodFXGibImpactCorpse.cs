using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One corpse the host armed for impact tears (#1571 Track B): its sentinels, one per limb
    /// part, and when it spawned. Host only; <see cref="BloodFXGibImpactNetwork"/> owns the list
    /// and disarms it (destroys the sentinels) when the window ends, the cap is reached, the body
    /// is pinned, held, despawned or its slot is alive again, the slot leaves, or the round clears.
    /// </summary>
    internal sealed class BloodFXGibImpactCorpse
    {
        internal readonly DeadBodyInfo Body;
        internal readonly Transform Root;
        internal readonly int Slot;
        internal readonly int BodyId;

        /// <summary><c>Time.timeAsDouble</c> at <c>DeadBodyInfo.Start</c>: the arming window starts here.</summary>
        internal readonly double SpawnedAt;

        internal readonly List<BloodFXGibImpactSentinel> Sentinels = new List<BloodFXGibImpactSentinel>(10);

        /// <summary>False once disarmed: a sentinel still receiving a contact this frame ignores it.</summary>
        internal bool Armed;

        internal BloodFXGibImpactCorpse(DeadBodyInfo body, int slot, double spawnedAt)
        {
            Body = body;
            Root = body.transform;
            Slot = slot;
            BodyId = body.GetInstanceID();
            SpawnedAt = spawnedAt;
        }

        /// <summary>Destroys every sentinel still alive and stops listening.</summary>
        internal void Disarm()
        {
            Armed = false;
            for (int i = 0; i < Sentinels.Count; i++)
            {
                BloodFXGibImpactSentinel sentinel = Sentinels[i];
                if (sentinel != null)
                {
                    sentinel.Corpse = null;
                    UnityEngine.Object.Destroy(sentinel);
                }
            }

            Sentinels.Clear();
        }
    }
}
