using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    // Spill deaths over the gib network (#1414 S3). The host's Spill handler publishes one
    // GibSpill.v1 per certified Spill death through the scene below: it picks the anchor creature
    // by the death's source (the giant that held the victim, the bloom that burst out of it, the
    // emerged Earth Leviathan nearest the place of death), sends the message to the capable
    // clients (the place of death ship-relative when the death was in the ship, the inherited
    // velocity always in world space) and shows the spill itself. Every peer resolves the anchor
    // creature by its NGO id on its own and launches from it, or from the place of death when the
    // creature is not spawned there or strayed more than BloodFXGibSpillLayout.MaxAnchorDriftMetres
    // from it. Spill pieces are live pieces like any other, so the join snapshot and the round
    // clear cover them unchanged.
    internal static partial class BloodFXGibNetwork
    {
        /// <summary>A Cadaver Bloom's launch point above its root, metres, in its own space.</summary>
        private const float BloomAnchorHeight = 1f;

        /// <summary>
        /// The Earth Leviathan's launch point above the place of death, metres: inside the maw that
        /// took the player from below. The worm's root holds still at its emerge point for the whole
        /// leap, so every peer lands this point on the same spot.
        /// </summary>
        private const float WormMouthHeight = 2f;

        /// <summary>A giant's hold track older than this, seconds, no longer anchors a death.</summary>
        private const double GiantTrackMaxAgeSeconds = 3.0;

        private static readonly BloodFXGibSpillHandler SpillHandler = new BloodFXGibSpillHandler(new SpillScene());
        private static readonly BloodFXWireWriter SpillWriter = new BloodFXWireWriter(BloodFXGibSpill.MaxPayloadBytes);

        private static bool _spillDropWarned;

        /// <summary>The gib network's clock, for <see cref="BloodFXGibSpillHooks"/>' hold samples.</summary>
        internal static double SpillClock => Now;

        /// <summary>Clients: one certified Spill death from the host.</summary>
        private static void OnSpill(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXGibSpill.TryRead(ref reader, out BloodFXGibSpill wire))
            {
                WarnDropOnce(ref _spillDropWarned, "Dropped a malformed gib spill from the host.");
                return;
            }

            if (!Seen.TryAdd(wire.DeathId))
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Spill death #{wire.DeathId} already shown; duplicate ignored.");
                return;
            }

            ShowSpill(ToWorldFrame(wire));
        }

        /// <summary>
        /// Host, from the Spill handler: marks the death shown here, sends it to every client that
        /// announced the gib kit, the v2 gib messages and Spill (#1414 S2 kind bits), and shows it.
        /// </summary>
        private static void PublishSpill(in BloodFXGibSpill spill)
        {
            if (!Seen.TryAdd(spill.DeathId))
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Spill death #{spill.DeathId} already shown; not published again.");
                return;
            }

            BloodFXGibSpill wire = ToShipFrame(spill);
            wire.Write(SpillWriter);
            BloodFXCapabilities required = BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules
                                           | BloodFXKindCapabilities.ForKindMask(BloodFXGibKinds.Bit(BloodFXGibKind.Spill));
            BloodFXNet.SendToClients(BloodFXWire.GibSpillName, SpillWriter, required);
            ShowSpill(spill);
        }

        /// <summary>Every peer: launches <paramref name="world"/>'s chunks from this peer's origin, with one Info line.</summary>
        private static void ShowSpill(in BloodFXGibSpill world)
        {
            bool anchorFound = TryGetSpillAnchorWorld(world.AnchorId, world.AnchorOffset, out BloodFXGibVec3 anchorWorld);
            BloodFXGibVec3 origin = BloodFXGibSpillLayout.Origin(anchorFound, anchorWorld, world.Fallback, out bool usedAnchor);
            Vector3 launchOrigin = ToVector(origin);
            int launched = BloodFXGibPieces.SpawnSpill(world, launchOrigin);

            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Spill death #{world.DeathId} ({world.Style}): {launched}/{world.ChunkCount} chunk(s) from "
                + DescribeSpillOrigin(world, anchorFound, anchorWorld, usedAnchor) + $" at {BloodFXDirector.Format(launchOrigin)}.");
        }

        private static string DescribeSpillOrigin(in BloodFXGibSpill world, bool anchorFound, in BloodFXGibVec3 anchorWorld, bool usedAnchor)
        {
            if (usedAnchor)
                return $"anchor {world.AnchorId}";
            if (world.AnchorId == 0UL)
                return "the place of death (no anchor)";
            if (!anchorFound)
                return $"the place of death (anchor {world.AnchorId} is not spawned here)";

            return $"the place of death (anchor {world.AnchorId} is {BloodFXGibVec3.Distance(anchorWorld, world.Fallback):0.#} m away)";
        }

        /// <summary>The anchor's launch point in world space, when the anchor is spawned on this peer.</summary>
        private static bool TryGetSpillAnchorWorld(ulong anchorId, in BloodFXGibVec3 offset, out BloodFXGibVec3 world)
        {
            world = default;
            if (anchorId == 0UL)
                return false;

            NetworkManager network = NetworkManager.Singleton;
            if (network == null
                || network.SpawnManager == null
                || !network.SpawnManager.SpawnedObjects.TryGetValue(anchorId, out NetworkObject anchor)
                || anchor == null)
            {
                return false;
            }

            world = ToGib(anchor.transform.TransformPoint(ToVector(offset)));
            return true;
        }

        /// <summary>
        /// Host: the live, spawned Cadaver Bloom that burst out of <paramref name="slot"/>'s player
        /// and whose root lies within <see cref="BloodFXGibSpillLayout.MaxAnchorDriftMetres"/> of
        /// <paramref name="deathPlace"/> (world); of several, the nearest. Vanilla never resets a
        /// bloom's burstPlayer (CadaverBloomAI.cs:251) and the victim's claim reaches the host
        /// before CadaverGrowthAI.SyncBurstFromPlayerRpc, so without the distance an older bloom
        /// out of the same slot (a revived player) would anchor the death at once. Its launch point
        /// sits <see cref="BloomAnchorHeight"/> above its root; a bloom inherits no velocity.
        /// </summary>
        private static bool TryGetBloomAnchor(int slot, in BloodFXGibVec3 deathPlace, out BloodFXGibSpillAnchor anchor)
        {
            anchor = default;
            PlayerControllerB player = PlayerAt(slot);
            RoundManager manager = RoundManager.Instance;
            if (player == null || manager == null || manager.SpawnedEnemies == null)
                return false;

            const float maxSqrDistance = BloodFXGibSpillLayout.MaxAnchorDriftMetres * BloodFXGibSpillLayout.MaxAnchorDriftMetres;
            List<EnemyAI> enemies = manager.SpawnedEnemies;
            Vector3 place = ToVector(deathPlace);
            ulong bestId = 0UL;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < enemies.Count; i++)
            {
                if (!(enemies[i] is CadaverBloomAI bloom) || bloom == null || bloom.isEnemyDead || bloom.burstPlayer != player)
                    continue;

                NetworkObject network = bloom.NetworkObject;
                if (network == null || !network.IsSpawned)
                    continue;

                float distance = (bloom.transform.position - place).sqrMagnitude;
                if (!(distance <= maxSqrDistance) || distance >= bestDistance)
                    continue;

                bestDistance = distance;
                bestId = network.NetworkObjectId;
            }

            if (bestId == 0UL)
                return false;

            anchor = new BloodFXGibSpillAnchor(bestId, new BloodFXGibVec3(0f, BloomAnchorHeight, 0f), default);
            return true;
        }

        /// <summary>
        /// Host: the live, spawned, emerged Earth Leviathan whose root lies nearest
        /// <paramref name="deathPlace"/> (world). No distance limit: the worm takes a player
        /// anywhere along its leap, far from its root, and <see cref="BloodFXGibSpillLayout.Origin"/>
        /// launches from the place of death on a peer where the worm has already gone back into
        /// the ground. Its launch point sits <see cref="WormMouthHeight"/> above the place of death,
        /// in the worm's own space; the root does not move during the leap, so a worm passes on
        /// no velocity.
        /// </summary>
        private static bool TryGetWormAnchor(in BloodFXGibVec3 deathPlace, out BloodFXGibSpillAnchor anchor)
        {
            anchor = default;
            RoundManager manager = RoundManager.Instance;
            if (manager == null || manager.SpawnedEnemies == null)
                return false;

            List<EnemyAI> enemies = manager.SpawnedEnemies;
            Vector3 place = ToVector(deathPlace);
            NetworkObject best = null;
            float bestDistance = float.MaxValue;
            for (int i = 0; i < enemies.Count; i++)
            {
                if (!(enemies[i] is SandWormAI worm) || worm == null || worm.isEnemyDead || !worm.emerged)
                    continue;

                NetworkObject network = worm.NetworkObject;
                if (network == null || !network.IsSpawned)
                    continue;

                float distance = (worm.transform.position - place).sqrMagnitude;
                if (!(distance < bestDistance))
                    continue;

                bestDistance = distance;
                best = network;
            }

            if (best == null)
                return false;

            Vector3 offset = best.transform.InverseTransformPoint(place + Vector3.up * WormMouthHeight);
            anchor = new BloodFXGibSpillAnchor(best.NetworkObjectId, ToGib(offset), default);
            return true;
        }

        private static BloodFXGibSpill ToShipFrame(in BloodFXGibSpill world)
        {
            if (!world.InShip)
                return world;

            Transform elevator = ResolveElevator();
            if (elevator == null)
                return world.WithFallback(world.Fallback, false);

            WorldToShip(elevator, world.Fallback, 0f, default, out BloodFXGibVec3 fallback, out _, out _);
            return world.WithFallback(fallback, true);
        }

        private static BloodFXGibSpill ToWorldFrame(in BloodFXGibSpill wire)
        {
            if (!wire.InShip)
                return wire;

            Transform elevator = ResolveElevator();
            if (elevator == null)
                return wire.WithFallback(wire.Fallback, false);

            ShipToWorld(elevator, wire.Fallback, 0f, default, out BloodFXGibVec3 fallback, out _, out _);
            return wire.WithFallback(fallback, true);
        }

        /// <summary>The host's Spill handler's view of the game.</summary>
        private sealed class SpillScene : IBloodFXGibSpillScene
        {
            public double Now => BloodFXGibNetwork.Now;

            public bool TryResolveAnchor(int source, int slot, in BloodFXGibVec3 deathPlace, out BloodFXGibSpillAnchor anchor)
            {
                switch (source)
                {
                    case BloodFXGibSourceTable.ForestGiantIndex:
                        return BloodFXGibSpillHooks.TryGetGiantAnchor(slot, deathPlace, BloodFXGibNetwork.Now, GiantTrackMaxAgeSeconds, out anchor);
                    case BloodFXGibSourceTable.EarthLeviathanIndex:
                        return TryGetWormAnchor(deathPlace, out anchor);
                    default:
                        return TryGetBloomAnchor(slot, deathPlace, out anchor);
                }
            }

            public void Publish(in BloodFXGibSpill spill)
            {
                PublishSpill(spill);
            }
        }
    }
}
