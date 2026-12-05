using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Host lifecycle of the grabbable heads (#1301, D1-B): one head per certified gib death,
    /// shown only to peers that can build it, counted as that player's insured body at round end,
    /// and gone when its player lives again, leaves, dies again, or the round ends. With
    /// 'Severed Head Can Be Picked Up' off at its spawn, a head carries the tag's no-pickup bit for
    /// its whole life: nobody can take it and it never counts.
    ///
    /// <para><b>Authority.</b> Only the host spawns, shows, despawns and counts heads. Clients
    /// render what NGO sends them; carrying a head runs entirely through vanilla's grab, drop and
    /// carry paths.</para>
    ///
    /// <para><b>Order at round end.</b> ShipHasLeft raises BloodFXNet.RoundCleared, which keeps every
    /// head (<see cref="BloodFXHeadBodyEvent.RoundCleared"/>): the tally
    /// (<c>StartOfRound.GetBodiesInShip</c>, StartOfRound.cs:3058, from unloadSceneForAllPlayers
    /// :3046) comes after it, and EndOfGame despawns the heads afterwards in
    /// <c>RoundManager.DespawnPropsAtEndOfRound</c> (:3243 → RoundManager.cs:1327).</para>
    ///
    /// <para><b>Late join.</b> A joiner's scene sync runs before its Hello, when the visibility
    /// check still refuses it, so it is not an observer of any head. Its Hello raises ClientReady,
    /// and every live head it cannot see yet is shown to it with <c>NetworkShow</c>.</para>
    /// </summary>
    internal static class BloodFXHeadBodyHost
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.HeadBody] ";

        // Trace already prefixes "[Y4NGZCompany.BloodFX] ".
        private const string TracePrefix = "HeadBody: ";

        // GrabbableObject.FallToGround's floor mask (GrabbableObject.cs:201): the surfaces a falling
        // head lands on, and so the ceilings it must start under.
        private const int FallMask = 268437760;
        private const float CeilingProbeStart = 0.2f;
        private const float CeilingClearance = 0.3f;
        private const float MinSpawnHeight = 0.3f;

        private static readonly BloodFXHeadBodyLedger<BloodFXHeadBody> Heads = new BloodFXHeadBodyLedger<BloodFXHeadBody>();
        private static readonly List<BloodFXHeadBody> Despawning = new List<BloodFXHeadBody>(8);
        private static readonly List<BloodFXHeadBodyState> States = new List<BloodFXHeadBodyState>(8);
        private static readonly HashSet<int> InsuredBodySlots = new HashSet<int>();
        private static readonly NetworkObject.VisibilityDelegate Visibility = clientId => BloodFXNet.IsHeadBodyVisibleTo(clientId, noPickup: false);
        private static readonly NetworkObject.VisibilityDelegate NoPickupVisibility = clientId => BloodFXNet.IsHeadBodyVisibleTo(clientId, noPickup: true);
        private static readonly Predicate<int> SlotIsDeadCheck = SlotIsDead;
        private static readonly Predicate<int> SlotHasInsuredBodyCheck = InsuredBodySlots.Contains;

        private static bool _installed;
        private static bool _untaggedWarned;
        private static bool _noVisualWarned;
        private static bool _hostUnableLogged;

        /// <summary>
        /// From the bootstrap after the gib network. The round, tally and session patches go in
        /// first; only if they hold does this machine register the prefab and announce
        /// <see cref="BloodFXCapabilities.HeadBody"/>, so a head never exists without the code that
        /// counts and removes it.
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            try
            {
                harmony.PatchAll(typeof(BloodFXHeadBodyPatches));
                harmony.PatchAll(typeof(BloodFXHeadBodyRegistrationPatches));
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Grabbable head patches failed (" + e.GetType().Name + ": " + e.Message
                    + "); gib deaths leave no head on this machine, and as host it spawns none.");
                return;
            }

            BloodFXNet.ClientReady += OnClientReady;
            BloodFXNet.RoundCleared += OnRoundCleared;
            BloodFXRuntimeDriver.AddTick(Tick);

            // A plugin loaded after GameNetworkManager.Start missed the postfix.
            if (NetworkManager.Singleton != null)
                BloodFXHeadBodyPrefab.EnsureRegistered(NetworkManager.Singleton);
        }

        // ------------------------------------------------------------------ spawn

        /// <summary>
        /// Host, from BloodFXGibNetwork.Publish for an accepted gib death of <paramref name="slot"/>
        /// (<paramref name="outcome"/> in world space).
        /// </summary>
        internal static void OnCertifiedDeath(int slot, in BloodFXGibOutcome outcome)
        {
            if (!BloodFXNet.IsHost)
                return;

            if (!BloodFXHeadBodyPrefab.IsRegistered || (BloodFXNet.LocalCapabilities & BloodFXHeadBodyRules.Required) != BloodFXHeadBodyRules.Required)
            {
                if (!_hostUnableLogged)
                {
                    _hostUnableLogged = true;
                    BloodFXBootstrap.Log?.LogInfo(
                        LogPrefix + "This host has no registered head prefab or no complete gib kit; gib deaths leave no "
                        + "recoverable head, and their bodies count as lost.");
                }

                return;
            }

            BloodFXPeerGap gap = BloodFXNet.HeadBodySpawnGap(out ulong clientId);
            if (gap != BloodFXPeerGap.None)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Gib death #{outcome.DeathId} (slot {slot}) leaves no head: client {clientId} "
                    + ExplainGap(gap) + ". That body counts as lost.");
                return;
            }

            PlayerControllerB player = PlayerAt(slot);
            StartOfRound round = StartOfRound.Instance;
            if (player == null || round == null)
                return;

            switch (Heads.Admit(slot, outcome.DeathId, out BloodFXHeadBody replaced))
            {
                case BloodFXHeadBodyAdmission.DuplicateDeath:
                    BloodFXBootstrap.Trace(TracePrefix + $"Gib death #{outcome.DeathId} already had its head.");
                    return;

                case BloodFXHeadBodyAdmission.Invalid:
                    return;

                case BloodFXHeadBodyAdmission.Replace:
                    Despawn(replaced, $"slot {slot} died again");
                    break;
            }

            BloodFXHeadBody head = Spawn(round, player, slot, outcome);
            if (head != null)
                Heads.Add(slot, outcome.DeathId, head);
        }

        private static BloodFXHeadBody Spawn(StartOfRound round, PlayerControllerB player, int slot, in BloodFXGibOutcome outcome)
        {
            Transform parent = outcome.InShip ? round.elevatorTransform : round.propsContainer;
            var feet = new Vector3(outcome.Position.X, outcome.Position.Y, outcome.Position.Z);
            Vector3 position = feet + Vector3.up * SpawnHeight(feet);
            Quaternion rotation = Quaternion.Euler(0f, outcome.Yaw, 0f);

            GameObject instance = UnityEngine.Object.Instantiate(BloodFXHeadBodyPrefab.Template, position, rotation, parent);
            BloodFXHeadBody head = instance.GetComponent<BloodFXHeadBody>();
            NetworkObject networkObject = instance.GetComponent<NetworkObject>();
            if (head == null || networkObject == null)
            {
                UnityEngine.Object.Destroy(instance);
                return null;
            }

            // The flags a vanilla drop at that spot sets (PlayerControllerB.SetItemInElevator,
            // PlayerControllerB.cs:3095-3102), without the scrap bookkeeping a no-value item skips.
            head.isInElevator = outcome.InShip;
            head.isInShipRoom = outcome.InShip && player.isInHangarShipRoom;
            head.isInFactory = player.isInsideFactory;

            GameObject[] variants = BloodFXAssets.GibHeadPrefabs;
            int variant = variants != null && variants.Length > 0
                ? (int)(outcome.Seed % (uint)Math.Min(variants.Length, byte.MaxValue + 1))
                : 0;
            bool noPickup = !BloodFXBootstrap.HeadCanBePickedUp.Value;
            head.SetHostTag(new BloodFXHeadBodyTag(
                slot,
                outcome.DeathId,
                variant,
                outcome.SuitId,
                BloodFXHeadBodyTag.PlacementOf(head.isInElevator, head.isInShipRoom, head.isInFactory),
                noPickup));

            networkObject.CheckObjectVisibility = noPickup ? NoPickupVisibility : Visibility;
            try
            {
                networkObject.Spawn(destroyWithScene: false);
            }
            catch (Exception e)
            {
                UnityEngine.Object.Destroy(instance);
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Spawning the head of gib death #{outcome.DeathId} failed ({e.GetType().Name}: {e.Message}).");
                return null;
            }

            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Gib death #{outcome.DeathId}: slot {slot}'s head lies "
                + (outcome.InShip ? "in the ship" : "where they died")
                + (noPickup
                    ? "; Severed Head Can Be Picked Up is off, so nobody can pick it up and that body counts as lost."
                    : "; carried into the ship before it leaves, it counts as a recovered body."));
            return head;
        }

        /// <summary>
        /// The head anchor above the feet (BloodFXGibLayout.HeadHeight), lowered under a ceiling the
        /// fall raycast would otherwise land the head on top of.
        /// </summary>
        private static float SpawnHeight(Vector3 feet)
        {
            float height = BloodFXGibLayout.HeadHeight;
            Vector3 origin = feet + Vector3.up * CeilingProbeStart;
            if (Physics.Raycast(origin, Vector3.up, out RaycastHit hit, height - CeilingProbeStart, FallMask, QueryTriggerInteraction.Ignore))
                height = Mathf.Clamp(CeilingProbeStart + hit.distance - CeilingClearance, MinSpawnHeight, height);

            return height;
        }

        // ------------------------------------------------------------------ late join

        private static void OnClientReady(ulong clientId, BloodFXCapabilities capabilities)
        {
            if (!BloodFXNet.IsHost || Heads.Count == 0)
                return;

            int shown = 0;
            for (int i = 0; i < Heads.Count; i++)
            {
                BloodFXHeadBody head = Heads.HeadAt(i);
                if (head == null)
                    continue;

                NetworkObject networkObject = head.NetworkObject;
                if (networkObject == null || !networkObject.IsSpawned
                    || !BloodFXHeadBodyRules.ShouldShowOnReady(
                        capabilities, BloodFXNet.FeaturesOf(clientId), head.NoPickup, networkObject.IsNetworkVisibleTo(clientId)))
                {
                    continue;
                }

                try
                {
                    networkObject.NetworkShow(clientId);
                    shown++;
                }
                catch (Exception e)
                {
                    BloodFXBootstrap.Trace(TracePrefix + $"Showing a head to client {clientId} failed: {e.GetType().Name}: {e.Message}");
                }
            }

            if (shown > 0)
                BloodFXBootstrap.Log?.LogInfo(LogPrefix + $"Showed client {clientId} {shown} head(s) already lying in the round.");
        }

        // ------------------------------------------------------------------ despawn paths

        /// <summary>Every peer, from the OnPlayerDC postfix; the host removes that player's head.</summary>
        internal static void OnSlotDisconnected(int slot)
        {
            if (!BloodFXNet.IsHost || Heads.Count == 0)
                return;

            Despawning.Clear();
            Heads.CollectSlot(slot, Despawning);
            DespawnCollected($"slot {slot} left");
        }

        /// <summary>
        /// Every machine, from BloodFXNet.RoundCleared. At ShipHasLeft that is before the tally, so
        /// the ledger keeps every head (<see cref="BloodFXHeadBodyEvent.RoundCleared"/>).
        /// </summary>
        private static void OnRoundCleared()
        {
            ApplyLifecycle(BloodFXHeadBodyEvent.RoundCleared, "the round was cleared");
        }

        /// <summary>Host, from the StartOfRound.ReviveDeadPlayers postfix.</summary>
        internal static void OnAllRevived()
        {
            ApplyLifecycle(BloodFXHeadBodyEvent.AllRevived, "every player was revived");
        }

        /// <summary>Host, from the RoundManager.DespawnPropsAtEndOfRound postfix, after the tally.</summary>
        internal static void OnRoundEnded()
        {
            ApplyLifecycle(BloodFXHeadBodyEvent.RoundEnded, "the round ended");
        }

        /// <summary>Every peer, from the GameNetworkManager.Disconnect prefix: NGO destroys the objects; forget them.</summary>
        internal static void OnSessionEnded()
        {
            Heads.Clear();
        }

        /// <summary>From the head itself when it despawns or is destroyed for any reason.</summary>
        internal static void Forget(BloodFXHeadBody head)
        {
            Heads.Forget(head);
        }

        private static void ApplyLifecycle(BloodFXHeadBodyEvent lifecycle, string reason)
        {
            if (!BloodFXNet.IsHost || Heads.Count == 0)
                return;

            Despawning.Clear();
            Heads.Apply(lifecycle, Despawning);
            DespawnCollected(reason);
        }

        private static void Tick()
        {
            if (Heads.Count == 0)
                return;

            // The session ended without the Disconnect hook (NGO shut down underneath).
            if (!BloodFXNet.IsHost)
            {
                Heads.Clear();
                return;
            }

            // Revives by other mods do not go through ReviveDeadPlayers.
            Despawning.Clear();
            Heads.CollectRevived(SlotIsDeadCheck, Despawning);
            DespawnCollected("its player is alive again");
        }

        private static void DespawnCollected(string reason)
        {
            for (int i = 0; i < Despawning.Count; i++)
                Despawn(Despawning[i], reason);

            Despawning.Clear();
        }

        /// <summary>
        /// Vanilla's server-side removal of a prop, RoundManager.DespawnPropsAtEndOfRound
        /// (RoundManager.cs:1382-1390): a held prop's holder first drops everything on every peer
        /// (DropAllHeldItemsAndSyncNonexact, PlayerControllerB.cs:7345-7349: DropAllHeldItems here,
        /// then DropAllHeldItemsNonexactRpc to every other peer, :7379-7398), then the server
        /// despawns. Vanilla has no host path that empties a single slot of a remote holder.
        /// </summary>
        private static void Despawn(BloodFXHeadBody head, string reason)
        {
            if (head == null)
                return;

            NetworkObject networkObject = head.NetworkObject;
            try
            {
                if (networkObject == null || !networkObject.IsSpawned)
                {
                    UnityEngine.Object.Destroy(head.gameObject);
                    return;
                }

                if (head.isHeld && head.playerHeldBy != null)
                    head.playerHeldBy.DropAllHeldItemsAndSyncNonexact();

                uint deathId = head.Tag.DeathId;
                networkObject.Despawn();
                BloodFXBootstrap.Trace(TracePrefix + $"Head of gib death #{deathId} removed: {reason}.");
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Removing a head ({reason}) failed: {e.GetType().Name}: {e.Message}");
            }
        }

        // ------------------------------------------------------------------ tally

        /// <summary>
        /// Host, from the StartOfRound.GetBodiesInShip postfix: the insured bodies the heads add.
        /// Once per round, so the DeadBodyInfo search is not on a frame path.
        /// </summary>
        internal static int CountInsuredHeads(StartOfRound round)
        {
            if (round == null || Heads.Count == 0)
                return 0;

            Transform elevator = round.elevatorTransform;
            Collider shipBounds = round.shipBounds;
            States.Clear();
            for (int i = 0; i < Heads.Count; i++)
            {
                BloodFXHeadBody head = Heads.HeadAt(i);
                if (head == null)
                    continue;

                PlayerControllerB holder = head.playerHeldBy;
                States.Add(new BloodFXHeadBodyState(
                    Heads.SlotAt(i),
                    elevator != null && head.transform.parent == elevator,
                    head.isInElevator,
                    shipBounds != null && shipBounds.bounds.Contains(head.transform.position),
                    head.isHeld,
                    holder != null && holder.isInElevator,
                    head.HeldByEnemy,
                    head.MovedByEnemy,
                    head.NoPickup));
            }

            InsuredBodySlots.Clear();
            DeadBodyInfo[] bodies = UnityEngine.Object.FindObjectsOfType<DeadBodyInfo>();
            for (int i = 0; i < bodies.Length; i++)
            {
                if (bodies[i] != null && bodies[i].isInShip)
                    InsuredBodySlots.Add(bodies[i].playerObjectId);
            }

            int added = BloodFXHeadBodyTally.CountAdded(States, SlotIsDeadCheck, SlotHasInsuredBodyCheck);
            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Round end: {added} of {States.Count} head(s) count as recovered bodies "
                + "(8% instead of 20% each).");
            return added;
        }

        // ------------------------------------------------------------------ helpers

        internal static void WarnUntagged(ulong networkObjectId)
        {
            if (_untaggedWarned)
                return;

            _untaggedWarned = true;
            BloodFXBootstrap.Log?.LogWarning(
                LogPrefix + $"Head {networkObjectId} arrived without a readable tag; it shows no head mesh.");
        }

        internal static void WarnNoVisual()
        {
            if (_noVisualWarned)
                return;

            _noVisualWarned = true;
            BloodFXBootstrap.Log?.LogWarning(LogPrefix + "This machine has no gib head prefab; heads show no mesh.");
        }

        /// <summary>A slot this machine cannot resolve counts as dead, so a head never goes on a lookup gap.</summary>
        private static bool SlotIsDead(int slot)
        {
            PlayerControllerB player = PlayerAt(slot);
            return player == null || player.isPlayerDead;
        }

        private static PlayerControllerB PlayerAt(int slot)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null || slot < 0 || slot >= round.allPlayerScripts.Length)
                return null;

            return round.allPlayerScripts[slot];
        }

        private static string ExplainGap(BloodFXPeerGap gap)
        {
            switch (gap)
            {
                case BloodFXPeerGap.Silent:
                    return "has not announced a compatible BloodVFX";
                case BloodFXPeerGap.ProtocolMismatch:
                    return "speaks another BloodVFX protocol";
                default:
                    return "cannot show grabbable heads";
            }
        }
    }
}
