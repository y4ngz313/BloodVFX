using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;
using Y4NGZBloodFX;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Handler for one feature wire kind. <paramref name="reader"/> is positioned after the schema
    /// byte and views the receive buffer: it is valid only during this call.
    /// <paramref name="senderClientId"/> is the NGO client id of the sender; on the host it is the
    /// host's own id when the message was dispatched locally by <see cref="BloodFXNet.SendToServer(string, byte[], int)"/>.
    /// </summary>
    internal delegate void BloodFXMessageHandler(ulong senderClientId, ref BloodFXWireReader reader);

    /// <summary>
    /// BloodFX network core (#1301): the named-message transport, the capability handshake and the
    /// host-authoritative feature policy. No RPCs, no NetworkBehaviour, no Y4NGZCore: Unity Netcode
    /// <see cref="CustomMessagingManager"/> named messages only.
    ///
    /// <para><b>Transport.</b> Every kind in <see cref="BloodFXWire.All"/> is registered through
    /// one latch keyed on the live messaging manager (#435), (re)registered from the driver tick and
    /// from <c>StartOfRound.Start</c>, unregistered on <c>GameNetworkManager.Disconnect</c>. The
    /// receiver drops a message that travels the wrong way for its kind, exceeds the kind's
    /// ceiling, or carries the wrong schema byte, before any feature sees it. The host never sends
    /// to itself: <see cref="SendToServer(string, byte[], int)"/> on the host dispatches
    /// synchronously to the local handler, and host broadcasts never list the host.</para>
    ///
    /// <para><b>Handshake.</b> A client sends HelloFeatures (feature bits, #1571) and then Hello
    /// (protocol 1, capability bits, plugin version) once its handlers are latched and its local
    /// player exists, every 2 s, at most 15 times, until a Policy arrives. The host records both in
    /// a capability registry keyed by NGO client id (add/replace on Hello and HelloFeatures, remove
    /// on disconnect) and answers the Hello with the current policy.</para>
    ///
    /// <para><b>Policy.</b> Decided on the host by <see cref="BloodFXPolicyDecision"/>. A joining
    /// client is recorded as connected-but-silent the moment NGO reports it (OnClientConnectedCallback,
    /// which the host raises after the joiner's scene sync), so gib deaths are revoked (new epoch)
    /// before its Hello can arrive and restored when it announces the Gib capability or leaves. Sent
    /// to every announced client on change and to a client after each Hello: Policy.v8, Policy.v7,
    /// Policy.v6, Policy.v5, Policy.v4, Policy.v3 then Policy.v2 (the host's gib rules, #1414,
    /// with the velocity rules only from v3, #1571, the impact tear rules only from v4, #1571
    /// Track B, the source allowances only from v5, #1702, the head crush row only from v6, the
    /// Earth Leviathan row only from v7, and the throw-impact row only in v8) to clients that
    /// announced GibRules, Policy.v1 to the others, under the same epoch. The Hello's capability
    /// byte has no bit left to tell the builds apart, so every rule version goes: an older build
    /// has no handler for the newer kinds, and a newer client keeps the newest copy. Clients keep
    /// the last policy; the default, and the state after every disconnect, is nothing allowed. The
    /// host's round salt, which seeds the gib chance rolls, is new every session and every round
    /// clear, so every round issues a new epoch.</para>
    ///
    /// <para><b>Feature API (waves 2B/2C).</b> <see cref="RegisterHandler"/>,
    /// <see cref="SendToServer(string, byte[], int)"/>,
    /// <see cref="SendToClients(string, byte[], int, BloodFXCapabilities, ulong?)"/>,
    /// <see cref="SendToClient(ulong, string, byte[], int)"/>, <see cref="Policy"/>,
    /// <see cref="TryGetIssuedPolicy"/>, <see cref="IsHost"/>, <see cref="IsClientConnected"/>,
    /// <see cref="SenderOwnsSlot"/>, <see cref="CollectRecipients"/>, and the
    /// <see cref="ClientReady"/>, <see cref="ClientLeft"/>, <see cref="RoundCleared"/> and
    /// <see cref="SessionReset"/> events. Main thread only.</para>
    /// </summary>
    internal static class BloodFXNet
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Net] ";
        private const float MinGibPieceLifetimeSeconds = 10f;
        private const float MaxGibPieceLifetimeSeconds = 300f;

        // Trace already prefixes "[Y4NGZCompany.BloodFX] ".
        private const string TracePrefix = "Net: ";

        private static readonly BloodFXMessageHandler[] FeatureHandlers =
            new BloodFXMessageHandler[BloodFXWire.All.Length];

        private static readonly bool[] ReceiveDropWarned = new bool[BloodFXWire.All.Length];
        private static readonly bool[] SendRefusalWarned = new bool[BloodFXWire.All.Length];

        private static readonly BloodFXCapabilityRegistry Peers = new BloodFXCapabilityRegistry();
        private static readonly BloodFXPolicyAuthority Authority = new BloodFXPolicyAuthority();
        private static readonly BloodFXClientPolicy ReceivedPolicy = new BloodFXClientPolicy();
        private static readonly BloodFXHelloSchedule HelloSchedule = new BloodFXHelloSchedule();

        private static readonly BloodFXWireWriter ControlWriter = new BloodFXWireWriter(
            Math.Max(
                Math.Max(BloodFXWire.Hello.MaxPayloadBytes, BloodFXWire.HelloFeatures.MaxPayloadBytes),
                Math.Max(
                    Math.Max(BloodFXWire.Policy.MaxPayloadBytes, BloodFXWire.PolicyV2.MaxPayloadBytes),
                    Math.Max(
                        Math.Max(BloodFXWire.PolicyV3.MaxPayloadBytes, BloodFXWire.PolicyV4.MaxPayloadBytes),
                        Math.Max(
                            Math.Max(BloodFXWire.PolicyV5.MaxPayloadBytes, BloodFXWire.PolicyV6.MaxPayloadBytes),
                            Math.Max(BloodFXWire.PolicyV7.MaxPayloadBytes, BloodFXWire.PolicyV8.MaxPayloadBytes))))));

        private static readonly List<ulong> PolicyRecipients = new List<ulong>();
        private static readonly List<ulong> GibRulesRecipients = new List<ulong>();
        private static readonly List<ulong> FeatureRecipients = new List<ulong>();
        private static readonly List<string> IgnoredCauses = new List<string>();
        private static readonly List<string> IgnoredPartialCauses = new List<string>();
        private static readonly List<string> IgnoredLimbs = new List<string>();
        private static readonly System.Random SaltSource = new System.Random();

        private static readonly BloodFXNamedMessageRegistration Registration = CreateRegistration();

        // Not readonly: FastBufferReader.ReadBytesSafe takes the destination by ref.
        private static byte[] _receiveBuffer = new byte[BloodFXWire.LargestMaxPayloadBytes];

        private static NetworkManager _callbacksOn;
        private static bool _initialized;
        private static bool _policyDirty;
        private static string _causesWarnedFor;
        private static string _partialCausesWarnedFor;
        private static string _limbsWarnedFor;
        private static bool _unknownNameWarned;

        // Host only: seeds the gib chance rolls. New every session and every round clear.
        private static uint _roundSalt = NextSalt();

        // ------------------------------------------------------------------ events

        /// <summary>
        /// Host only. Raised after a client's Hello is accepted for the first time this session (or
        /// its announcement changed), with protocol 1. The policy reply has already been sent, so a
        /// feature can send its join snapshot to this client now.
        /// </summary>
        internal static event Action<ulong, BloodFXCapabilities> ClientReady;

        /// <summary>Host only. Raised after a connected client disconnected and left the registry.</summary>
        internal static event Action<ulong> ClientLeft;

        /// <summary>
        /// Every machine. Raised at the end of the round clear path (<see cref="BloodFXRoundClearHooks"/>:
        /// StartOfRound.ShipHasLeft, ReviveDeadPlayers, GameNetworkManager.Disconnect), after the
        /// decal registry and director state were cleared.
        /// </summary>
        internal static event Action RoundCleared;

        /// <summary>
        /// Every machine. Raised after the session state was reset: the handlers latched onto a
        /// new session, or were released from the one that ended.
        /// </summary>
        internal static event Action SessionReset;

        // ------------------------------------------------------------------ state

        /// <summary>True on the host of a live session.</summary>
        internal static bool IsHost
        {
            get
            {
                NetworkManager network = NetworkManager.Singleton;
                return network != null && network.IsListening && network.IsServer;
            }
        }

        /// <summary>True while this machine is a connected peer of a live session (host included).</summary>
        internal static bool IsClientConnected
        {
            get
            {
                NetworkManager network = NetworkManager.Singleton;
                return network != null && network.IsListening && network.IsConnectedClient;
            }
        }

        /// <summary>
        /// The feature policy in force here: the host's issued policy on the host, the last policy
        /// received on a client, and <see cref="BloodFXPolicy.NotAllowed"/> outside a session or
        /// before the host answered.
        /// </summary>
        internal static BloodFXPolicy Policy
        {
            get
            {
                NetworkManager network = NetworkManager.Singleton;
                if (network == null || !network.IsListening)
                    return BloodFXPolicy.NotAllowed;

                return network.IsServer ? Authority.Current : ReceivedPolicy.Current;
            }
        }

        /// <summary>
        /// Host only: the policy issued under <paramref name="epoch"/>, when it is one of the last
        /// <see cref="BloodFXPolicyAuthority.IssuedHistory"/> issued this session. False on a client.
        /// </summary>
        internal static bool TryGetIssuedPolicy(uint epoch, out BloodFXPolicy policy)
        {
            if (IsHost)
                return Authority.TryGetIssued(epoch, out policy);

            policy = default;
            return false;
        }

        /// <summary>
        /// What this machine can render. Loads the bundle on first use. HeadBody needs the head
        /// prefab handler on the live NetworkManager as well as the gib kit it draws heads from.
        /// GibRules (#1414) says which messages this build speaks, so it is always announced. The
        /// kind bits (#1414 S2) name the registered gib kinds past Full and go only with the kit.
        /// </summary>
        internal static BloodFXCapabilities LocalCapabilities
        {
            get
            {
                BloodFXCapabilities capabilities = BloodFXCapabilities.GibRules;
                bool gibKit = BloodFXAssets.HasGibAssets;
                if (gibKit)
                    capabilities |= BloodFXCapabilities.Gib | BloodFXKindCapabilities.ForKindMask(BloodFXGibKindRegistry.RegisteredMask);
                if (BloodFXAssets.HasFootprintAssets)
                    capabilities |= BloodFXCapabilities.Footprint;
                if (gibKit && BloodFXHeadBodyPrefab.IsRegistered)
                    capabilities |= BloodFXCapabilities.HeadBody;
                return capabilities;
            }
        }

        /// <summary>What this machine announces in HelloFeatures, by <see cref="BloodFXHelloFeatures.ForLocal"/>.</summary>
        internal static BloodFXFeatures LocalFeatures => BloodFXHelloFeatures.ForLocal(
            LocalCapabilities,
            BloodFXAssets.HasGibAssets && FeatureHandlers[BloodFXWire.GibTear.Index] != null,
            BloodFXAssets.HasGibAssets && FeatureHandlers[BloodFXWire.GibCorpse.Index] != null);

        // ------------------------------------------------------------------ lifecycle

        /// <summary>Called once from the bootstrap when BloodFX is enabled: host policy follows config edits.</summary>
        internal static void Initialize()
        {
            if (_initialized)
                return;

            _initialized = true;
            BloodFXBootstrap.Enabled.SettingChanged += OnPolicySettingChanged;
            BloodFXBootstrap.GoreDeaths.SettingChanged += OnPolicySettingChanged;
            BloodFXBootstrap.GibDeathCauses.SettingChanged += OnPolicySettingChanged;
            BloodFXBootstrap.GibPieceLifetimeSeconds.SettingChanged += OnPolicySettingChanged;
            BloodFXBootstrap.BloodyFootprintsEnabled.SettingChanged += OnPolicySettingChanged;
            BloodFXBootstrap.GibRuleConfig.SubscribeSettingChanged(OnPolicySettingChanged);
            BloodFXBootstrap.GibImpactConfig.SubscribeSettingChanged(OnPolicySettingChanged);
        }

        /// <summary>Per frame, from <see cref="BloodFXRuntimeDriver"/>. Allocation-free when idle.</summary>
        internal static void Tick()
        {
            EnsureRegistered();

            // Validates the latch and releases it (resetting session state) when its session ended.
            if (!Registration.IsRegistered)
                return;

            NetworkManager network = NetworkManager.Singleton;
            if (network == null)
                return;

            if (network.IsServer)
            {
                if (_policyDirty)
                    RecomputeAndPublish(network);
                return;
            }

            TickHello(network);
        }

        /// <summary>Latches the handlers onto the live session unless it is shutting down.</summary>
        internal static void EnsureRegistered()
        {
            NetworkManager network = NetworkManager.Singleton;
            GameNetworkManager game = GameNetworkManager.Instance;
            bool sessionEnding = network != null
                && (network.ShutdownInProgress || (game != null && game.isDisconnecting));
            Registration.EnsureRegistered(sessionEnding);
        }

        /// <summary>From the <c>GameNetworkManager.Disconnect</c> prefix: unregister and forget the session.</summary>
        internal static void OnLocalDisconnect()
        {
            Registration.Detach();
        }

        /// <summary>
        /// From the existing ClearRound path (every machine). On the host a new round salt is drawn
        /// first, so the next tick issues a new policy epoch for the next round.
        /// </summary>
        internal static void RaiseRoundCleared()
        {
            if (IsHost)
            {
                _roundSalt = NextSalt();
                _policyDirty = true;
            }

            RaiseAll(RoundCleared, nameof(RoundCleared));
        }

        // ------------------------------------------------------------------ feature API

        /// <summary>
        /// Routes received <paramref name="wireName"/> messages to <paramref name="handler"/>,
        /// replacing any previous handler for that kind. The transport has already checked
        /// direction, sender role, size and schema byte. Hello and Policy are reserved. Messages of
        /// a kind with no handler are dropped. False for an unknown or reserved name.
        /// </summary>
        internal static bool RegisterHandler(string wireName, BloodFXMessageHandler handler)
        {
            if (!TryGetFeatureKind(wireName, out BloodFXWireKind kind))
                return false;

            FeatureHandlers[kind.Index] = handler;
            return true;
        }

        /// <summary>Stops routing <paramref name="wireName"/> to <paramref name="handler"/> if it is the registered one.</summary>
        internal static void UnregisterHandler(string wireName, BloodFXMessageHandler handler)
        {
            if (BloodFXWire.TryGetKind(wireName, out BloodFXWireKind kind) && FeatureHandlers[kind.Index] == handler)
                FeatureHandlers[kind.Index] = null;
        }

        /// <summary>
        /// Client to host. On a client, sends <paramref name="length"/> bytes of
        /// <paramref name="payload"/> to the host. On the host, dispatches synchronously to the
        /// local handler with the host's own client id as sender (the host never sends to itself).
        /// False when not connected, or when the kind is not client-to-host, or the payload breaks
        /// the kind's schema byte or ceiling.
        /// </summary>
        internal static bool SendToServer(string wireName, byte[] payload, int length)
        {
            if (!TryGetSendableKind(wireName, BloodFXWireDirection.ToServer, payload, length, out BloodFXWireKind kind))
                return false;

            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening)
                return false;

            if (network.IsServer)
            {
                Dispatch(kind, network.LocalClientId, payload, length);
                return true;
            }

            return network.IsConnectedClient && Send(network, kind, NetworkManager.ServerClientId, payload, length);
        }

        /// <inheritdoc cref="SendToServer(string, byte[], int)"/>
        internal static bool SendToServer(string wireName, BloodFXWireWriter writer)
        {
            return !RefusesWriter(wireName, writer) && SendToServer(wireName, writer.Buffer, writer.Length);
        }

        /// <summary>
        /// Host to clients. Sends to every connected client that announced protocol 1 with every
        /// bit of <paramref name="required"/> (<see cref="BloodFXCapabilities.None"/>: any
        /// protocol-1 client), except <paramref name="exceptClientId"/>. Never to the host itself.
        /// True when handed to NGO for at least one recipient; false on a client, with no
        /// recipient, or for a payload the kind refuses.
        /// </summary>
        internal static bool SendToClients(
            string wireName, byte[] payload, int length, BloodFXCapabilities required, ulong? exceptClientId = null)
        {
            if (!TryGetSendableKind(wireName, BloodFXWireDirection.ToClients, payload, length, out BloodFXWireKind kind))
                return false;

            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
                return false;

            FeatureRecipients.Clear();
            Peers.CollectCapable(required, exceptClientId, FeatureRecipients);
            return FeatureRecipients.Count > 0 && SendMany(network, kind, FeatureRecipients, payload, length);
        }

        /// <inheritdoc cref="SendToClients(string, byte[], int, BloodFXCapabilities, ulong?)"/>
        internal static bool SendToClients(
            string wireName, BloodFXWireWriter writer, BloodFXCapabilities required, ulong? exceptClientId = null)
        {
            return !RefusesWriter(wireName, writer)
                && SendToClients(wireName, writer.Buffer, writer.Length, required, exceptClientId);
        }

        /// <summary>
        /// <see cref="SendToClients(string, byte[], int, BloodFXCapabilities, ulong?)"/> to the
        /// clients that also announced every bit of <paramref name="features"/> in HelloFeatures (#1571).
        /// </summary>
        internal static bool SendToClients(
            string wireName, BloodFXWireWriter writer, BloodFXCapabilities required, BloodFXFeatures features)
        {
            if (RefusesWriter(wireName, writer)
                || !TryGetSendableKind(wireName, BloodFXWireDirection.ToClients, writer.Buffer, writer.Length, out BloodFXWireKind kind))
            {
                return false;
            }

            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
                return false;

            FeatureRecipients.Clear();
            Peers.CollectCapable(required, features, null, FeatureRecipients);
            return FeatureRecipients.Count > 0 && SendMany(network, kind, FeatureRecipients, writer.Buffer, writer.Length);
        }

        /// <summary>Host: the feature bits <paramref name="clientId"/> announced in HelloFeatures (#1571); None when it sent none.</summary>
        internal static BloodFXFeatures FeaturesOf(ulong clientId)
        {
            return Peers.FeaturesOf(clientId);
        }

        /// <summary>
        /// Host: true when not hosting or when at least one connected non-host client (in either the
        /// capability registry or NGO's own <c>ConnectedClientsIds</c>, covering joiners still syncing
        /// their scene) has not announced every bit of <paramref name="required"/> in HelloFeatures.
        /// False for a solo host or when every connected client announced <paramref name="required"/>.
        /// </summary>
        internal static bool HasFeatureGap(BloodFXFeatures required)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
                return true;

            return Peers.FindFeatureGap(required, network.ConnectedClientsIds, NetworkManager.ServerClientId, out _);
        }

        /// <summary>
        /// Host to one client (join snapshots, targeted replies). Delivery follows the kind:
        /// snapshot kinds go <c>ReliableFragmentedSequenced</c>, the rest <c>ReliableSequenced</c>.
        /// False on a client, for the host's own id, or for a payload the kind refuses.
        /// </summary>
        internal static bool SendToClient(ulong clientId, string wireName, byte[] payload, int length)
        {
            if (!TryGetSendableKind(wireName, BloodFXWireDirection.ToClients, payload, length, out BloodFXWireKind kind))
                return false;

            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer || clientId == network.LocalClientId)
                return false;

            return Send(network, kind, clientId, payload, length);
        }

        /// <inheritdoc cref="SendToClient(ulong, string, byte[], int)"/>
        internal static bool SendToClient(ulong clientId, string wireName, BloodFXWireWriter writer)
        {
            return !RefusesWriter(wireName, writer) && SendToClient(clientId, wireName, writer.Buffer, writer.Length);
        }

        /// <summary>
        /// Host only: appends the clients <see cref="SendToClients(string, byte[], int, BloodFXCapabilities, ulong?)"/>
        /// would send to. Empty on a client.
        /// </summary>
        internal static void CollectRecipients(BloodFXCapabilities required, ulong? exceptClientId, List<ulong> into)
        {
            if (into != null && IsHost)
                Peers.CollectCapable(required, exceptClientId, into);
        }

        /// <summary>Host only: what <paramref name="clientId"/> announced, if it did.</summary>
        internal static bool TryGetPeer(ulong clientId, out BloodFXPeerInfo info)
        {
            if (IsHost)
                return Peers.TryGet(clientId, out info);

            info = default;
            return false;
        }

        /// <summary>
        /// Host only (#1414 S2): the gib kinds the victim behind a claim from
        /// <paramref name="clientId"/> can show, the input its own roll used. The host's own
        /// <see cref="BloodFXGibKindRegistry.RegisteredMask"/> for the host, the kinds an announced
        /// client's Hello names (<see cref="BloodFXKindCapabilities.KindMaskOf"/>), otherwise 0.
        /// </summary>
        internal static byte VictimKindMask(ulong clientId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
                return 0;

            if (clientId == network.LocalClientId)
                return BloodFXGibKindRegistry.RegisteredMask;

            return Peers.TryGet(clientId, out BloodFXPeerInfo info) ? BloodFXKindCapabilities.KindMaskOf(info.Capabilities) : (byte)0;
        }

        /// <summary>
        /// Host only (#1702): the feature bits the victim behind a claim from
        /// <paramref name="clientId"/> decided with. <see cref="LocalFeatures"/> for the host, what
        /// an announced client sent in HelloFeatures (<see cref="FeaturesOf"/>), otherwise None.
        /// </summary>
        internal static BloodFXFeatures VictimFeatures(ulong clientId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
                return BloodFXFeatures.None;

            return clientId == network.LocalClientId ? LocalFeatures : Peers.FeaturesOf(clientId);
        }

        /// <summary>
        /// True when <paramref name="senderClientId"/> controls player slot <paramref name="slot"/>
        /// (<see cref="BloodFXSlotClaim.SenderOwnsSlot"/>): the client mapped to that slot, or the
        /// server for a host dummy slot (server-owned, actualClientId = server id, no client entry).
        /// </summary>
        internal static bool SenderOwnsSlot(ulong senderClientId, int slot)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null || round.ClientPlayerList == null
                || slot < 0 || slot >= round.allPlayerScripts.Length)
            {
                return false;
            }

            PlayerControllerB player = round.allPlayerScripts[slot];
            if (player == null)
                return false;

            ulong? owner = null;
            if (round.allPlayerObjects != null && slot < round.allPlayerObjects.Length && round.allPlayerObjects[slot] != null)
            {
                NetworkObject networkObject = round.allPlayerObjects[slot].GetComponent<NetworkObject>();
                if (networkObject != null)
                    owner = networkObject.OwnerClientId;
            }

            return BloodFXSlotClaim.SenderOwnsSlot(
                senderClientId, NetworkManager.ServerClientId, slot, player.actualClientId, owner, round.ClientPlayerList);
        }

        /// <summary>
        /// Host only: whether a grabbable head may spawn now
        /// (<see cref="BloodFXHeadBodyRules.SpawnGap"/> over the registry and NGO's own connected
        /// list, so a joiner still syncing its scene counts). Off the host there is no registry to
        /// vouch for anyone, so the answer is <see cref="BloodFXPeerGap.Silent"/>.
        /// </summary>
        internal static BloodFXPeerGap HeadBodySpawnGap(out ulong clientId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening || !network.IsServer)
            {
                clientId = 0;
                return BloodFXPeerGap.Silent;
            }

            return BloodFXHeadBodyRules.SpawnGap(Peers, network.ConnectedClientsIds, NetworkManager.ServerClientId, out clientId);
        }

        /// <summary>
        /// <c>NetworkObject.CheckObjectVisibility</c> of a grabbable head (host): the host, or a
        /// client that announced <see cref="BloodFXHeadBodyRules.Required"/> and, for a head
        /// nobody may pick up, <see cref="BloodFXFeatures.HeadBodyNoPickup"/>.
        /// </summary>
        internal static bool IsHeadBodyVisibleTo(ulong clientId, bool noPickup)
        {
            return BloodFXHeadBodyRules.IsVisibleTo(clientId, NetworkManager.ServerClientId, Peers, noPickup);
        }

        // ------------------------------------------------------------------ registration

        private static BloodFXNamedMessageRegistration CreateRegistration()
        {
            var handlers = new BloodFXNamedMessageHandler[BloodFXWire.All.Length];
            for (int i = 0; i < handlers.Length; i++)
            {
                int index = i;
                handlers[i] = new BloodFXNamedMessageHandler(
                    BloodFXWire.All[i].Name,
                    (sender, reader) => Receive(index, sender, reader));
            }

            var registration = new BloodFXNamedMessageRegistration("BloodFX network", handlers);
            registration.Registered += OnRegistered;
            registration.Unregistering += OnUnregistering;
            return registration;
        }

        private static void OnRegistered(NetworkManager network)
        {
            ResetSession();

            if (network.IsServer)
            {
                AttachHostCallbacks(network);

                // Normally empty this early, but a relatch mid-session must not treat clients that
                // are already here as absent.
                IReadOnlyList<ulong> connected = network.ConnectedClientsIds;
                for (int i = 0; i < connected.Count; i++)
                    Peers.MarkConnected(connected[i]);

                RecomputeAndPublish(network);
            }

            BloodFXBootstrap.Trace(TracePrefix + "Handlers registered as " + (network.IsServer ? "host." : "client."));
        }

        private static void OnUnregistering(NetworkManager network)
        {
            DetachHostCallbacks();
            ResetSession();
            BloodFXBootstrap.Trace(TracePrefix + "Handlers unregistered; session state cleared.");
        }

        private static void ResetSession()
        {
            Peers.Reset(NetworkManager.ServerClientId);
            Authority.Reset();
            ReceivedPolicy.Reset();
            HelloSchedule.Reset();
            _policyDirty = false;
            _roundSalt = NextSalt();
            Array.Clear(ReceiveDropWarned, 0, ReceiveDropWarned.Length);
            RaiseAll(SessionReset, nameof(SessionReset));
        }

        private static void AttachHostCallbacks(NetworkManager network)
        {
            if (ReferenceEquals(_callbacksOn, network))
                return;

            DetachHostCallbacks();
            network.OnClientConnectedCallback += OnClientConnected;
            network.OnClientDisconnectCallback += OnClientDisconnected;
            _callbacksOn = network;
        }

        private static void DetachHostCallbacks()
        {
            NetworkManager previous = _callbacksOn;
            _callbacksOn = null;
            if (ReferenceEquals(previous, null))
                return;

            try
            {
                previous.OnClientConnectedCallback -= OnClientConnected;
                previous.OnClientDisconnectCallback -= OnClientDisconnected;
            }
            catch
            {
                // A torn-down manager; its subscriptions died with it.
            }
        }

        // ------------------------------------------------------------------ host side

        private static void OnClientConnected(ulong clientId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer || clientId == NetworkManager.ServerClientId)
                return;

            if (!Peers.MarkConnected(clientId))
                return;

            // Revoke before the joiner can announce: it is connected and silent now.
            BloodFXBootstrap.Trace(TracePrefix + $"Client {clientId} connected; policy re-evaluated before its Hello.");
            RecomputeAndPublish(network);
        }

        private static void OnClientDisconnected(ulong clientId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer || clientId == NetworkManager.ServerClientId)
                return;

            if (!Peers.Remove(clientId))
                return;

            BloodFXBootstrap.Trace(TracePrefix + $"Client {clientId} left; policy re-evaluated.");
            RecomputeAndPublish(network);
            RaiseClientLeft(clientId);
        }

        private static void OnHello(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXHello.TryRead(ref reader, out BloodFXHello hello))
            {
                WarnReceiveDrop(BloodFXWire.Hello, sender, "malformed Hello");
                return;
            }

            NetworkManager network = NetworkManager.Singleton;
            BloodFXAnnounceResult result = Peers.Announce(sender, hello);
            if (result != BloodFXAnnounceResult.Unchanged)
            {
                string compatibility = hello.Protocol == BloodFXHello.ProtocolV1
                    ? string.Empty
                    : $" It speaks protocol {hello.Protocol}, this host {BloodFXHello.ProtocolV1}: "
                      + "gib deaths stay off while it is connected.";
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Client {sender} announced BloodVFX '{hello.PluginVersion}' "
                    + $"(protocol {hello.Protocol}, capabilities {hello.Capabilities})." + compatibility);
            }

            // A changed policy goes to every announced client, this one included; otherwise
            // answer this client alone so its Hello retries stop.
            if (!RecomputeAndPublish(network))
                SendPolicyTo(network, sender);

            if (result != BloodFXAnnounceResult.Unchanged && hello.Protocol == BloodFXHello.ProtocolV1)
                RaiseClientReady(sender, hello.Capabilities);
        }

        /// <summary>
        /// HelloFeatures (#1571): records the client's feature bits. A change re-decides the policy
        /// (the Hello that follows gets the reply), since impact tears depend on every client's bits.
        /// </summary>
        private static void OnHelloFeatures(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXHelloFeatures.TryRead(ref reader, out BloodFXHelloFeatures announcement))
            {
                WarnReceiveDrop(BloodFXWire.HelloFeatures, sender, "malformed HelloFeatures");
                return;
            }

            if (!Peers.AnnounceFeatures(sender, announcement.Features))
                return;

            BloodFXBootstrap.Log?.LogInfo(LogPrefix + $"Client {sender} announced features {announcement.Features}.");
            RecomputeAndPublish(NetworkManager.Singleton);
        }

        /// <summary>
        /// Decides the policy from host config, host assets and the registry; issues and broadcasts
        /// a new epoch when the content changed. True when a new epoch was issued.
        /// </summary>
        private static bool RecomputeAndPublish(NetworkManager network)
        {
            _policyDirty = false;

            BloodFXPolicyInputs inputs = ReadHostInputs();
            BloodFXPolicy decided = BloodFXPolicyDecision.Decide(inputs, Peers, out BloodFXGibVerdict verdict);
            if (!Authority.Apply(decided))
                return false;

            BloodFXPolicy issued = Authority.Current;
            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Policy epoch {issued.Epoch}: gib deaths "
                + (issued.GibAllowed ? "allowed" : "off") + $" ({ExplainVerdict(verdict)}), "
                + $"causes {BloodFXGibCauses.Describe(issued.CauseMask)}, "
                + DescribeRules(issued, ExplainImpact(inputs, issued))
                + $"gib piece lifetime {issued.GibPieceLifetimeSeconds:0.#}s, "
                + "footprint relay " + (issued.HostRelaysFootprints ? "on" : "off") + ".");

            PolicyRecipients.Clear();
            GibRulesRecipients.Clear();
            Peers.PartitionAnnounced(BloodFXCapabilities.GibRules, PolicyRecipients, GibRulesRecipients);
            if (PolicyRecipients.Count > 0)
            {
                issued.Write(ControlWriter);
                SendMany(network, BloodFXWire.Policy, PolicyRecipients, ControlWriter.Buffer, ControlWriter.Length);
            }

            if (GibRulesRecipients.Count > 0)
            {
                issued.WriteV8(ControlWriter);
                SendMany(network, BloodFXWire.PolicyV8, GibRulesRecipients, ControlWriter.Buffer, ControlWriter.Length);
                issued.WriteV7(ControlWriter);
                SendMany(network, BloodFXWire.PolicyV7, GibRulesRecipients, ControlWriter.Buffer, ControlWriter.Length);
                issued.WriteV6(ControlWriter);
                SendMany(network, BloodFXWire.PolicyV6, GibRulesRecipients, ControlWriter.Buffer, ControlWriter.Length);
                issued.WriteV5(ControlWriter);
                SendMany(network, BloodFXWire.PolicyV5, GibRulesRecipients, ControlWriter.Buffer, ControlWriter.Length);
                issued.WriteV4(ControlWriter);
                SendMany(network, BloodFXWire.PolicyV4, GibRulesRecipients, ControlWriter.Buffer, ControlWriter.Length);
                issued.WriteV3(ControlWriter);
                SendMany(network, BloodFXWire.PolicyV3, GibRulesRecipients, ControlWriter.Buffer, ControlWriter.Length);
                issued.WriteV2(ControlWriter);
                SendMany(network, BloodFXWire.PolicyV2, GibRulesRecipients, ControlWriter.Buffer, ControlWriter.Length);
            }

            return true;
        }

        /// <summary>Policy.v8, Policy.v7, Policy.v6, Policy.v5, Policy.v4, Policy.v3 then Policy.v2 to a client that announced GibRules, Policy.v1 to any other.</summary>
        private static void SendPolicyTo(NetworkManager network, ulong clientId)
        {
            BloodFXPolicy current = Authority.Current;
            if (Peers.TryGet(clientId, out BloodFXPeerInfo info) && info.Has(BloodFXCapabilities.GibRules))
            {
                current.WriteV8(ControlWriter);
                Send(network, BloodFXWire.PolicyV8, clientId, ControlWriter.Buffer, ControlWriter.Length);
                current.WriteV7(ControlWriter);
                Send(network, BloodFXWire.PolicyV7, clientId, ControlWriter.Buffer, ControlWriter.Length);
                current.WriteV6(ControlWriter);
                Send(network, BloodFXWire.PolicyV6, clientId, ControlWriter.Buffer, ControlWriter.Length);
                current.WriteV5(ControlWriter);
                Send(network, BloodFXWire.PolicyV5, clientId, ControlWriter.Buffer, ControlWriter.Length);
                current.WriteV4(ControlWriter);
                Send(network, BloodFXWire.PolicyV4, clientId, ControlWriter.Buffer, ControlWriter.Length);
                current.WriteV3(ControlWriter);
                Send(network, BloodFXWire.PolicyV3, clientId, ControlWriter.Buffer, ControlWriter.Length);
                current.WriteV2(ControlWriter);
                Send(network, BloodFXWire.PolicyV2, clientId, ControlWriter.Buffer, ControlWriter.Length);
                return;
            }

            current.Write(ControlWriter);
            Send(network, BloodFXWire.Policy, clientId, ControlWriter.Buffer, ControlWriter.Length);
        }

        private static BloodFXPolicyInputs ReadHostInputs()
        {
            // The master switch counts as the host's gore setting: turned off at runtime, the host
            // stops granting gibs on the next tick. Impact tears need this machine to show them too.
            BloodFXGoreDeathsMode mode = BloodFXGoreDeaths.Parse(BloodFXBootstrap.GoreDeaths.Value);
            bool enabled = BloodFXBootstrap.Enabled.Value;
            bool impactTears = (LocalFeatures & BloodFXFeatures.GibImpactTear) != 0;
            BloodFXGoreInputs gore = BloodFXGoreDeaths.ForHost(
                mode,
                enabled,
                mode == BloodFXGoreDeathsMode.Custom ? ReadCustomGore(enabled, impactTears) : default,
                _roundSalt,
                BloodFXGibKindRegistry.RegisteredMask,
                impactTears,
                BloodFXGibCauses.SupportedByName);
            return new BloodFXPolicyInputs(
                gore.GibDeathsEnabled,
                BloodFXAssets.HasGibAssets,
                BloodFXBootstrap.BloodyFootprintsEnabled.Value,
                gore.CauseMask,
                Mathf.Clamp(BloodFXBootstrap.GibPieceLifetimeSeconds.Value, MinGibPieceLifetimeSeconds, MaxGibPieceLifetimeSeconds),
                gore.Rules,
                gore.Impact,
                gore.Allowances);
        }

        /// <summary>What the settings used only when Gore Deaths is Custom read, with one warning per edited value that lists names they ignore.</summary>
        private static BloodFXGoreInputs ReadCustomGore(bool enabled, bool impactTears)
        {
            string causes = BloodFXBootstrap.GibDeathCauses.Value ?? string.Empty;
            IgnoredCauses.Clear();
            uint mask = BloodFXCauseMask.Parse(causes, BloodFXGibCauses.SupportedByName, IgnoredCauses);
            if (IgnoredCauses.Count > 0 && !string.Equals(causes, _causesWarnedFor, StringComparison.Ordinal))
            {
                _causesWarnedFor = causes;
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"'{BloodFXGoreDeaths.BurstCausesKey}' lists {BloodFXGibCauses.ExplainIgnored(IgnoredCauses)}, which "
                    + $"cannot burst a body; ignored. Supported: {BloodFXGibCauses.SupportedNames}.");
            }

            BloodFXGibRuleConfig ruleConfig = BloodFXBootstrap.GibRuleConfig;
            IgnoredPartialCauses.Clear();
            IgnoredLimbs.Clear();
            BloodFXGibRules rules = ruleConfig.Read(
                _roundSalt, BloodFXGibKindRegistry.RegisteredMask, BloodFXGibCauses.SupportedByName, IgnoredPartialCauses, IgnoredLimbs);

            string partialCauses = ruleConfig.PartialCauses.Value ?? string.Empty;
            if (IgnoredPartialCauses.Count > 0 && !string.Equals(partialCauses, _partialCausesWarnedFor, StringComparison.Ordinal))
            {
                _partialCausesWarnedFor = partialCauses;
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"'{BloodFXGibRuleConfig.PartialCausesKey}' lists {BloodFXGibCauses.ExplainIgnored(IgnoredPartialCauses)}, "
                    + $"which gore deaths do not support; ignored. Supported: {BloodFXGibCauses.SupportedNames}.");
            }

            string limbs = ruleConfig.PartialLimbs.Value ?? string.Empty;
            if (IgnoredLimbs.Count > 0 && !string.Equals(limbs, _limbsWarnedFor, StringComparison.Ordinal))
            {
                _limbsWarnedFor = limbs;
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"'{BloodFXGibRuleConfig.PartialLimbsKey}' lists {string.Join(", ", IgnoredLimbs)}, which are "
                    + "not limbs; ignored. Limbs: head, arm, leg.");
            }

            return new BloodFXGoreInputs(
                enabled,
                mask,
                rules,
                impactTears ? BloodFXBootstrap.GibImpactConfig.Read() : BloodFXGibImpactRules.Off,
                ruleConfig.ReadAllowances());
        }

        /// <summary>
        /// "gib rules (death chance …, sources …, velocity …), impact tears …, source allowances …, "
        /// or the note that the policy carries none. <paramref name="impactNote"/> follows the impact
        /// tear rules.
        /// </summary>
        private static string DescribeRules(in BloodFXPolicy policy, string impactNote = "")
        {
            if (!policy.HasRules)
                return "no gib rules (an older host: no gib deaths), ";

            BloodFXGibRules rules = policy.Rules;
            return $"gib rules (death chance {rules.DeathChance}%, partial causes {BloodFXGibCauses.Describe(rules.PartialCauseMask)} "
                + $"at {rules.PartialChance}% on {BloodFXGibLimbList.Describe(rules.PartialLimbs)}, "
                + $"sources {rules.DescribeSources()}, velocity {rules.DescribeVelocity()}), "
                + "impact tears " + (policy.HasImpactRules ? policy.Impact.Describe() : "none (Policy.v3)") + impactNote + ", "
                + "source allowances " + (policy.HasAllowances ? policy.Allowances.Describe() : "none (Policy.v4 or older)") + ", ";
        }

        /// <summary>" (why)" when the host's impact tears are on but the issued policy turned them off, else "".</summary>
        private static string ExplainImpact(in BloodFXPolicyInputs inputs, in BloodFXPolicy issued)
        {
            if (!inputs.Impact.IsOn || issued.Impact.IsOn)
                return string.Empty;

            if (!issued.GibAllowed)
                return " (they follow gib deaths)";

            return Peers.FindFeatureGap(BloodFXFeatures.GibImpactTear, out ulong clientId)
                ? $" (client {clientId} runs a BloodVFX without them)"
                : string.Empty;
        }

        private static uint NextSalt()
        {
            return unchecked(((uint)SaltSource.Next() << 1) ^ (uint)SaltSource.Next());
        }

        private static string ExplainVerdict(BloodFXGibVerdict verdict)
        {
            switch (verdict)
            {
                case BloodFXGibVerdict.Allowed:
                    return "every client can show them";
                case BloodFXGibVerdict.HostConfigOff:
                    return "'Blood Effects Enabled' is off or 'Gore Deaths' is Off on the host";
                case BloodFXGibVerdict.HostMissingAssets:
                    return "the host has no complete gib kit";
                case BloodFXGibVerdict.PeerMissingGibRules:
                    Peers.FindGap(BloodFXCapabilities.GibRules, out ulong olderClientId);
                    return $"client {olderClientId} runs an older BloodFX without gib rules";
                default:
                    Peers.FindGap(BloodFXCapabilities.Gib, out ulong clientId);
                    switch (verdict)
                    {
                        case BloodFXGibVerdict.PeerSilent:
                            return $"client {clientId} has not announced a compatible BloodVFX";
                        case BloodFXGibVerdict.PeerProtocolMismatch:
                            return $"client {clientId} speaks another BloodVFX protocol";
                        default:
                            return $"client {clientId} has no gib kit";
                    }
            }
        }

        private static void OnPolicySettingChanged(object sender, EventArgs e)
        {
            _policyDirty = true;
        }

        // ------------------------------------------------------------------ client side

        private static void TickHello(NetworkManager network)
        {
            if (!network.IsConnectedClient)
                return;

            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.localPlayerController == null)
                return;

            double now = Time.unscaledTime;
            if (HelloSchedule.ShouldSend(now))
            {
                SendHello(network);
                HelloSchedule.OnSent(now);
                return;
            }

            if (HelloSchedule.TryTakeExhausted(now))
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"The host did not answer {BloodFXHelloSchedule.MaxAttempts} Hellos (vanilla, an older "
                    + "BloodVFX, or BloodFX disabled there); gib deaths and footprint relay stay off.");
            }
        }

        private static void SendHello(NetworkManager network)
        {
            // HelloFeatures first, on the same sequenced channel, so the host knows the features
            // when it answers the Hello. A host without a handler for it drops it unread.
            new BloodFXHelloFeatures(LocalFeatures).Write(ControlWriter);
            Send(network, BloodFXWire.HelloFeatures, NetworkManager.ServerClientId, ControlWriter.Buffer, ControlWriter.Length);

            var hello = new BloodFXHello(BloodFXHello.ProtocolV1, LocalCapabilities, BloodFXPlugin.PluginVersion);
            hello.Write(ControlWriter);
            if (Send(network, BloodFXWire.Hello, NetworkManager.ServerClientId, ControlWriter.Buffer, ControlWriter.Length))
            {
                BloodFXBootstrap.Trace(
                    TracePrefix + $"Hello sent (attempt {HelloSchedule.Attempts + 1}/{BloodFXHelloSchedule.MaxAttempts}, "
                    + $"capabilities {hello.Capabilities}, features {LocalFeatures}).");
            }
        }

        private static void OnPolicy(ulong sender, ref BloodFXWireReader reader, in BloodFXWireKind kind)
        {
            BloodFXPolicy policy;
            bool read;
            string malformed;
            if (kind.Index == BloodFXWire.PolicyV8.Index)
            {
                read = BloodFXPolicy.TryReadV8(ref reader, out policy);
                malformed = "malformed Policy.v8";
            }
            else if (kind.Index == BloodFXWire.PolicyV7.Index)
            {
                read = BloodFXPolicy.TryReadV7(ref reader, out policy);
                malformed = "malformed Policy.v7";
            }
            else if (kind.Index == BloodFXWire.PolicyV6.Index)
            {
                read = BloodFXPolicy.TryReadV6(ref reader, out policy);
                malformed = "malformed Policy.v6";
            }
            else if (kind.Index == BloodFXWire.PolicyV5.Index)
            {
                read = BloodFXPolicy.TryReadV5(ref reader, out policy);
                malformed = "malformed Policy.v5";
            }
            else if (kind.Index == BloodFXWire.PolicyV4.Index)
            {
                read = BloodFXPolicy.TryReadV4(ref reader, out policy);
                malformed = "malformed Policy.v4";
            }
            else if (kind.Index == BloodFXWire.PolicyV3.Index)
            {
                read = BloodFXPolicy.TryReadV3(ref reader, out policy);
                malformed = "malformed Policy.v3";
            }
            else if (kind.Index == BloodFXWire.PolicyV2.Index)
            {
                read = BloodFXPolicy.TryReadV2(ref reader, out policy);
                malformed = "malformed Policy.v2";
            }
            else
            {
                read = BloodFXPolicy.TryRead(ref reader, out policy);
                malformed = "malformed Policy";
            }

            if (!read)
            {
                WarnReceiveDrop(kind, sender, malformed);
                return;
            }

            HelloSchedule.OnAnswered();

            bool hadPolicy = ReceivedPolicy.Received;
            BloodFXPolicy previous = ReceivedPolicy.Current;
            if (!ReceivedPolicy.TryApply(policy))
            {
                BloodFXBootstrap.Trace(
                    TracePrefix + $"Ignored policy epoch {policy.Epoch} v{policy.Version} (holding epoch {previous.Epoch} v{previous.Version}).");
                return;
            }

            if (!hadPolicy || !previous.SameContentAs(policy))
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Host policy epoch {policy.Epoch}: gib deaths "
                    + (policy.GibAllowed ? "allowed" : "off")
                    + $", causes {BloodFXGibCauses.Describe(policy.CauseMask)}, "
                    + DescribeRules(policy)
                    + $"gib piece lifetime {policy.GibPieceLifetimeSeconds:0.#}s, "
                    + "footprint relay " + (policy.HostRelaysFootprints ? "on" : "off") + ".");
            }
        }

        // ------------------------------------------------------------------ receive

        private static void Receive(int index, ulong sender, FastBufferReader reader)
        {
            BloodFXWireKind kind = BloodFXWire.All[index];
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening)
                return;

            if (!AcceptsFrom(kind, network, sender))
            {
                WarnReceiveDrop(kind, sender, "wrong direction for this machine's role");
                return;
            }

            int length = reader.Length - reader.Position;
            if (length < 1 || length > kind.MaxPayloadBytes)
            {
                WarnReceiveDrop(kind, sender, $"payload of {length} bytes (ceiling {kind.MaxPayloadBytes})");
                return;
            }

            try
            {
                reader.ReadBytesSafe(ref _receiveBuffer, length);
            }
            catch (Exception ex)
            {
                WarnReceiveDrop(kind, sender, $"unreadable payload ({ex.GetType().Name})");
                return;
            }

            Dispatch(kind, sender, _receiveBuffer, length);
        }

        /// <summary>
        /// The host takes client-to-host kinds from remote clients only (its own messages are
        /// dispatched locally, never received); a client takes host-to-client kinds from the host only.
        /// </summary>
        private static bool AcceptsFrom(in BloodFXWireKind kind, NetworkManager network, ulong sender)
        {
            if (network.IsServer)
            {
                return kind.Allows(BloodFXWireDirection.ToServer)
                    && sender != NetworkManager.ServerClientId
                    && sender != network.LocalClientId;
            }

            return kind.Allows(BloodFXWireDirection.ToClients) && sender == NetworkManager.ServerClientId;
        }

        private static void Dispatch(in BloodFXWireKind kind, ulong sender, byte[] payload, int length)
        {
            if (!BloodFXWireReader.TryOpen(payload, length, kind.MaxPayloadBytes, kind.Schema, out BloodFXWireReader reader))
            {
                WarnReceiveDrop(kind, sender, "wrong schema byte or size");
                return;
            }

            if (kind.Index == BloodFXWire.Hello.Index)
            {
                OnHello(sender, ref reader);
                return;
            }

            if (kind.Index == BloodFXWire.HelloFeatures.Index)
            {
                OnHelloFeatures(sender, ref reader);
                return;
            }

            if (kind.Index == BloodFXWire.Policy.Index || kind.Index == BloodFXWire.PolicyV2.Index
                || kind.Index == BloodFXWire.PolicyV3.Index || kind.Index == BloodFXWire.PolicyV4.Index
                || kind.Index == BloodFXWire.PolicyV5.Index || kind.Index == BloodFXWire.PolicyV6.Index
                || kind.Index == BloodFXWire.PolicyV7.Index || kind.Index == BloodFXWire.PolicyV8.Index)
            {
                OnPolicy(sender, ref reader, kind);
                return;
            }

            BloodFXMessageHandler handler = FeatureHandlers[kind.Index];
            if (handler == null)
            {
                BloodFXBootstrap.Trace(TracePrefix + $"No handler for {kind.Name}; dropped a message from client {sender}.");
                return;
            }

            try
            {
                handler(sender, ref reader);
            }
            catch (Exception ex)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Handler for {kind.Name} failed on a message from client {sender}: "
                    + $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        private static void WarnReceiveDrop(in BloodFXWireKind kind, ulong sender, string reason)
        {
            string drop = $"Dropped {kind.Name} from client {sender}: {reason}.";
            if (ReceiveDropWarned[kind.Index])
            {
                BloodFXBootstrap.Trace(TracePrefix + drop);
                return;
            }

            ReceiveDropWarned[kind.Index] = true;
            BloodFXBootstrap.Log?.LogWarning(LogPrefix + drop + " Further drops of this kind are logged only with Debug Logging.");
        }

        // ------------------------------------------------------------------ send

        private static bool Send(NetworkManager network, in BloodFXWireKind kind, ulong clientId, byte[] payload, int length)
        {
            CustomMessagingManager messaging = network.CustomMessagingManager;
            if (messaging == null || network.ShutdownInProgress)
                return false;

            var writer = new FastBufferWriter(length, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(payload, length);
                messaging.SendNamedMessage(kind.Name, clientId, writer, DeliveryFor(kind));
                return true;
            }
            catch (Exception ex)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Sending {kind.Name} to client {clientId} failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static bool SendMany(
            NetworkManager network, in BloodFXWireKind kind, List<ulong> clientIds, byte[] payload, int length)
        {
            CustomMessagingManager messaging = network.CustomMessagingManager;
            if (messaging == null || network.ShutdownInProgress || !network.IsServer)
                return false;

            var writer = new FastBufferWriter(length, Allocator.Temp);
            try
            {
                writer.WriteBytesSafe(payload, length);
                messaging.SendNamedMessage(kind.Name, clientIds, writer, DeliveryFor(kind));
                return true;
            }
            catch (Exception ex)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Sending {kind.Name} to {clientIds.Count} client(s) failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
            finally
            {
                writer.Dispose();
            }
        }

        private static NetworkDelivery DeliveryFor(in BloodFXWireKind kind)
        {
            return kind.Fragmented ? NetworkDelivery.ReliableFragmentedSequenced : NetworkDelivery.ReliableSequenced;
        }

        private static bool TryGetFeatureKind(string wireName, out BloodFXWireKind kind)
        {
            if (!BloodFXWire.TryGetKind(wireName, out kind))
            {
                if (!_unknownNameWarned)
                {
                    _unknownNameWarned = true;
                    BloodFXBootstrap.Log?.LogWarning(LogPrefix + $"'{wireName}' is not a BloodFX wire name; ignored.");
                }

                return false;
            }

            if (BloodFXWire.IsControl(kind))
            {
                WarnSendRefusal(kind, "it is reserved for the handshake");
                return false;
            }

            return true;
        }

        private static bool TryGetSendableKind(
            string wireName, BloodFXWireDirection direction, byte[] payload, int length, out BloodFXWireKind kind)
        {
            if (!TryGetFeatureKind(wireName, out kind))
                return false;

            if (!kind.Allows(direction))
            {
                WarnSendRefusal(kind, $"it does not travel {direction}");
                return false;
            }

            if (!BloodFXWire.IsSendable(kind, payload, length))
            {
                WarnSendRefusal(
                    kind,
                    $"the payload ({length} bytes) must start with schema byte {kind.Schema} and stay within {kind.MaxPayloadBytes} bytes");
                return false;
            }

            return true;
        }

        private static bool RefusesWriter(string wireName, BloodFXWireWriter writer)
        {
            if (writer != null && !writer.Overflowed)
                return false;

            if (BloodFXWire.TryGetKind(wireName, out BloodFXWireKind kind))
                WarnSendRefusal(kind, writer == null ? "no writer was given" : "its writer overflowed");

            return true;
        }

        private static void WarnSendRefusal(in BloodFXWireKind kind, string reason)
        {
            if (SendRefusalWarned[kind.Index])
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Refused to send {kind.Name}: {reason}.");
                return;
            }

            SendRefusalWarned[kind.Index] = true;
            BloodFXBootstrap.Log?.LogWarning(LogPrefix + $"Refused to send {kind.Name}: {reason}.");
        }

        // ------------------------------------------------------------------ events

        private static void RaiseAll(Action handlers, string channel)
        {
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action)handler)();
                }
                catch (Exception ex)
                {
                    LogHandlerFailure(channel, handler, ex);
                }
            }
        }

        private static void RaiseClientReady(ulong clientId, BloodFXCapabilities capabilities)
        {
            Action<ulong, BloodFXCapabilities> handlers = ClientReady;
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<ulong, BloodFXCapabilities>)handler)(clientId, capabilities);
                }
                catch (Exception ex)
                {
                    LogHandlerFailure(nameof(ClientReady), handler, ex);
                }
            }
        }

        private static void RaiseClientLeft(ulong clientId)
        {
            Action<ulong> handlers = ClientLeft;
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<ulong>)handler)(clientId);
                }
                catch (Exception ex)
                {
                    LogHandlerFailure(nameof(ClientLeft), handler, ex);
                }
            }
        }

        private static void LogHandlerFailure(string channel, Delegate handler, Exception ex)
        {
            BloodFXBootstrap.Log?.LogWarning(
                LogPrefix + $"{channel} handler '{handler.Method.Name}' failed: {ex.GetType().Name}: {ex.Message}");
        }
    }
}
