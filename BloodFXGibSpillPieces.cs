using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    // Spill deaths' chunks (#1414 S3). A Spill death throws only chunks, from the creature that
    // killed the player, through the same pool, launch, burst and burst sound as a Full death's
    // pieces: no recognizable piece, no suit, no head, no blast and no survivor.
    internal static partial class BloodFXGibPieces
    {
        /// <summary>Below this squared length, the Mouth burst heading is straight down.</summary>
        private const float MinSpillHeadingSqr = 0.0001f;

        private static readonly BloodFXGibSpillChunk[] SpillChunks = new BloodFXGibSpillChunk[BloodFXGibSpillLayout.MaxChunks];

        /// <summary>
        /// Launches <paramref name="worldSpill"/>'s chunks (world space) from
        /// <paramref name="origin"/> and plays its burst and burst sound there. Returns how many
        /// chunks launched: 0 with BloodFX disabled, without the gib kit or without chunk prefabs.
        /// Every peer that receives the same spill lays out the same chunks
        /// (<see cref="BloodFXGibSpillLayout.Select"/>); only the origin is this peer's own.
        /// </summary>
        internal static int SpawnSpill(in BloodFXGibSpill worldSpill, Vector3 origin)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !RefreshPrefabs())
                return 0;

            uint deathId = worldSpill.DeathId;
            int count = BloodFXGibSpillLayout.Select(worldSpill, VariantCounts[(int)BloodFXGibCategory.Chunk], SpillChunks);
            float now = Time.time;

            BloodFXDirector.OpenGibDecalShare(deathId);
            int launched = 0;
            for (int i = 0; i < count; i++)
            {
                BloodFXGibSpillChunk chunk = SpillChunks[i];
                Piece piece = Take(BloodFXGibCategory.Chunk, chunk.Variant);
                if (piece == null)
                    continue;

                Launch(
                    piece,
                    deathId,
                    origin + ToVector(chunk.Offset),
                    Quaternion.Euler(ToVector(chunk.Euler)),
                    ToVector(chunk.Velocity),
                    ToVector(chunk.Spin),
                    worldSpill.LifetimeSeconds,
                    null,
                    now);
                launched++;
            }

            BloodFXDirector.PlayGibBurst(deathId, origin, SpillHeading(worldSpill));
            BloodFXGibAudio.PlayBurst(origin);
            return launched;
        }

        /// <summary>
        /// Mouth: down, bent by the creature's inherited velocity (straight down without one).
        /// Burst: up.
        /// </summary>
        private static Vector3 SpillHeading(in BloodFXGibSpill spill)
        {
            if (spill.Style != BloodFXGibSpillStyle.Mouth)
                return Vector3.up;

            Vector3 heading = Vector3.down + ToVector(spill.Velocity);
            return heading.sqrMagnitude > MinSpillHeadingSqr ? heading.normalized : Vector3.down;
        }
    }
}
