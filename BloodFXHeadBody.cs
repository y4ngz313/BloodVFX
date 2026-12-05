using System;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The grabbable head a gib death leaves (#1301, decision D1-B): a plain vanilla grabbable that
    /// the host counts as its player's insured body at round end (<see cref="BloodFXHeadBodyTally"/>),
    /// unless its tag says nobody may pick it up (<see cref="BloodFXHeadBodyTag.NoPickup"/>): then it
    /// can be neither picked up nor scanned and never counts.
    /// It is no scrap, saves nothing and carries no <c>DeadBodyInfo</c>.
    ///
    /// <para><b>No RPCs of its own.</b> The assembly is not netcode-patched, and this type needs no
    /// weaving: NGO keys its RPC table on the runtime type and fills it through the virtual
    /// <c>__initializeRpcs</c> (NetworkBehaviour.InitializeVariables, NetworkBehaviour.cs:565-576),
    /// which GrabbableObject's woven override answers by registering its own fifteen handlers under
    /// <c>GetType()</c> (GrabbableObject.cs:1179-1196, NetworkBehaviour.__registerRpc :555-558);
    /// dispatch looks the handler up by the same runtime type (RpcMessageHelpers.cs:35, 57). Every
    /// base RPC therefore reaches this subclass.</para>
    ///
    /// <para><b>Tag.</b> Slot, deathId, head variant, suit, placement and the no-pickup bit travel in
    /// this behaviour's synchronisation data (<see cref="OnSynchronize"/>), which NGO writes into
    /// every spawn message it builds for the object (NetworkObject.GetMessageSceneObject,
    /// NetworkObject.cs:1149 → SceneObject.Serialize :160 → NetworkBehaviour.Synchronize :837-878):
    /// the spawn itself, a later
    /// <c>NetworkShow</c> (NetworkSpawnManager.HandleNetworkObjectShow :798-823) and a joiner's scene
    /// sync (SceneEventData :296). A receiving peer reads it before <see cref="OnNetworkSpawn"/>
    /// (NetworkObject.AddSceneObject :1228-1231).</para>
    /// </summary>
    internal sealed class BloodFXHeadBody : GrabbableObject
    {
        // FastBufferReader.ReadBytesSafe takes its destination by ref, so these cannot be readonly.
        private static byte[] _syncBuffer = new byte[BloodFXHeadBodyTag.PayloadBytes];
        private static readonly BloodFXWireWriter SyncWriter = new BloodFXWireWriter(BloodFXHeadBodyTag.PayloadBytes);

        private static readonly BloodFXHeadBodyBugAccess<GrabbableObject, HoarderBugAI, HoarderBugItem> BugAccess =
            new BloodFXHeadBodyBugAccess<GrabbableObject, HoarderBugAI, HoarderBugItem>(
                bug => bug.heldItem,
                bug => bug.heldItem = null,
                bug => bug.targetItem,
                bug => bug.targetItem = null,
                entry => entry.itemGrabbableObject);

        private static readonly Func<Collider, bool> ColliderAlive = collider => collider != null;
        private static readonly Func<Collider, Transform, bool> ColliderUnder = (collider, visual) => collider.transform.IsChildOf(visual);

        private BloodFXHeadBodyTag _tag;
        private bool _hasTag;
        private bool _visualBuilt;
        private Transform _visual;
        private bool _carried;
        private bool _detached;

        internal BloodFXHeadBodyTag Tag => _tag;

        /// <summary>The tag was set (host) or synced (peer) and is valid; <see cref="Tag"/> is meaningless otherwise.</summary>
        internal bool HasTag => _hasTag;

        /// <summary>The tag says nobody may pick this head up (<see cref="BloodFXHeadBodyTag.NoPickup"/>).</summary>
        internal bool NoPickup => _hasTag && _tag.NoPickup;

        /// <summary>
        /// This peer's copy: an enemy (a hoarder bug) holds the head, from its
        /// <see cref="GrabItemFromEnemy"/> to its <see cref="DiscardItemFromEnemy"/>. Stays set when
        /// the bug is despawned holding it; vanilla does not drop an item for a despawned bug.
        /// </summary>
        internal bool HeldByEnemy { get; private set; }

        /// <summary>
        /// This peer's copy: an enemy carried the head since a player last held it, so its elevator
        /// flags and ship parent are stale unless the drop landed aboard
        /// (<see cref="RideShipIfDroppedAboard"/>; <see cref="BloodFXHeadBodyState.MovedByEnemy"/>).
        /// Cleared once a player holds it: the player's drop sets them again.
        /// </summary>
        internal bool MovedByEnemy { get; private set; }

        /// <summary>Host, before <c>Spawn</c>: what every peer will be told about this head.</summary>
        internal void SetHostTag(in BloodFXHeadBodyTag tag)
        {
            _tag = tag;
            _hasTag = tag.IsValid;
        }

        public override void Start()
        {
            // Both are serialised on the template, so a clone carries them; the guards keep
            // GrabbableObject.Start (GrabbableObject.cs:110-175) and DiscardItemOnClient, which read
            // them unconditionally, safe if a future template change ever drops one.
            if (itemProperties == null)
                itemProperties = BloodFXHeadBodyPrefab.ItemProperties;
            if (insertedBattery == null)
                insertedBattery = new Battery(isEmpty: false, chargeNumber: 1f);

            BloodFXHeadBodyPrefab.BorrowVanillaPresentation();
            base.Start();

            // The visual's kit collider is disabled and only Destroy-pending (StripPhysics), so
            // base.Start may have listed it; EnablePhysics must never touch it.
            Transform visual = _visual != null ? _visual : null;
            propColliders = BloodFXHeadBodyColliders.KeepOwn(propColliders, visual, ColliderAlive, ColliderUnder);
            EnsureMixerGroup();

            // base.Start lists every non-scrap item as a candidate (GrabbableObject.cs:161-163), and a
            // hoarder bug or a Maneater baby goes for any listed item whatever grabbableToEnemies says
            // (HoarderBugAI.cs:272-279, 361; CaveDwellerAI.cs:664).
            if (NoPickup)
                HoarderBugAI.grabbableObjectsInMap.Remove(gameObject);
        }

        public override void PocketItem()
        {
            EnsureMixerGroup();
            base.PocketItem();
        }

        public override void PlayDropSFX()
        {
            EnsureMixerGroup();
            base.PlayDropSFX();
        }

        public override void Update()
        {
            base.Update();
            SyncCarry();
        }

        /// <summary>
        /// Every peer: HoarderBugAI.GrabItem calls this on the owner and, through GrabItemClientRpc,
        /// on every other peer (HoarderBugAI.cs:887, 942). The bug sets neither <c>isHeld</c> nor
        /// <c>isHeldByEnemy</c>, so the head keeps its own record.
        /// </summary>
        public override void GrabItemFromEnemy(EnemyAI enemy)
        {
            base.GrabItemFromEnemy(enemy);
            HeldByEnemy = true;
            MovedByEnemy = true;
            SyncCarry();
        }

        /// <summary>
        /// Every peer, from HoarderBugAI.DropItem (HoarderBugAI.cs:916), KillEnemy's drop included.
        /// The bug has just put the head under <c>propsContainer</c> with its fall in that space
        /// (:909-915), from the same <c>targetFloorPosition</c> on every peer, and never touches the
        /// elevator flags. A drop aboard then rides the ship (<see cref="RideShipIfDroppedAboard"/>).
        /// </summary>
        public override void DiscardItemFromEnemy()
        {
            base.DiscardItemFromEnemy();
            HeldByEnemy = false;
            SyncCarry();
            RideShipIfDroppedAboard();
        }

        /// <summary>
        /// A head a bug drops inside <c>shipBounds</c> rides the ship like a vanilla body, which its
        /// next LateUpdate re-parents to <c>elevatorTransform</c> inside those bounds
        /// (DeadBodyInfo.cs:370-374), and like a player's drop aboard: parent
        /// <c>elevatorTransform</c>, fall re-based into its space, <c>isInElevator</c> set and
        /// <c>isInShipRoom</c> from the inner room (PlayerControllerB.cs:2876-2883, 3051-3067,
        /// SetItemInElevator :3095-3133; a non-player drop tests the drop point against
        /// <c>shipInnerRoomBounds</c>, SoccerBallProp.cs:97-106). SetItemInElevator's scrap
        /// bookkeeping is left out; its <c>currentShipItemCount</c> step is kept, so the step back
        /// when a player later carries the head out (SetAllItemsInElevator) stays balanced. Outside
        /// the bounds nothing changes.
        /// </summary>
        private void RideShipIfDroppedAboard()
        {
            try
            {
                StartOfRound round = StartOfRound.Instance;
                if (round == null || round.shipBounds == null || round.elevatorTransform == null)
                    return;

                Transform dropParent = transform.parent;
                Vector3 target = dropParent != null ? dropParent.TransformPoint(targetFloorPosition) : targetFloorPosition;
                if (!round.shipBounds.bounds.Contains(target))
                    return;

                Transform ship = round.elevatorTransform;
                transform.SetParent(ship, worldPositionStays: true);
                startFallingPosition = ship.InverseTransformPoint(transform.position);
                targetFloorPosition = ship.InverseTransformPoint(target);

                isInElevator = true;
                bool inShipRoom = round.shipInnerRoomBounds != null && round.shipInnerRoomBounds.bounds.Contains(target);
                if (isInShipRoom != inShipRoom)
                {
                    isInShipRoom = inShipRoom;
                    round.currentShipItemCount += inShipRoom ? 1 : -1;
                }
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    "[Y4NGZCompany.BloodFX.HeadBody] Putting a head a hoarder bug dropped aboard on the ship failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// The vanilla body's toggle (RagdollGrabbableObject.Update, RagdollGrabbableObject.cs:170-213):
        /// out of the hoarder bugs' reach while a player or an enemy holds the head, back once it
        /// lies free, never again once it is being removed. It flips only when the hold changes, so
        /// a vanilla <c>DestroyObjectInHand</c> that turned it off is not undone.
        /// </summary>
        private void SyncCarry()
        {
            if (isHeld)
                MovedByEnemy = false;

            bool carried = isHeld || HeldByEnemy;
            if (carried == _carried)
                return;

            _carried = carried;
            grabbableToEnemies = !carried && !_detached && !deactivated && !NoPickup;
        }

        /// <summary>
        /// The root AudioSource plays the pocket and drop sounds (GrabbableObject.cs:416, 674-675).
        /// A runtime-built source has no mixer group, so it takes the world-SFX group the gib
        /// sounds use; until one is reachable it stays unrouted and is tried again on the next sound.
        /// </summary>
        private void EnsureMixerGroup()
        {
            AudioSource audio = GetComponent<AudioSource>();
            if (audio != null && audio.outputAudioMixerGroup == null)
                audio.outputAudioMixerGroup = BloodFXGibAudio.ResolveMixerGroup();
        }

        // Public only because the compile-time Unity.Netcode.Runtime is publicized; the runtime
        // member is protected, and the CLR accepts the wider override.
        public override void OnSynchronize<T>(ref BufferSerializer<T> serializer)
        {
            if (serializer.IsWriter)
            {
                // Nothing written: NGO drops this behaviour's block (NetworkBehaviour.cs:867-871).
                if (!_hasTag || !_tag.WithPlacement(CurrentPlacement()).Write(SyncWriter))
                    return;

                FastBufferWriter writer = serializer.GetFastBufferWriter();
                writer.WriteByteSafe((byte)SyncWriter.Length);
                writer.WriteBytesSafe(SyncWriter.Buffer, SyncWriter.Length);
                return;
            }

            FastBufferReader reader = serializer.GetFastBufferReader();
            reader.ReadByteSafe(out byte length);
            if (length == 0 || length > _syncBuffer.Length)
            {
                // NGO catches this and skips the block by its size prefix (NetworkBehaviour.cs:883-914).
                throw new InvalidOperationException($"head tag of {length} bytes (expected {BloodFXHeadBodyTag.PayloadBytes})");
            }

            reader.ReadBytesSafe(ref _syncBuffer, length);
            _hasTag = BloodFXHeadBodyTag.TryRead(_syncBuffer, length, out _tag);
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            if (!_hasTag)
            {
                BloodFXHeadBodyHost.WarnUntagged(NetworkObjectId);
                return;
            }

            // Before Start, which measures the fall from the parent (GrabbableObject.cs:133-139).
            if (!IsServer)
                ApplySyncedPlacement();

            BuildVisual();
            if (_tag.NoPickup)
                BarPickup();
        }

        /// <summary>
        /// Every peer, before Start: the head stays where it lies for everyone. Vanilla's interact
        /// ray shows "Grab : [E]" and starts a grab only on a hit collider tagged <c>PhysicsProp</c>
        /// (PlayerControllerB.SetHoverTipAndCurrentInteractTrigger, PlayerControllerB.cs:7798-7883;
        /// BeginGrabObject :2350), whatever <c>grabbable</c> says. The root's pickup box is the
        /// head's only such collider, so it goes off and the ray passes through to what lies
        /// behind; only a drop turns prop colliders back on (GrabbableObject.EnablePhysics), and
        /// this head is never held. <c>grabbable</c> off covers every other grab path, and off for
        /// enemies a new hoarder bug's candidate refresh skips it
        /// (HoarderBugAI.RefreshGrabbableObjectsInMapList, HoarderBugAI.cs:121-131). The scan child
        /// goes inactive, which no collider toggle undoes.
        /// </summary>
        private void BarPickup()
        {
            grabbable = false;
            grabbableToEnemies = false;
            BoxCollider pickup = GetComponent<BoxCollider>();
            if (pickup != null)
                pickup.enabled = false;

            Transform scanNode = transform.Find(BloodFXHeadBodyScan.ChildName);
            if (scanNode != null)
                scanNode.gameObject.SetActive(false);
        }

        public override void OnNetworkDespawn()
        {
            DetachFromEnemies();
            BloodFXHeadBodyHost.Forget(this);
            base.OnNetworkDespawn();
        }

        public override void OnDestroy()
        {
            DetachFromEnemies();
            BloodFXHeadBodyHost.Forget(this);
            base.OnDestroy();
        }

        /// <summary>
        /// This peer's hoarder bugs let go of the head before it is destroyed
        /// (<see cref="BloodFXHeadBodyEnemies.Detach"/>). NGO runs OnNetworkDespawn on every peer
        /// before it destroys the object or hands it to the prefab handler (NetworkSpawnManager.cs:723
        /// before 766-771), whoever despawned it: the host's own removals, a vanilla despawn such as
        /// the Maneater baby eating it (CaveDwellerAI.cs:914), or a bug owned by a client. OnDestroy
        /// runs it again for a grab that raced the despawn within the frame and for a head destroyed
        /// without one.
        ///
        /// <para>Every bug in the scene, not <c>RoundManager.SpawnedEnemies</c>: the host lists only
        /// what its own spawn paths made (RoundManager.cs:2025, 2596-2622) and a client lists a bug
        /// only from its Start (EnemyAI.cs:319-322). A removal is rare, so the search is not on a
        /// frame path.</para>
        /// </summary>
        private void DetachFromEnemies()
        {
            _detached = true;
            grabbableToEnemies = false;
            try
            {
                BloodFXHeadBodyDetachment cleared = BloodFXHeadBodyEnemies.Detach<GrabbableObject, HoarderBugAI, HoarderBugItem, GameObject>(
                    this,
                    gameObject,
                    UnityEngine.Object.FindObjectsOfType<HoarderBugAI>(),
                    BugAccess,
                    HoarderBugAI.HoarderBugItems,
                    HoarderBugAI.grabbableObjectsInMap);
                if (cleared.TouchedBugs)
                {
                    BloodFXBootstrap.Trace(
                        $"HeadBody: hoarder bugs let go of the head of gib death #{_tag.DeathId}: {cleared.HeldCleared} held, "
                        + $"{cleared.TargetsCleared} targeted, {cleared.NestEntriesRemoved} nest entries, "
                        + $"{cleared.CandidatesRemoved} candidate entries.");
                }
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    "[Y4NGZCompany.BloodFX.HeadBody] Letting hoarder bugs go of a head failed: " + e.GetType().Name + ": " + e.Message);
            }
        }

        private BloodFXHeadBodyPlacement CurrentPlacement()
        {
            return BloodFXHeadBodyTag.PlacementOf(isInElevator, isInShipRoom, isInFactory);
        }

        /// <summary>
        /// The prefab keeps <c>AutoObjectParentSync</c> off like every vanilla item, so NGO places a
        /// client's copy at the host's world pose with no parent (NetworkSpawnManager.cs:401-407,
        /// NetworkObject.ApplyNetworkParenting :865-870). The parent and flags a vanilla drop would
        /// give it (PlayerControllerB.SetObjectAsNoLongerHeld, PlayerControllerB.cs:3051-3059) come
        /// from the tag; under elevatorTransform it also rides the ship like the host's copy.
        /// </summary>
        private void ApplySyncedPlacement()
        {
            isInElevator = _tag.InElevator;
            isInShipRoom = _tag.InShipRoom;
            isInFactory = _tag.InFactory;

            StartOfRound round = StartOfRound.Instance;
            if (round == null)
                return;

            Transform parent = _tag.InElevator ? round.elevatorTransform : round.propsContainer;
            if (parent != null)
                transform.SetParent(parent, worldPositionStays: true);
        }

        /// <summary>
        /// The <c>gib_head</c> prefab as a child, without its collider: GrabbableObject.Start collects
        /// every child collider as a prop collider (GrabbableObject.cs:112) and EnablePhysics turns
        /// them all back on (:220-229), so the visual adds none: the pickup box on the root and the
        /// template's ScanNode child (<see cref="BloodFXHeadBodyScan"/>) are the only ones
        /// (<see cref="StripPhysics"/>, and <see cref="Start"/> drops the visual's collider from the
        /// snapshot). Material slot 0 takes the victim's suit; every other authored slot stays (the
        /// BloodFXGibPieces dressing rule). The mesh is centred on the root and the root's pickup box
        /// and resting height are fitted to it (<see cref="BloodFXHeadBodyFit"/>), before Start
        /// collects the box. Without a visual the template's fixed box and offset stay.
        /// </summary>
        private void BuildVisual()
        {
            if (_visualBuilt)
                return;

            _visualBuilt = true;
            GameObject[] heads = BloodFXAssets.GibHeadPrefabs;
            int index = BloodFXHeadBodyTag.ResolveVariant(_tag.Variant, heads != null ? heads.Length : 0);
            if (index < 0 || heads[index] == null)
            {
                BloodFXHeadBodyHost.WarnNoVisual();
                return;
            }

            // The round-start prewarm's instance when it holds this variant (#1301 G4), else a fresh clone.
            GameObject visual = TakeWarmVisual(heads[index], transform);
            if (visual == null)
                visual = UnityEngine.Object.Instantiate(heads[index], transform, false);
            visual.name = "HeadVisual";
            _visual = visual.transform;
            StripPhysics(visual);
            SetLayer(visual.transform, gameObject.layer);

            // The same renderer the pieces dress (BloodFXGibPieces.Create, GetComponentInChildren<MeshRenderer>(true)).
            MeshRenderer renderer = visual.GetComponentInChildren<MeshRenderer>(true);
            if (renderer == null)
                return;

            Dress(renderer, BloodFXGibPieces.ResolveSuit(_tag.SuitId));
            mainObjectRenderer = renderer;

            // The gib contract guarantees a mesh beside the renderer (BloodFXAssets.DescribeGibViolation).
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null)
            {
                visual.transform.position += transform.position - renderer.bounds.center;
                return;
            }

            // In the root's frame, so the fit does not depend on the pose the head spawned in.
            Bounds mesh = BoundsInRoot(filter.sharedMesh.bounds, transform.worldToLocalMatrix * renderer.transform.localToWorldMatrix);
            visual.transform.localPosition -= mesh.center;
            FitToMesh(mesh.size);
        }

        /// <summary>
        /// Every head on a peer shares one <c>Item</c>, so the resting offset is per peer: the kits
        /// ship one head variant, and every peer shown a head built it from its own kit. Vanilla
        /// reads the offset where the fall or drop is computed (the falling peer, or the dropping
        /// player, GrabbableObject.cs:203, :1076).
        /// </summary>
        private void FitToMesh(Vector3 meshSize)
        {
            BoxCollider pickup = GetComponent<BoxCollider>();
            if (pickup != null)
            {
                pickup.center = Vector3.zero;
                pickup.size = new Vector3(
                    BloodFXHeadBodyFit.PickupSide(meshSize.x),
                    BloodFXHeadBodyFit.PickupSide(meshSize.y),
                    BloodFXHeadBodyFit.PickupSide(meshSize.z));
            }

            if (itemProperties != null)
                itemProperties.verticalOffset = BloodFXHeadBodyFit.RestingOffset(meshSize.y);
        }

        /// <summary>The axis-aligned box, in the target frame, around <paramref name="bounds"/> moved by <paramref name="toTarget"/>.</summary>
        private static Bounds BoundsInRoot(Bounds bounds, Matrix4x4 toTarget)
        {
            Vector3 min = bounds.min;
            Vector3 max = bounds.max;
            var result = new Bounds(toTarget.MultiplyPoint3x4(min), Vector3.zero);
            for (int corner = 1; corner < 8; corner++)
            {
                result.Encapsulate(toTarget.MultiplyPoint3x4(new Vector3(
                    (corner & 1) != 0 ? max.x : min.x,
                    (corner & 2) != 0 ? max.y : min.y,
                    (corner & 4) != 0 ? max.z : min.z)));
            }

            return result;
        }

        /// <summary>
        /// On the host's own landmine death this runs inside the mine's trigger callback (KillPlayer
        /// → claim → host spawn → OnNetworkSpawn), where Unity refuses to destroy components immediately, so the
        /// collider is switched off now and destroyed at the end of the frame. The gib contract
        /// allows the kit no Rigidbody (BloodFXGibPrefabContract.FindViolation), so there is none to remove.
        /// </summary>
        private static void StripPhysics(GameObject visual)
        {
            Collider[] colliders = visual.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
            {
                colliders[i].enabled = false;
                UnityEngine.Object.Destroy(colliders[i]);
            }
        }

        private static void SetLayer(Transform node, int layer)
        {
            node.gameObject.layer = layer;
            for (int i = 0; i < node.childCount; i++)
                SetLayer(node.GetChild(i), layer);
        }

        private static void Dress(Renderer renderer, Material suit)
        {
            Material[] authored = renderer.sharedMaterials;
            if (suit == null || authored.Length == 0)
                return;

            var dressed = new Material[authored.Length];
            Array.Copy(authored, dressed, authored.Length);
            dressed[0] = suit;
            renderer.sharedMaterials = dressed;
        }

        // ------------------------------------------------------------------ prewarm (#1301 G4)

        private const string WarmVisualRootName = "Y4NGZCompany_BloodFXHeadVisualPrewarm";

        private static Transform _warmVisualRoot;
        private static GameObject _warmVisual;
        private static GameObject _warmVisualPrefab;
        private static Material[] _warmVisualAuthored;
        private static bool _warmVisualLent;

        /// <summary>
        /// Round-start prewarm (<see cref="BloodFXGibPrewarm"/>): one clone of the first
        /// <c>gib_head</c> prefab, kept under an inactive HideAndDontSave root, which the next
        /// <see cref="BuildVisual"/> of that variant takes instead of cloning. Its colliders are off
        /// (the strip turns them off and destroys them anyway). Returns 1 when it made the clone, 0
        /// when one is already waiting or the kit has no head.
        /// </summary>
        internal static int PrewarmVisual()
        {
            if (_warmVisual != null)
                return 0;

            GameObject[] heads = BloodFXAssets.GibHeadPrefabs;
            if (heads == null || heads.Length == 0 || heads[0] == null)
                return 0;

            if (_warmVisualRoot == null)
            {
                // Inactive before the clone is parented, so nothing on it wakes while it waits.
                var root = new GameObject(WarmVisualRootName);
                root.SetActive(false);
                root.hideFlags = HideFlags.HideAndDontSave;
                DontDestroyOnLoad(root);
                _warmVisualRoot = root.transform;
            }

            GameObject visual = UnityEngine.Object.Instantiate(heads[0], _warmVisualRoot, false);
            Collider[] colliders = visual.GetComponentsInChildren<Collider>(true);
            for (int i = 0; i < colliders.Length; i++)
                colliders[i].enabled = false;

            _warmVisual = visual;
            _warmVisualPrefab = heads[0];
            _warmVisualLent = false;
            return 1;
        }

        /// <summary>
        /// The waiting clone, moved under <paramref name="parent"/> at the local pose
        /// <c>Instantiate(prefab, parent, false)</c> would give it; null unless it is a clone of
        /// <paramref name="prefab"/> and not lent to the warm draw.
        /// </summary>
        private static GameObject TakeWarmVisual(GameObject prefab, Transform parent)
        {
            GameObject visual = _warmVisual;
            if (visual == null || _warmVisualLent || _warmVisualPrefab != prefab)
                return null;

            _warmVisual = null;
            _warmVisualPrefab = null;
            Transform node = visual.transform;
            node.SetParent(parent, false);
            ResetToPrefabPose(node, prefab.transform);
            return visual;
        }

        /// <summary>
        /// The warm draw (<see cref="BloodFXGibPrewarm"/>): the waiting clone, active under
        /// <paramref name="rig"/> at <paramref name="localPosition"/> and dressed in
        /// <paramref name="suit"/> as a head is. Null when none waits. <see cref="ReturnWarmVisual"/>
        /// puts it back exactly as it was.
        /// </summary>
        internal static GameObject LendWarmVisual(Transform rig, Vector3 localPosition, Material suit)
        {
            if (_warmVisual == null || _warmVisualLent || rig == null)
                return null;

            MeshRenderer renderer = _warmVisual.GetComponentInChildren<MeshRenderer>(true);
            _warmVisualAuthored = renderer != null ? renderer.sharedMaterials : null;
            if (renderer != null)
                Dress(renderer, suit);

            Transform node = _warmVisual.transform;
            node.SetParent(rig, false);
            node.localPosition = localPosition;
            _warmVisualLent = true;
            return _warmVisual;
        }

        /// <summary>Gives the lent clone back: authored materials, prefab pose, under the inactive root.</summary>
        internal static void ReturnWarmVisual()
        {
            if (!_warmVisualLent)
                return;

            _warmVisualLent = false;
            Material[] authored = _warmVisualAuthored;
            _warmVisualAuthored = null;
            if (_warmVisual == null)
                return;

            if (_warmVisualRoot == null || _warmVisualPrefab == null)
            {
                UnityEngine.Object.Destroy(_warmVisual);
                _warmVisual = null;
                _warmVisualPrefab = null;
                return;
            }

            MeshRenderer renderer = _warmVisual.GetComponentInChildren<MeshRenderer>(true);
            if (renderer != null && authored != null)
                renderer.sharedMaterials = authored;

            Transform node = _warmVisual.transform;
            node.SetParent(_warmVisualRoot, false);
            ResetToPrefabPose(node, _warmVisualPrefab.transform);
        }

        private static void ResetToPrefabPose(Transform node, Transform prefab)
        {
            node.localPosition = prefab.localPosition;
            node.localRotation = prefab.localRotation;
            node.localScale = prefab.localScale;
        }
    }
}
