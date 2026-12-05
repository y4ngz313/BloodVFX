using System;
using System.Collections.Generic;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;
using Y4NGZBloodFX;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The <c>BloodFX_HeadBody</c> network prefab (#1301): built in code on every peer and handed to
    /// NGO through a prefab instance handler.
    ///
    /// <para><b>Why a handler and not <c>AddNetworkPrefab</c>.</b> Lethal Company's NetworkManager
    /// runs with <c>ForceSamePrefabs</c> and <c>ConnectionApproval</c> on (read from the shipped
    /// InitSceneLaunchOptions NetworkManager). With ForceSamePrefabs every registered prefab hash
    /// goes into the NGO config hash (NetworkConfig.GetConfig, NetworkConfig.cs:142-147), and a
    /// client whose hash differs is disconnected at connection approval (ConnectionRequestMessage.cs:65-72).
    /// A registered prefab would therefore lock vanilla clients, BloodVFX 1.0.0 clients and clients
    /// with BloodFX disabled out of a BloodVFX host's lobby. A prefab handler is not part of that
    /// hash (NetworkPrefabHandler.AddHandler :30-38 has no listening or ForceSamePrefabs check),
    /// the host spawns the head without a prefab-list lookup (NetworkObject.SpawnInternal :531-549),
    /// and a receiving peer asks the handler first (NetworkSpawnManager.GetNetworkObjectToSpawn :318-320).
    /// Only peers that announced <see cref="BloodFXCapabilities.HeadBody"/> are ever shown a head.</para>
    ///
    /// <para><b>Flags.</b> The NetworkObject copies the vanilla item prefabs (read from the shipped
    /// sharedassets1 item prefabs): <c>AutoObjectParentSync</c> off, because vanilla reparents a
    /// dropped item locally on every peer (PlayerControllerB.cs:3051-3058, 7245-7252), which NGO
    /// would revert on clients with parent sync on (NetworkObject.OnTransformParentChanged :783-788).</para>
    /// </summary>
    internal static class BloodFXHeadBodyPrefab
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.HeadBody] ";
        private const string ItemName = "Head";
        private const string PhysicsPropTag = "PhysicsProp";
        private const int PropsLayerFallback = 6;

        // Not a vanilla itemId: vanilla compares itemId against fixed values (14 key, 13 jetpack,
        // 1531, 123984, 819501), and none may match a head.
        private const int ItemId = 1301001;

        // About 8 lb in vanilla's carry weight (pounds = (weight - 1) * 105).
        private const float CarryWeight = 1.08f;

        // The fallback pickup box and resting offset, centred on the root. A head that builds its
        // visual replaces both with values fitted to its mesh (BloodFXHeadBody.BuildVisual,
        // BloodFXHeadBodyFit); verticalOffset rests the root that far above the floor hit
        // (FallToGround, GrabbableObject.cs:203).
        private static readonly Vector3 PickupSize = new Vector3(0.5f, 0.45f, 0.5f);
        private const float VerticalOffset = 0.2f;

        // One-handed vanilla items to borrow the inventory icon, hold pose and sounds from, best first.
        private static readonly string[] PresentationDonors = { "Mug", "Rubber Ducky", "Toy cube", "Whoopie cushion" };

        internal static readonly uint Hash = BloodFXHeadBodyRules.StableHash(BloodFXPlugin.PluginGuid, BloodFXHeadBodyRules.PrefabName);

        private static readonly BloodFXHeadBodyRegistrationLatch Latch = new BloodFXHeadBodyRegistrationLatch();
        private static readonly InstanceHandler Handler = new InstanceHandler();

        private static GameObject _holder;
        private static GameObject _template;
        private static Item _item;
        private static bool _buildFailed;
        private static bool _presentationBorrowed;

        internal static GameObject Template => _template;

        internal static Item ItemProperties => _item;

        /// <summary>The handler is on the live NetworkManager, so this peer can build heads it is shown.</summary>
        internal static bool IsRegistered => Latch.IsRegisteredOn(NetworkManager.Singleton);

        /// <summary>
        /// From the <c>GameNetworkManager.Start</c> postfix on every peer, before any session: builds
        /// the template once and registers the handler once per NetworkManager instance.
        /// </summary>
        internal static void EnsureRegistered(NetworkManager manager)
        {
            if (!Latch.ShouldRegister(manager) || !EnsureTemplate())
                return;

            try
            {
                if (!manager.PrefabHandler.AddHandler(Hash, Handler))
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        LogPrefix + $"Another prefab handler already owns hash 0x{Hash:X8}; gib deaths leave no grabbable head on this machine.");
                    return;
                }

                Latch.MarkRegistered(manager);
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Registered {BloodFXHeadBodyRules.PrefabName} (hash 0x{Hash:X8}) through NGO's prefab handler; "
                    + "it stays out of the prefab list, so players without BloodVFX can still join.");
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Registering {BloodFXHeadBodyRules.PrefabName} failed ({e.GetType().Name}: {e.Message}); "
                    + "gib deaths leave no grabbable head on this machine.");
            }
        }

        /// <summary>
        /// Per peer, from the first head's Start once a lobby exists: the inventory icon, hold pose and
        /// grab/drop sounds of a one-handed vanilla item from <c>StartOfRound.allItemsList</c>. The
        /// head works without them; it just has no icon or sound.
        /// </summary>
        internal static void BorrowVanillaPresentation()
        {
            if (_presentationBorrowed || _item == null)
                return;

            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allItemsList == null || round.allItemsList.itemsList == null)
                return;

            _presentationBorrowed = true;
            Item donor = FindDonor(round.allItemsList.itemsList);
            if (donor == null)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + "No one-handed vanilla item to borrow an inventory icon and sounds from; heads have none.");
                return;
            }

            _item.itemIcon = donor.itemIcon;
            _item.grabSFX = donor.grabSFX;
            _item.dropSFX = donor.dropSFX;
            _item.pocketSFX = donor.pocketSFX;
            _item.throwSFX = donor.throwSFX;
            _item.grabAnim = donor.grabAnim;
            _item.grabAnimationTime = donor.grabAnimationTime;
            _item.positionOffset = donor.positionOffset;
            _item.rotationOffset = donor.rotationOffset;
            BloodFXBootstrap.Trace("HeadBody: icon, hold pose and sounds borrowed from '" + donor.itemName + "'.");
        }

        private static Item FindDonor(List<Item> items)
        {
            for (int p = 0; p < PresentationDonors.Length; p++)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    Item item = items[i];
                    if (item != null && !item.twoHanded && string.Equals(item.itemName, PresentationDonors[p], StringComparison.OrdinalIgnoreCase))
                        return item;
                }
            }

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item != null && item.isScrap && !item.twoHanded && item.grabSFX != null && item.itemIcon != null)
                    return item;
            }

            return null;
        }

        private static bool EnsureTemplate()
        {
            if (_template != null)
                return true;
            if (_buildFailed)
                return false;

            try
            {
                // The root stays ACTIVE under an inactive holder (the SpareBattery/FuelLoot pattern):
                // a clone is active at once, while the template itself never wakes.
                _holder = new GameObject("Y4NGZCompany_BloodFXHeadBodyTemplate");
                _holder.SetActive(false);
                UnityEngine.Object.DontDestroyOnLoad(_holder);
                _holder.hideFlags = HideFlags.HideAndDontSave;

                GameObject root = new GameObject(BloodFXHeadBodyRules.PrefabName);
                root.transform.SetParent(_holder.transform, false);
                root.SetActive(true);
                root.layer = ResolvePropsLayer();
                root.tag = PhysicsPropTag;

                NetworkObject networkObject = root.AddComponent<NetworkObject>();
                networkObject.SynchronizeTransform = true;
                networkObject.ActiveSceneSynchronization = false;
                networkObject.SceneMigrationSynchronization = true;
                networkObject.SpawnWithObservers = true;
                networkObject.DontDestroyWithOwner = true;
                networkObject.AutoObjectParentSync = false;
                AssignHash(networkObject, Hash);

                BoxCollider pickup = root.AddComponent<BoxCollider>();
                pickup.isTrigger = false;
                pickup.center = Vector3.zero;
                pickup.size = PickupSize;

                // A child, not on the root: the scanner needs its collider on the scan layer, and
                // the root stays the pickup box on the props layer.
                BuildScanNode(root.transform);

                AudioSource audio = root.AddComponent<AudioSource>();
                audio.playOnAwake = false;
                audio.spatialBlend = 1f;
                audio.rolloffMode = AudioRolloffMode.Linear;
                audio.minDistance = 2f;
                audio.maxDistance = 22f;

                _item = BuildItem();
                BloodFXHeadBody head = root.AddComponent<BloodFXHeadBody>();
                head.itemProperties = _item;
                head.grabbable = true;
                // Hoarder bugs may take and carry it like a body (GrabbableObject.Start lists it,
                // GrabbableObject.cs:161-163); the head turns this off while a player or an enemy
                // holds it and lets every bug go before it is removed (BloodFXHeadBody.SyncCarry,
                // DetachFromEnemies).
                head.grabbableToEnemies = true;
                head.isInFactory = true;
                head.scrapValue = 0;
                head.insertedBattery = new Battery(isEmpty: false, chargeNumber: 1f);

                _template = root;
                return true;
            }
            catch (Exception e)
            {
                _buildFailed = true;
                if (_holder != null)
                    UnityEngine.Object.Destroy(_holder);
                _holder = null;
                _template = null;
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Building {BloodFXHeadBodyRules.PrefabName} failed ({e.GetType().Name}: {e.Message}); "
                    + "gib deaths leave no grabbable head on this machine.");
                return false;
            }
        }

        private static Item BuildItem()
        {
            Item item = ScriptableObject.CreateInstance<Item>();
            item.name = "BloodFX_HeadBodyItem";
            item.hideFlags = HideFlags.HideAndDontSave;
            item.itemId = ItemId;
            item.itemName = ItemName;
            item.twoHanded = false;
            item.twoHandedAnimation = false;
            item.weight = CarryWeight;
            item.itemSpawnsOnGround = true;

            // No scrap (D1-B), no save entry: SaveItemsInShip skips an Item outside allItemsList
            // (GameNetworkManager.cs:1081), and the joiner's unlockable sync lists only scrap and
            // saveItemVariable items.
            item.isScrap = false;
            item.saveItemVariable = false;
            item.creditsWorth = 0;
            item.requiresBattery = false;

            // Grab, use, discard and interact do nothing on a head, so they send nothing. (Base RPC
            // dispatch does reach this unwoven subclass; see BloodFXHeadBody.)
            item.syncGrabFunction = false;
            item.syncUseFunction = false;
            item.syncDiscardFunction = false;
            item.syncInteractLRFunction = false;

            item.canBeInspected = false;
            item.toolTips = Array.Empty<string>();
            item.meshVariants = Array.Empty<Mesh>();
            item.materialVariants = Array.Empty<Material>();
            item.clinkAudios = Array.Empty<AudioClip>();
            item.verticalOffset = VerticalOffset;

            // Upright on the floor, facing where FallWithCurve turns it.
            item.restingRotation = Vector3.zero;
            return item;
        }

        /// <summary>
        /// The vanilla body's scan node, copied (<see cref="BloodFXHeadBodyScan"/>): an active,
        /// untagged child on the ScanNode layer with a solid unit BoxCollider and ScanNodeProperties.
        /// It is in the template, so every clone has it before GrabbableObject.Start lists the prop
        /// colliders, and EnablePhysics hides it while the head is carried like any vanilla item's.
        /// <see cref="BloodFXHeadBodyScanNode"/> names the dead player once the head's tag is known.
        /// </summary>
        private static void BuildScanNode(Transform root)
        {
            GameObject node = new GameObject(BloodFXHeadBodyScan.ChildName);
            node.transform.SetParent(root, false);
            node.transform.localPosition = Vector3.zero;
            node.transform.localRotation = Quaternion.identity;
            node.transform.localScale = Vector3.one * BloodFXHeadBodyScan.NodeScale;
            node.SetActive(true);
            node.tag = BloodFXHeadBodyScan.ChildTag;
            node.layer = BloodFXHeadBodyScan.ResolveLayer(LayerMask.NameToLayer(BloodFXHeadBodyScan.LayerName));
            if (!BloodFXHeadBodyScan.HudScanHits(node.layer))
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"The ScanNode layer resolved to {node.layer}, which the scanner does not cast against; heads will not show on the scanner.");
            }

            BoxCollider collider = node.AddComponent<BoxCollider>();
            collider.isTrigger = false;
            collider.center = Vector3.zero;
            collider.size = Vector3.one;

            ScanNodeProperties properties = node.AddComponent<ScanNodeProperties>();
            properties.headerText = BloodFXHeadBodyScan.UnnamedHeader;
            properties.subText = BloodFXHeadBodyScan.SubText;
            properties.nodeType = BloodFXHeadBodyScan.NodeType;
            properties.minRange = BloodFXHeadBodyScan.MinRange;
            properties.maxRange = BloodFXHeadBodyScan.MaxRange;
            properties.requiresLineOfSight = BloodFXHeadBodyScan.RequiresLineOfSight;
            properties.scrapValue = 0;
            properties.creatureScanID = BloodFXHeadBodyScan.CreatureScanId;

            node.AddComponent<BloodFXHeadBodyScanNode>();
        }

        /// <summary><c>NetworkObject.GlobalObjectIdHash</c> is an internal serialized field (NetworkObject.cs:195).</summary>
        private static void AssignHash(NetworkObject networkObject, uint hash)
        {
            const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type type = typeof(NetworkObject);
            PropertyInfo property = type.GetProperty("GlobalObjectIdHash", Flags);
            if (property != null && property.CanWrite)
            {
                property.SetValue(networkObject, hash);
                return;
            }

            FieldInfo field = type.GetField("GlobalObjectIdHash", Flags);
            if (field == null)
                throw new MissingFieldException(nameof(NetworkObject), "GlobalObjectIdHash");

            field.SetValue(networkObject, hash);
        }

        private static int ResolvePropsLayer()
        {
            int layer = LayerMask.NameToLayer("Props");
            return layer >= 0 ? layer : PropsLayerFallback;
        }

        /// <summary>
        /// Every peer builds heads it is shown from the same template. NGO calls Destroy for each
        /// despawn and at shutdown (NetworkSpawnManager.cs:615-618, 653-655, 765-768).
        /// </summary>
        private sealed class InstanceHandler : INetworkPrefabInstanceHandler
        {
            public NetworkObject Instantiate(ulong ownerClientId, Vector3 position, Quaternion rotation)
            {
                if (_template == null)
                    return null;

                GameObject instance = UnityEngine.Object.Instantiate(_template, position, rotation);
                return instance.GetComponent<NetworkObject>();
            }

            public void Destroy(NetworkObject networkObject)
            {
                if (networkObject != null)
                    UnityEngine.Object.Destroy(networkObject.gameObject);
            }
        }
    }
}
