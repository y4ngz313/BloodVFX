using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Bloody footprints (#1301, design section 4).
    ///
    /// <para><b>Owner.</b> Only the owner has real grounded, jump and fall state, so only the owner
    /// turns footsteps into prints: a <c>PlayFootstepLocal</c> postfix (that method passes its guard
    /// on the owner alone, PCB:4370-4385) runs <see cref="BloodFXFootprintGait"/> with a ray under
    /// the actual <c>foot.L</c>/<c>foot.R</c> bone. Contamination (<see cref="BloodFXFootprintContamination"/>)
    /// is owner-only too: the owner's canonical wound and a contact inside a wet pool add steps,
    /// nothing else. The owner shows its own print at once and, when the host relays footprints,
    /// sends it (<c>Footprint.v1</c>) with its pose local to the ship, a NetworkObject's physics
    /// frame, or the world.</para>
    ///
    /// <para><b>Host.</b> Validates that the sender owns the slot, applies a per-sender token bucket,
    /// relays to Footprint-capable clients except the sender, shows it, and keeps a bounded ring
    /// for <c>FootprintSnapshot.v1</c>, which a joiner gets on <see cref="BloodFXNet.ClientReady"/>
    /// together with the pool registry.</para>
    ///
    /// <para><b>Observers</b> only show host-relayed prints; their own step callbacks never make a
    /// print or touch contamination (<c>PlayFootstepServer</c> is not patched). Without a BloodFX
    /// host (no policy) the owner shows its prints locally only.</para>
    ///
    /// <para>Prints need "Bloody Footprints Enabled" and the bundle's footprint decals; without the
    /// decals the loader has already logged once that footprints are unavailable, and nothing here
    /// shows or sends. Pools and contamination keep their bookkeeping either way.</para>
    /// </summary>
    internal static class BloodFXFootprints
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Footprints] ";

        // Vanilla DropBlood's floor mask, StartOfRound.collidersAndRoomMaskAndDefault (SOR:164):
        // Default, Room and the collider layers; never players.
        private const int FloorMask = 1107298561;

        // Ray from 0.25 m above the foot bone, 0.6 m down.
        private const float FootRayLift = 0.25f;
        private const float FootRayLength = 0.6f;

        private const int DefaultStepsFromWound = 8;
        private const int DefaultStepsFromPool = 14;
        private const int DefaultBudget = 64;
        private const float DefaultLifetimeSeconds = 45f;

        private static readonly BloodFXFootprintContamination Contamination = new BloodFXFootprintContamination();
        private static readonly BloodFXFootprintGait Gait = new BloodFXFootprintGait();
        private static readonly BloodFXFootprintRing Ring = new BloodFXFootprintRing();
        private static readonly BloodFXFootprintBuckets Buckets = new BloodFXFootprintBuckets();
        private static readonly OwnerFeet Feet = new OwnerFeet();

        private static readonly BloodFXWireWriter ContactWriter =
            new BloodFXWireWriter(BloodFXWire.Footprint.MaxPayloadBytes);

        private static readonly List<BloodFXPoolRecord> PoolScratch = new List<BloodFXPoolRecord>(BloodFXPoolRegistry.Capacity);
        private static readonly List<BloodFXAgedFootprint> PrintScratch = new List<BloodFXAgedFootprint>(64);

        private static BloodFXWireWriter _snapshotWriter;
        private static AccessTools.FieldRef<PlayerControllerB, bool> _isJumping;
        private static bool _initialized;
        private static bool _jumpUnboundLogged;
        private static bool _badContactLogged;
        private static bool _badSnapshotLogged;
        private static bool _foreignSlotLogged;
        private static uint _serial;

        /// <summary>The clock for pools and prints on this machine.</summary>
        internal static double Now => Time.realtimeSinceStartupAsDouble;

        private static bool PrintsEnabled =>
            (BloodFXBootstrap.Enabled?.Value ?? false)
            && (BloodFXBootstrap.BloodyFootprintsEnabled?.Value ?? false)
            && BloodFXAssets.HasFootprintAssets;

        private static int HostRingCapacity =>
            Mathf.Clamp(BloodFXBootstrap.FootprintBudget?.Value ?? DefaultBudget, 0, BloodFXFootprintLedger.MaxBudget);

        /// <summary>
        /// Once, from the bootstrap after the network core: the contact patch, the two message
        /// handlers and the lifecycle events. A failed patch costs only the footprints.
        /// </summary>
        internal static void Initialize(Harmony harmony)
        {
            if (_initialized)
                return;

            _initialized = true;
            try
            {
                harmony.PatchAll(typeof(BloodFXFootprintPatches));
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Footstep patch failed (" + e.GetType().Name + ": " + e.Message
                    + "); this player leaves no bloody footprints but still shows other players' prints.");
            }

            BindJumpState();
            BloodFXNet.RegisterHandler(BloodFXWire.FootprintName, OnFootprint);
            BloodFXNet.RegisterHandler(BloodFXWire.FootprintSnapshotName, OnFootprintSnapshot);
            BloodFXNet.ClientReady += OnClientReady;
            BloodFXNet.ClientLeft += OnClientLeft;
            BloodFXNet.RoundCleared += OnRoundCleared;
        }

        // ------------------------------------------------------------------ owner

        /// <summary>
        /// The local owner's canonical wound (BloodFXDirector.OnPlayerDamaged, owner path): feet carry
        /// at least "Steps After A Wound" bloody steps.
        /// </summary>
        internal static void OnOwnerWound(PlayerControllerB player)
        {
            if (!IsLocalOwner(player))
                return;

            Contamination.Raise(BloodFXBootstrap.FootprintStepsFromWound?.Value ?? DefaultStepsFromWound);
        }

        /// <summary>From the <c>PlayFootstepLocal</c> postfix. Owner only; observers never get here.</summary>
        internal static void OnOwnerFootstep(PlayerControllerB player)
        {
            // PlayFootstepLocal passes its guard on the owner alone (PCB:4372), but a postfix runs
            // whatever it decided: the owner check is repeated here and the rest of that guard
            // (ladder, special animation, player-controlled) is part of the step rules below.
            if (player == null || !player.IsOwner)
                return;

            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !IsLocalOwner(player) || !Feet.Bind(player))
                return;

            var state = new BloodFXOwnerStepState(
                player.isPlayerControlled,
                player.isPlayerDead,
                player.thisController != null && player.thisController.isGrounded,
                IsJumping(player),
                player.isFallingFromJump,
                player.isFallingNoJump,
                player.isClimbingLadder,
                player.inSpecialInteractAnimation,
                player.isUnderwater);

            double now = Now;
            BloodFXDecalRegistry.PrunePools();
            BloodFXStepResult result = Gait.TryStep(
                state,
                now,
                Contamination,
                BloodFXDecalRegistry.Pools,
                BloodFXBootstrap.FootprintStepsFromPool?.Value ?? DefaultStepsFromPool,
                Feet,
                out BloodFXFoot foot,
                out float intensity);

            if (result != BloodFXStepResult.Printed)
            {
                if (BloodFXBootstrap.Verbose && Contamination.Steps > 0)
                    BloodFXBootstrap.Trace($"Footprints: step not printed ({result}), {Contamination.Steps} bloody step(s) left.");
                return;
            }

            EmitOwnerPrint(player, foot, intensity);
        }

        /// <summary>
        /// Places the owner's print where the probe hit: projector +Z into the surface, toe (+Y) along
        /// the player's forward on the surface plane. Shown at once; sent when the host relays.
        /// </summary>
        private static void EmitOwnerPrint(PlayerControllerB player, BloodFXFoot foot, float intensity)
        {
            if (!PrintsEnabled)
                return;

            RaycastHit hit = Feet.LastHit;
            Vector3 normal = hit.normal;
            Transform body = player.thisPlayerBody != null ? player.thisPlayerBody : player.transform;
            Vector3 toe = Vector3.ProjectOnPlane(body.forward, normal);
            if (toe.sqrMagnitude <= 0.0001f)
                return;

            Quaternion rotation = Quaternion.LookRotation(-normal, toe.normalized);
            ResolveOwnerFrame(player, out BloodFXFootprintParent parent, out Transform frame, out ulong networkObjectId);
            Vector3 localPosition = BloodFXRigidFrame.ToLocal(frame, hit.point);
            Quaternion localRotation = BloodFXRigidFrame.ToLocal(frame, rotation);

            var contact = new BloodFXFootprintContact(
                (byte)Mathf.Clamp((int)player.playerClientId, 0, byte.MaxValue),
                ++_serial,
                foot,
                parent,
                networkObjectId,
                localPosition.x,
                localPosition.y,
                localPosition.z,
                localRotation.x,
                localRotation.y,
                localRotation.z,
                localRotation.w,
                BloodFXFootprintContact.QuantizeIntensity(intensity));

            bool shown = BloodFXFootprintRenderer.Place(
                foot, frame, localPosition, localRotation, contact.IntensityFraction, 0.0);

            bool sent = false;
            if (BloodFXNet.Policy.HostRelaysFootprints)
            {
                BloodFXFootprintWire.WriteContact(ContactWriter, contact);
                sent = BloodFXNet.SendToServer(BloodFXWire.FootprintName, ContactWriter);
            }

            if (BloodFXBootstrap.Verbose)
            {
                BloodFXBootstrap.Trace(
                    $"Footprints: owner print #{contact.Serial} foot={foot} parent={parent} "
                    + $"intensity={contact.IntensityFraction:0.00} shown={shown} sent={sent} "
                    + $"stepsLeft={Contamination.Steps} live={BloodFXFootprintRenderer.LiveCount}.");
            }
        }

        /// <summary>
        /// The owner decides the parent: the ship while <c>isInElevator</c>, else the physics
        /// parent's spawned NetworkObject (override parent first, as vanilla LateUpdate does,
        /// PCB:7513-7531), else the world.
        /// </summary>
        private static void ResolveOwnerFrame(
            PlayerControllerB player, out BloodFXFootprintParent parent, out Transform frame, out ulong networkObjectId)
        {
            networkObjectId = 0UL;
            StartOfRound round = StartOfRound.Instance;
            if (player.isInElevator && round != null && round.elevatorTransform != null)
            {
                parent = BloodFXFootprintParent.Ship;
                frame = round.elevatorTransform;
                return;
            }

            NetworkObject networkObject = null;
            if (player.overridePhysicsParent != null)
                networkObject = player.overridePhysicsParent.GetComponent<NetworkObject>();
            else if (player.physicsParent != null && round != null)
                networkObject = FindRegionNetworkObject(round, player.physicsParent);

            if (networkObject != null && networkObject.IsSpawned)
            {
                parent = BloodFXFootprintParent.NetworkObject;
                frame = FrameOf(networkObject);
                networkObjectId = networkObject.NetworkObjectId;
                return;
            }

            parent = BloodFXFootprintParent.World;
            frame = null;
        }

        /// <summary>The highest-priority physics region the owner stands in for that transform (PCB:7499-7507).</summary>
        private static NetworkObject FindRegionNetworkObject(StartOfRound round, Transform physicsParent)
        {
            List<PlayerPhysicsRegion> regions = round.CurrentPlayerPhysicsRegions;
            if (regions == null)
                return null;

            NetworkObject best = null;
            int bestPriority = int.MinValue;
            for (int i = 0; i < regions.Count; i++)
            {
                PlayerPhysicsRegion region = regions[i];
                if (region == null || region.physicsTransform != physicsParent || region.parentNetworkObject == null)
                    continue;

                if (region.priority > bestPriority)
                {
                    bestPriority = region.priority;
                    best = region.parentNetworkObject;
                }
            }

            return best;
        }

        /// <summary>
        /// The transform a NetworkObject parent means on every machine: the physics transform of its
        /// player physics region, which is what vanilla parents a standing player to on observers
        /// (PCB:4736-4738), or the object itself when it has none.
        /// </summary>
        private static Transform FrameOf(NetworkObject networkObject)
        {
            PlayerPhysicsRegion region = networkObject.GetComponentInChildren<PlayerPhysicsRegion>();
            return region != null && region.physicsTransform != null ? region.physicsTransform : networkObject.transform;
        }

        // ------------------------------------------------------------------ messages

        /// <summary>Footprint.v1: on the host from an owner (itself included), on a client from the host.</summary>
        private static void OnFootprint(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXFootprintWire.TryReadContact(ref reader, out BloodFXFootprintContact contact))
            {
                WarnOnce(ref _badContactLogged, $"Dropped a malformed footprint contact from client {sender}.");
                return;
            }

            if (BloodFXNet.IsHost)
                RelayFromOwner(sender, contact);
            else
                ShowRelayed(contact);
        }

        /// <summary>Host: validate, rate-limit, relay, ring, show.</summary>
        private static void RelayFromOwner(ulong sender, in BloodFXFootprintContact contact)
        {
            if (!BloodFXNet.Policy.HostRelaysFootprints)
                return;

            if (!BloodFXNet.SenderOwnsSlot(sender, contact.Slot))
            {
                WarnOnce(ref _foreignSlotLogged, $"Dropped a footprint from client {sender} for slot {contact.Slot} it does not own.");
                return;
            }

            double now = Now;
            if (!Buckets.TryTake(sender, now))
            {
                if (BloodFXBootstrap.Verbose)
                    BloodFXBootstrap.Trace($"Footprints: client {sender} over its print rate; contact #{contact.Serial} dropped.");
                return;
            }

            Ring.Add(contact, now, HostRingCapacity);

            BloodFXFootprintWire.WriteContact(ContactWriter, contact);
            BloodFXNet.SendToClients(BloodFXWire.FootprintName, ContactWriter, BloodFXCapabilities.Footprint, sender);

            // The host's own prints were shown by its owner path already.
            NetworkManager network = NetworkManager.Singleton;
            if (network != null && sender != network.LocalClientId)
                Show(contact, 0.0);
        }

        /// <summary>Client: a print another player's owner made, relayed by the host.</summary>
        private static void ShowRelayed(in BloodFXFootprintContact contact)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round != null && round.localPlayerController != null
                && (int)round.localPlayerController.playerClientId == contact.Slot)
            {
                return;
            }

            Show(contact, 0.0);
        }

        /// <summary>
        /// FootprintSnapshot.v1 on a joiner: replaces this machine's pools and prints with the host's,
        /// pools wet for what is left of their 120 s and prints fading from their host age.
        /// </summary>
        private static void OnFootprintSnapshot(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXFootprintWire.TryReadSnapshot(ref reader, PoolScratch, PrintScratch))
            {
                WarnOnce(ref _badSnapshotLogged, "Dropped a malformed footprint snapshot from the host.");
                return;
            }

            double now = Now;
            BloodFXDecalRegistry.ClearPools();
            int pools = 0;
            for (int i = 0; i < PoolScratch.Count; i++)
            {
                if (ReplayPool(PoolScratch[i], now))
                    pools++;
            }

            BloodFXFootprintRenderer.Clear();
            int prints = 0;
            for (int i = 0; i < PrintScratch.Count; i++)
            {
                BloodFXAgedFootprint print = PrintScratch[i];
                if (Show(print.Contact, print.AgeSeconds))
                    prints++;
            }

            BloodFXBootstrap.Trace(
                $"Footprints: join snapshot applied, pools {pools}/{PoolScratch.Count}, prints {prints}/{PrintScratch.Count}.");
            PoolScratch.Clear();
            PrintScratch.Clear();
        }

        /// <summary>
        /// Recreates one pool's visual and metadata from a snapshot record. 'Max Wall And Floor Blood' 0 places
        /// no pool at all, as for a death puddle here.
        /// </summary>
        private static bool ReplayPool(in BloodFXPoolRecord record, double now)
        {
            if (Mathf.Max(0, BloodFXBootstrap.WorldDecalCap?.Value ?? 48) == 0)
                return false;

            GameObject prefab = BloodFXAssets.PuddlePrefab;
            if (prefab == null)
                return false;

            Transform frame = null;
            if (record.Parent == BloodFXPoolParent.Ship)
            {
                StartOfRound round = StartOfRound.Instance;
                frame = round != null ? round.elevatorTransform : null;
                if (frame == null)
                    return false;
            }

            var local = new Vector3(record.X, record.Y, record.Z);
            Vector3 point = BloodFXRigidFrame.ToWorld(frame, local);
            Vector3 normal = frame != null ? frame.up : Vector3.up;
            GameObject visual = BloodFXDirector.PlacePoolDecal(
                prefab, frame, point, normal, BloodFXPoolRegistry.WidthFromRadius(record.Radius));
            BloodFXDecalRegistry.RegisterPool(visual, record.Parent, local, record.Radius, now - record.AgeSeconds);
            return true;
        }

        /// <summary>Shows one relayed or snapshot print; dropped when its parent cannot be resolved here.</summary>
        private static bool Show(in BloodFXFootprintContact contact, double ageSeconds)
        {
            if (!PrintsEnabled)
                return false;

            if (!TryResolveFrame(contact, out Transform frame))
            {
                if (BloodFXBootstrap.Verbose)
                {
                    BloodFXBootstrap.Trace(
                        $"Footprints: print #{contact.Serial} from slot {contact.Slot} dropped; parent {contact.Parent} "
                        + $"(NetworkObject {contact.NetworkObjectId}) is not here.");
                }

                return false;
            }

            var position = new Vector3(contact.PositionX, contact.PositionY, contact.PositionZ);
            var rotation = new Quaternion(contact.RotationX, contact.RotationY, contact.RotationZ, contact.RotationW);
            return BloodFXFootprintRenderer.Place(
                contact.Foot, frame, position, Normalize(rotation), contact.IntensityFraction, ageSeconds);
        }

        private static bool TryResolveFrame(in BloodFXFootprintContact contact, out Transform frame)
        {
            frame = null;
            switch (contact.Parent)
            {
                case BloodFXFootprintParent.World:
                    return true;

                case BloodFXFootprintParent.Ship:
                    StartOfRound round = StartOfRound.Instance;
                    frame = round != null ? round.elevatorTransform : null;
                    return frame != null;

                case BloodFXFootprintParent.NetworkObject:
                    NetworkManager network = NetworkManager.Singleton;
                    if (network == null || network.SpawnManager == null
                        || !network.SpawnManager.SpawnedObjects.TryGetValue(contact.NetworkObjectId, out NetworkObject networkObject)
                        || networkObject == null)
                    {
                        return false;
                    }

                    frame = FrameOf(networkObject);
                    return frame != null;

                default:
                    return false;
            }
        }

        private static Quaternion Normalize(Quaternion rotation)
        {
            float length = Mathf.Sqrt(
                rotation.x * rotation.x + rotation.y * rotation.y + rotation.z * rotation.z + rotation.w * rotation.w);
            return new Quaternion(rotation.x / length, rotation.y / length, rotation.z / length, rotation.w / length);
        }

        // ------------------------------------------------------------------ lifecycle

        /// <summary>Host: a joiner announced; send it the pools and the recent prints.</summary>
        private static void OnClientReady(ulong clientId, BloodFXCapabilities capabilities)
        {
            if ((capabilities & BloodFXCapabilities.Footprint) == 0)
                return;

            double now = Now;
            BloodFXDecalRegistry.PrunePools();
            PoolScratch.Clear();
            BloodFXDecalRegistry.Pools.CollectRecords(now, PoolScratch);

            PrintScratch.Clear();
            if (BloodFXNet.Policy.HostRelaysFootprints)
                Ring.Collect(now, BloodFXBootstrap.FootprintLifetimeSeconds?.Value ?? DefaultLifetimeSeconds, PrintScratch);

            if (PoolScratch.Count > 0 || PrintScratch.Count > 0)
            {
                if (_snapshotWriter == null)
                    _snapshotWriter = new BloodFXWireWriter(BloodFXWire.FootprintSnapshot.MaxPayloadBytes);

                BloodFXFootprintWire.WriteSnapshot(_snapshotWriter, PoolScratch, PrintScratch);
                bool sent = BloodFXNet.SendToClient(clientId, BloodFXWire.FootprintSnapshotName, _snapshotWriter);
                BloodFXBootstrap.Trace(
                    $"Footprints: join snapshot to client {clientId}: pools {PoolScratch.Count}, prints {PrintScratch.Count}, "
                    + $"{_snapshotWriter.Length} bytes, sent={sent}.");
            }

            PoolScratch.Clear();
            PrintScratch.Clear();
        }

        private static void OnClientLeft(ulong clientId)
        {
            Buckets.Remove(clientId);
        }

        /// <summary>
        /// Every machine, after the decal registry already cleared the pools: contamination, the
        /// host ring and rate limits, and every print go too.
        /// </summary>
        private static void OnRoundCleared()
        {
            Contamination.Clear();
            Gait.Reset();
            Feet.Reset();
            Ring.Clear();
            Buckets.Clear();
            BloodFXFootprintRenderer.Clear();
        }

        // ------------------------------------------------------------------ helpers

        private static bool IsLocalOwner(PlayerControllerB player)
        {
            StartOfRound round = StartOfRound.Instance;
            return player != null && round != null && player == round.localPlayerController && player.IsOwner;
        }

        private static void BindJumpState()
        {
            try
            {
                // Private in v81 (PCB:225); the owner's Jump_performed sets and clears it.
                _isJumping = AccessTools.FieldRefAccess<PlayerControllerB, bool>("isJumping");
            }
            catch (Exception e)
            {
                _isJumping = null;
                WarnOnce(ref _jumpUnboundLogged,
                    $"PlayerControllerB.isJumping is unreadable ({e.GetType().Name}); footprints judge jumps by "
                    + "grounded and falling state alone.");
            }
        }

        private static bool IsJumping(PlayerControllerB player)
        {
            return _isJumping != null && _isJumping(player);
        }

        private static void WarnOnce(ref bool logged, string message)
        {
            if (logged)
            {
                BloodFXBootstrap.Trace("Footprints: " + message);
                return;
            }

            logged = true;
            BloodFXBootstrap.Log?.LogWarning(LogPrefix + message);
        }

        /// <summary>
        /// The local owner's feet and the ray under them. One instance; the bones are found once per
        /// player object under the body rig root (<see cref="BloodFXBodyWounds.ResolveBodyRigRoot"/>),
        /// the root the body-wound rig uses. A rig without both feet is remembered as such and not
        /// searched again until the player object changes or the round clears.
        /// </summary>
        private sealed class OwnerFeet : IBloodFXFootSurface
        {
            private readonly List<Transform> _scratch = new List<Transform>(64);
            private PlayerControllerB _player;
            private Transform _left;
            private Transform _right;
            private bool _bindFailed;
            private bool _missingLogged;
            private RaycastHit _hit;

            /// <summary>The probe's last hit: where an accepted print goes.</summary>
            internal RaycastHit LastHit => _hit;

            /// <summary>Finds (or keeps) <paramref name="player"/>'s foot bones. False when it has none.</summary>
            internal bool Bind(PlayerControllerB player)
            {
                if (_player == player)
                {
                    if (_bindFailed)
                        return false;
                    if (_left != null && _right != null)
                        return true;
                }

                _player = player;
                _left = null;
                _right = null;
                _bindFailed = false;

                Transform root = BloodFXBodyWounds.ResolveBodyRigRoot(player);
                if (root != null)
                {
                    string leftName = BloodFXWoundBones.NameOf(BloodFXWoundBones.FootLeft);
                    string rightName = BloodFXWoundBones.NameOf(BloodFXWoundBones.FootRight);
                    root.GetComponentsInChildren(true, _scratch);
                    for (int i = 0; i < _scratch.Count && (_left == null || _right == null); i++)
                    {
                        Transform candidate = _scratch[i];
                        if (_left == null && candidate.name == leftName)
                            _left = candidate;
                        else if (_right == null && candidate.name == rightName)
                            _right = candidate;
                    }

                    _scratch.Clear();
                }

                if (_left != null && _right != null)
                    return true;

                _bindFailed = true;
                if (!_missingLogged)
                {
                    _missingLogged = true;
                    BloodFXBootstrap.Log?.LogWarning(
                        LogPrefix + $"No foot.L/foot.R bones under '{(root != null ? root.name : "<none>")}' "
                        + "(model replacement?); this player leaves no bloody footprints.");
                }

                return false;
            }

            /// <summary>Round clear: forget the bound player so the next step binds afresh.</summary>
            internal void Reset()
            {
                _player = null;
                _left = null;
                _right = null;
                _bindFailed = false;
            }

            public bool TryProbe(BloodFXFoot foot, out BloodFXFootHit result)
            {
                result = default;
                Transform bone = foot == BloodFXFoot.Left ? _left : _right;
                if (bone == null)
                    return false;

                Vector3 origin = bone.position + Vector3.up * FootRayLift;
                if (!Physics.Raycast(origin, Vector3.down, out _hit, FootRayLength, FloorMask, QueryTriggerInteraction.Ignore))
                    return false;

                Vector3 point = _hit.point;
                StartOfRound round = StartOfRound.Instance;
                Transform ship = round != null ? round.elevatorTransform : null;
                Vector3 shipLocal = ship != null ? BloodFXRigidFrame.ToLocal(ship, point) : Vector3.zero;

                result = new BloodFXFootHit(
                    _hit.normal.y,
                    IsActor(_hit.collider),
                    point.x,
                    point.y,
                    point.z,
                    ship != null,
                    shipLocal.x,
                    shipLocal.y,
                    shipLocal.z);
                return true;
            }

            /// <summary>Players, enemies and grabbable items move: a print on them would smear and travel.</summary>
            private static bool IsActor(Collider collider)
            {
                return collider == null
                    || collider.GetComponentInParent<PlayerControllerB>() != null
                    || collider.GetComponentInParent<EnemyAI>() != null
                    || collider.GetComponentInParent<GrabbableObject>() != null;
            }
        }
    }
}
