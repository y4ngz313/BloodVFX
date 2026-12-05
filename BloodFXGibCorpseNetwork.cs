using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    // Post-death corpse impact detonation over the gib network (Y4NGZ.BloodFX.GibCorpse.v1).
    // Host-authoritative: only the host rolls Creature.ThrowImpact policy & chance, marks the
    // slot gibbed in the shared BloodFXGibLedger, broadcasts GibCorpse.v1 (Full) or GibTear.v1
    // (Partial) to feature-capable clients, hides the intact DeadBodyInfo safely across peers,
    // spawns rebound-biased gib chunks/decals/audio at the impact point, and spawns the
    // recoverable severed head on Full detonation.
    internal static partial class BloodFXGibNetwork
    {
        private const string CorpseTracePrefix = "GibCorpse: ";

        // GrabbableObject.FallToGround's floor mask (same as BloodFXHeadBodyHost.FallMask).
        private const int CorpseHeadFloorMask = 268437760;
        private const float CorpseHeadFloorProbeReach = 2.5f;

        private static readonly BloodFXGibCorpseRecords CorpseRecords = new BloodFXGibCorpseRecords();
        private static readonly BloodFXGibCorpseQueue CorpseQueue = new BloodFXGibCorpseQueue();
        private static readonly BloodFXWireWriter CorpseWriter = new BloodFXWireWriter(BloodFXWire.GibCorpse.MaxPayloadBytes);
        private static readonly List<BloodFXGibCorpseDetonation> CorpseReplays = new List<BloodFXGibCorpseDetonation>(4);
        private static readonly List<int> CorpseReadySlots = new List<int>(4);
        private static readonly List<uint> CorpseExpiredDeaths = new List<uint>(4);
        private static readonly List<PendingGrabDisable> PendingGrabDisables = new List<PendingGrabDisable>(4);
        private static readonly Func<int, int> CorpseCurrentDeath = BloodFXGibPartialNetwork.CurrentDeath;
        private static readonly Func<int, BloodFXGibCorpseSlotView> CorpseSlotView = CorpseViewOf;

        private static uint _corpseImpactCounter;
        private static bool _corpseDropWarned;

        // ------------------------------------------------------------------ host API entry

        private static bool RequestCorpseImpactGibHost(
            int playerSlot,
            string sourceKey,
            BloodFXGibVec3 impactPoint,
            BloodFXGibVec3 impactNormal,
            BloodFXGibVec3 impactVelocity)
        {
            bool isHost = BloodFXNet.IsHost;
            bool gibKitReady = (BloodFXBootstrap.Enabled?.Value ?? false) && BloodFXAssets.HasGibAssets;
            BloodFXPolicy policy = BloodFXNet.Policy;

            PlayerControllerB player = isHost ? PlayerAt(playerSlot) : null;
            DeadBodyInfo body = player != null && player.isPlayerDead ? player.deadBody : null;
            bool hasIntactCorpse = body != null && !body.deactivated && body.gameObject.activeInHierarchy;
            GrabbableObject grab = hasIntactCorpse ? body.grabBodyObject : null;
            bool corpseHeld = grab != null
                && (grab.isHeld
                    || grab.isHeldByEnemy
                    || grab.heldByPlayerOnServer
                    || (grab is RagdollGrabbableObject ragdollGrab && ragdollGrab.heldByEnemy));
            bool alreadyGibbed = isHost && Ledger.IsBodyGibbed(playerSlot);

            byte localKinds = BloodFXGibKindRegistry.RegisteredMask;
            BloodFXFeatures localFeatures = BloodFXNet.LocalFeatures;
            bool canFull = isHost
                && (policy.Rules.HostKindMask & localKinds & BloodFXGibKinds.Bit(BloodFXGibKind.Full)) != 0
                && (localFeatures & BloodFXFeatures.GibCorpseDetonate) != 0
                && !BloodFXNet.HasFeatureGap(BloodFXFeatures.GibCorpseDetonate)
                && (player == null || !IsButlerWaitingForBody(player));

            BloodFXGibPartialLimb tearableLimbs = hasIntactCorpse && policy.HasRules
                ? BloodFXGibImpactNetwork.TearableLimbsOf(playerSlot, body, policy.Rules.PartialLimbs)
                : BloodFXGibPartialLimb.None;
            bool canPartial = isHost
                && (policy.Rules.HostKindMask & localKinds & BloodFXGibKinds.Bit(BloodFXGibKind.Partial)) != 0
                && (localFeatures & BloodFXFeatures.GibImpactTear) != 0
                && !BloodFXNet.HasFeatureGap(BloodFXFeatures.GibImpactTear)
                && tearableLimbs != BloodFXGibPartialLimb.None;

            uint attempt = isHost ? unchecked(++_corpseImpactCounter) : 0u;
            uint rollSeed = isHost && policy.HasRules
                ? BloodFXGibRoll.Seed(policy.Epoch, playerSlot, attempt, policy.Rules.RoundSalt)
                : 0u;

            var context = new BloodFXGibCorpseContext(
                isHost,
                gibKitReady,
                playerSlot,
                hasIntactCorpse,
                corpseHeld,
                alreadyGibbed,
                canFull,
                canPartial,
                tearableLimbs,
                hasIntactCorpse ? body.transform.eulerAngles.y : 0f,
                rollSeed);

            BloodFXGibCorpseDecision decision = BloodFXGibCorpsePlan.Decide(
                context, policy, sourceKey, impactPoint, impactNormal, impactVelocity);
            if (!decision.Accepted)
            {
                BloodFXBootstrap.Trace(
                    CorpseTracePrefix + $"Refused RequestCorpseImpactGib(slot {playerSlot}, '{sourceKey}'): "
                    + BloodFXGibCorpsePlan.Explain(decision.Verdict) + ".");
                return false;
            }

            float lifetime = Mathf.Clamp(
                policy.GibPieceLifetimeSeconds, BloodFXGibOutcome.MinLifetimeSeconds, BloodFXGibOutcome.MaxLifetimeSeconds);
            int suitId = player.currentSuitID;
            BloodFXGibVec3 unitNormal = BloodFXGibCorpsePlan.NormalizeNormal(impactNormal);
            BloodFXGibVec3 rebound = BloodFXGibCorpsePlan.ReboundVelocity(unitNormal, impactVelocity);

            if (decision.Kind == BloodFXGibKind.Full)
                return ExecuteHostFullDetonation(playerSlot, player, body, decision.CanonicalKey, impactPoint, unitNormal, rebound, suitId, lifetime);

            return ExecuteHostPartialTear(playerSlot, player, body, decision.TearLimb, impactPoint, rebound, suitId, lifetime);
        }

        private static bool ExecuteHostFullDetonation(
            int slot,
            PlayerControllerB player,
            DeadBodyInfo body,
            string canonicalKey,
            in BloodFXGibVec3 impactPoint,
            in BloodFXGibVec3 unitNormal,
            in BloodFXGibVec3 reboundVelocity,
            int suitId,
            float lifetime)
        {
            if (!Ledger.TryCertifyPostDeath(slot, BloodFXGibKind.Full, player.actualClientId, suitId, Now, lifetime, out uint deathId))
                return false;

            BloodFXGibImpactNetwork.OnCorpseConsumed(slot);
            BloodFXGibPartialNetwork.OnCorpseConsumed(slot);

            StartOfRound round = StartOfRound.Instance;
            Vector3 center = ToVector(BloodFXGibCorpsePlan.DetonationCenter(impactPoint, unitNormal));
            bool inShip = round != null && BloodFXDirector.IsInShip(round.shipBounds, round.elevatorTransform, center);
            float yaw = body.transform.eulerAngles.y;
            uint seed = NextSeed();
            int survivorMax = BloodFXBootstrap.GibSurvivorPieces?.Value ?? BloodFXGibCounts.DefaultMaxSurvivors;
            int chunkMax = BloodFXBootstrap.GibChunkPieces?.Value ?? BloodFXGibCounts.DefaultMaxChunks;

            var detonation = new BloodFXGibCorpseDetonation(
                deathId,
                slot,
                seed,
                inShip,
                replay: false,
                impactPoint,
                unitNormal,
                reboundVelocity,
                yaw,
                suitId,
                lifetime,
                survivorMax,
                chunkMax);

            CorpseRecords.Put(detonation);

            BloodFXGibCorpseDetonation wire = ToShipFrame(detonation);
            wire.Write(CorpseWriter);
            bool sent = BloodFXNet.SendToClients(
                BloodFXWire.GibCorpseName,
                CorpseWriter,
                BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules,
                BloodFXFeatures.GibCorpseDetonate);

            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Corpse detonation #{deathId}: slot {slot} (source {canonicalKey}, Full) at "
                + $"{BloodFXDirector.Format(center)} "
                + (sent ? "sent to capable clients." : "shown on host only."));

            ShowCorpseDetonation(detonation);

            // Spawn the recoverable severed head right at the impact spot (between floor and ceiling).
            Vector3 headFeet = ResolveCorpseHeadFeet(center);
            var headOutcome = new BloodFXGibOutcome(
                deathId,
                seed,
                ToGib(headFeet),
                yaw,
                reboundVelocity,
                suitId,
                inShip,
                lifetime,
                (float)Now,
                survivorMax,
                chunkMax,
                BloodFXGibKind.Full,
                canonicalKey);
            long headStart = BloodFXGibFrameCost.Begin();
            BloodFXHeadBodyHost.OnCertifiedDeath(slot, headOutcome);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Head, headStart);
            return true;
        }

        private static bool ExecuteHostPartialTear(
            int slot,
            PlayerControllerB player,
            DeadBodyInfo body,
            BloodFXGibPartialLimb limb,
            in BloodFXGibVec3 impactPoint,
            in BloodFXGibVec3 reboundVelocity,
            int suitId,
            float lifetime)
        {
            if (!BloodFXGibImpactNetwork.CanTearCorpse(slot, body, limb))
                return false;

            if (!Ledger.TryCertifyPostDeath(slot, BloodFXGibKind.Partial, player.actualClientId, suitId, Now, lifetime, out uint deathId))
                return false;

            if (!BloodFXGibImpactNetwork.TryPublishCorpseImpactTear(
                    slot, body, deathId, limb, impactPoint, reboundVelocity, suitId, lifetime, out _))
            {
                Ledger.InvalidateSlot(slot);
                return false;
            }

            return true;
        }

        // ------------------------------------------------------------------ wire & late join

        private static void OnCorpseDetonation(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXGibCorpseDetonation.TryRead(ref reader, out BloodFXGibCorpseDetonation wire))
            {
                WarnDropOnce(ref _corpseDropWarned, "Dropped a malformed corpse detonation from the host.");
                return;
            }

            ShowCorpseDetonation(ToWorldFrame(wire));
        }

        private static void SendCorpseReplaysTo(ulong clientId, BloodFXCapabilities capabilities)
        {
            if (CorpseRecords.Count == 0 || !BloodFXNet.IsHost)
                return;

            const BloodFXCapabilities required = BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules;
            if ((capabilities & required) != required
                || (BloodFXNet.FeaturesOf(clientId) & BloodFXFeatures.GibCorpseDetonate) == 0)
            {
                return;
            }

            CorpseReplays.Clear();
            CorpseRecords.CollectForJoin(CorpseReplays);
            int sent = 0;
            for (int i = 0; i < CorpseReplays.Count; i++)
            {
                CorpseReplays[i].Write(CorpseWriter);
                if (BloodFXNet.SendToClient(clientId, BloodFXWire.GibCorpseName, CorpseWriter))
                    sent++;
            }

            if (CorpseReplays.Count > 0)
                BloodFXBootstrap.Trace(CorpseTracePrefix + $"Sent client {clientId} {sent} of {CorpseReplays.Count} corpse detonation replay(s).");
            CorpseReplays.Clear();
        }

        // ------------------------------------------------------------------ every peer

        private static void ShowCorpseDetonation(in BloodFXGibCorpseDetonation world)
        {
            if (!CorpseQueue.TryMarkSeen(world.DeathId))
            {
                BloodFXBootstrap.Trace(CorpseTracePrefix + $"Corpse detonation #{world.DeathId} already handled; duplicate ignored.");
                return;
            }

            if (!world.Replay && Seen.TryAdd(world.DeathId))
                BloodFXGibPieces.SpawnCorpseDetonation(world);

            BloodFXGibImpactNetwork.OnCorpseConsumed(world.Slot);
            if (!TryConsumeSlotCorpse(world.Slot))
            {
                CorpseQueue.Enqueue(
                    world.DeathId,
                    world.Slot,
                    world.Replay,
                    Now,
                    BloodFXGibPartialNetwork.CurrentDeath(world.Slot),
                    CorpseViewOf(world.Slot).Dead);
            }
        }

        private static bool TryConsumeSlotCorpse(int slot)
        {
            PlayerControllerB player = PlayerAt(slot);
            if (player == null || !player.isPlayerDead || player.deadBody == null)
                return false;

            ConsumeCorpse(player.deadBody);
            return true;
        }

        /// <summary>
        /// Safely hides and deactivates an already-spawned <see cref="DeadBodyInfo"/> on this peer
        /// without destroying the GameObject early (so vanilla <c>StartOfRound.ReviveDeadPlayers</c>
        /// still cleans it up and references to <c>player.deadBody</c> never NRE, while
        /// <c>StartOfRound.GetBodiesInShip</c> and <c>ElevatorAnimationEvents.SetBodiesKinematic</c>
        /// skip it because it is inactive with <c>isInShip == false</c>).
        /// </summary>
        private static void ConsumeCorpse(DeadBodyInfo body)
        {
            if (body == null)
                return;

            body.attachedTo = null;
            body.attachedLimb = null;
            body.secondaryAttachedTo = null;
            body.secondaryAttachedLimb = null;
            body.parentedToShip = false;
            body.isInShip = false;
            if (body.transform.parent != null)
                body.transform.SetParent(null, worldPositionStays: true);

            if (body.radarDot != null)
                body.radarDot.gameObject.SetActive(false);

            if (body.grabBodyObject != null)
                NeutralizeGrabObject(body.grabBodyObject);
            else if (!body.deactivated)
                TrackPendingGrabCleanup(body);

            ScanNodeProperties scan = body.GetComponentInChildren<ScanNodeProperties>(true);
            if (scan != null && scan.TryGetComponent(out Collider scanCollider))
                scanCollider.enabled = false;

            if (!body.deactivated || body.gameObject.activeSelf)
                body.DeactivateBody(false);

            if (body.bodyParts != null)
            {
                for (int i = 0; i < body.bodyParts.Length; i++)
                {
                    Rigidbody rb = body.bodyParts[i];
                    if (rb == null)
                        continue;

                    if (!rb.isKinematic)
                    {
                        rb.velocity = Vector3.zero;
                        rb.angularVelocity = Vector3.zero;
                        rb.isKinematic = true;
                    }

                    rb.detectCollisions = false;
                    if (rb.TryGetComponent(out Collider col))
                        col.enabled = false;
                }
            }
        }

        private static void NeutralizeGrabObject(GrabbableObject grab)
        {
            if (grab == null)
                return;

            grab.deactivated = true;
            grab.grabbable = false;
            grab.grabbableToEnemies = false;
            grab.heldByPlayerOnServer = true;
            grab.EnablePhysics(false);
            grab.enabled = false;
            if (HoarderBugAI.grabbableObjectsInMap != null)
                HoarderBugAI.grabbableObjectsInMap.Remove(grab.gameObject);
        }

        private static void TrackPendingGrabCleanup(DeadBodyInfo body)
        {
            int id = body.GetInstanceID();
            for (int i = 0; i < PendingGrabDisables.Count; i++)
            {
                if (PendingGrabDisables[i].BodyId == id)
                    return;
            }

            PendingGrabDisables.Add(new PendingGrabDisable(body, id, Now));
        }

        // ------------------------------------------------------------------ lifecycle & tick

        private static void TickCorpseDetonations()
        {
            if (CorpseQueue.Count > 0)
            {
                CorpseQueue.Drain(Now, CorpseCurrentDeath, CorpseSlotView, CorpseReadySlots, CorpseExpiredDeaths);
                for (int i = 0; i < CorpseReadySlots.Count; i++)
                    TryConsumeSlotCorpse(CorpseReadySlots[i]);

                for (int i = 0; i < CorpseExpiredDeaths.Count; i++)
                {
                    BloodFXBootstrap.Trace(
                        CorpseTracePrefix + $"Corpse detonation #{CorpseExpiredDeaths[i]} found no corpse within "
                        + $"{BloodFXGibCorpseQueue.MaxWaitSeconds:0.#}s; hide wait expired.");
                }

                CorpseReadySlots.Clear();
                CorpseExpiredDeaths.Clear();
            }

            if (PendingGrabDisables.Count > 0)
            {
                double now = Now;
                for (int i = PendingGrabDisables.Count - 1; i >= 0; i--)
                {
                    PendingGrabDisable pending = PendingGrabDisables[i];
                    if (pending.Body == null || now - pending.Since >= BloodFXGibCorpseQueue.MaxWaitSeconds)
                    {
                        PendingGrabDisables.RemoveAt(i);
                        continue;
                    }

                    if (pending.Body.grabBodyObject != null)
                    {
                        NeutralizeGrabObject(pending.Body.grabBodyObject);
                        PendingGrabDisables.RemoveAt(i);
                    }
                }
            }

            if (CorpseRecords.Count > 0 && BloodFXNet.IsHost)
            {
                for (int i = CorpseRecords.Count - 1; i >= 0; i--)
                {
                    int slot = CorpseRecords.SlotAt(i);
                    PlayerControllerB player = PlayerAt(slot);
                    if (player != null && !player.isPlayerDead && CorpseRecords.RemoveSlot(slot))
                        BloodFXBootstrap.Trace(CorpseTracePrefix + $"Slot {slot} is alive again; its corpse detonation record is void.");
                }
            }
        }

        private static void OnCorpseSlotGone(int slot)
        {
            CorpseRecords.RemoveSlot(slot);
            CorpseQueue.DropSlot(slot);
        }

        private static void ClearCorpseDetonations()
        {
            CorpseRecords.Clear();
            CorpseQueue.Clear();
            PendingGrabDisables.Clear();
            _corpseImpactCounter = 0u;
        }

        // ------------------------------------------------------------------ frames & helpers

        private static BloodFXGibCorpseSlotView CorpseViewOf(int slot)
        {
            PlayerControllerB player = PlayerAt(slot);
            if (player == null)
                return default;

            DeadBodyInfo body = player.deadBody;
            return new BloodFXGibCorpseSlotView(player.isPlayerDead, body != null ? body.GetInstanceID() : 0);
        }

        private static Vector3 ResolveCorpseHeadFeet(Vector3 center)
        {
            if (Physics.Raycast(center, Vector3.down, out RaycastHit hit, CorpseHeadFloorProbeReach, CorpseHeadFloorMask, QueryTriggerInteraction.Ignore))
                return hit.point;

            return center;
        }

        private static BloodFXGibCorpseDetonation ToShipFrame(in BloodFXGibCorpseDetonation world)
        {
            if (!world.InShip || world.Replay)
                return world;

            Transform elevator = ResolveElevator();
            if (elevator == null)
                return world.WithPose(world.ImpactPoint, world.ImpactNormal, world.LaunchVelocity, world.Yaw, false);

            WorldToShip(elevator, world.ImpactPoint, world.Yaw, world.LaunchVelocity,
                out BloodFXGibVec3 localPoint, out float localYaw, out BloodFXGibVec3 localVelocity);
            BloodFXGibVec3 localNormal = BloodFXGibCorpsePlan.NormalizeNormal(
                ToGib(elevator.InverseTransformDirection(ToVector(world.ImpactNormal))));
            return world.WithPose(localPoint, localNormal, localVelocity, localYaw, true);
        }

        private static BloodFXGibCorpseDetonation ToWorldFrame(in BloodFXGibCorpseDetonation wire)
        {
            if (!wire.InShip || wire.Replay)
                return wire;

            Transform elevator = ResolveElevator();
            if (elevator == null)
                return wire.WithPose(wire.ImpactPoint, wire.ImpactNormal, wire.LaunchVelocity, wire.Yaw, false);

            ShipToWorld(elevator, wire.ImpactPoint, wire.Yaw, wire.LaunchVelocity,
                out BloodFXGibVec3 worldPoint, out float worldYaw, out BloodFXGibVec3 worldVelocity);
            BloodFXGibVec3 worldNormal = BloodFXGibCorpsePlan.NormalizeNormal(
                ToGib(elevator.TransformDirection(ToVector(wire.ImpactNormal))));
            return wire.WithPose(worldPoint, worldNormal, worldVelocity, worldYaw, true);
        }

        private readonly struct PendingGrabDisable
        {
            internal readonly DeadBodyInfo Body;
            internal readonly int BodyId;
            internal readonly double Since;

            internal PendingGrabDisable(DeadBodyInfo body, int bodyId, double since)
            {
                Body = body;
                BodyId = bodyId;
                Since = since;
            }
        }
    }
}
