using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>How a Hello changed the registry. <c>BloodFXNet</c> raises ClientReady unless Unchanged.</summary>
    internal enum BloodFXAnnounceResult
    {
        Added,
        Changed,
        Unchanged
    }

    /// <summary>The first reason the connected peers do not all have a capability.</summary>
    internal enum BloodFXPeerGap
    {
        None,

        /// <summary>A connected client has not announced (vanilla, BloodVFX 1.0.0, BloodFX disabled, or still loading).</summary>
        Silent,

        /// <summary>A connected client announced a protocol other than <see cref="BloodFXHello.ProtocolV1"/>.</summary>
        ProtocolMismatch,

        /// <summary>A connected client announced protocol 1 without the required capability bit.</summary>
        MissingCapability
    }

    /// <summary>One announced peer as the host last heard it.</summary>
    internal readonly struct BloodFXPeerInfo
    {
        internal readonly ulong ClientId;
        internal readonly byte Protocol;
        internal readonly BloodFXCapabilities Capabilities;
        internal readonly string PluginVersion;

        internal BloodFXPeerInfo(ulong clientId, in BloodFXHello hello)
        {
            ClientId = clientId;
            Protocol = hello.Protocol;
            Capabilities = hello.Capabilities;
            PluginVersion = hello.PluginVersion ?? string.Empty;
        }

        internal bool IsCompatible => Protocol == BloodFXHello.ProtocolV1;

        /// <summary>Protocol 1 and every bit of <paramref name="required"/>. <c>None</c> asks only for protocol 1.</summary>
        internal bool Has(BloodFXCapabilities required)
        {
            return IsCompatible && (Capabilities & required) == required;
        }
    }

    /// <summary>
    /// Host-side record of which connected clients announced what, keyed by NGO client id (#1301).
    /// Plain BCL.
    ///
    /// <para>"Connected" and "announced" are tracked separately on purpose: the policy must stay
    /// revoked for a client that is connected but silent, and a Hello always implies the sender is
    /// connected. The host's own client id is never a member: the host does not announce to itself
    /// and is not a recipient.</para>
    ///
    /// <para>Order is connection order, so recipient lists and the reported gap are deterministic.</para>
    ///
    /// <para>Feature bits (<see cref="BloodFXHelloFeatures"/>, #1571) are kept apart from the Hello:
    /// a client that never sent them (any build before #1571 Track B) has none, and a later Hello
    /// does not clear them.</para>
    /// </summary>
    internal sealed class BloodFXCapabilityRegistry
    {
        private readonly List<ulong> _connected = new List<ulong>();
        private readonly Dictionary<ulong, BloodFXPeerInfo> _announced = new Dictionary<ulong, BloodFXPeerInfo>();
        private readonly Dictionary<ulong, BloodFXFeatures> _features = new Dictionary<ulong, BloodFXFeatures>();
        private ulong _hostClientId;

        internal int ConnectedCount => _connected.Count;

        internal int AnnouncedCount => _announced.Count;

        /// <summary>Empties the registry for a new session hosted as <paramref name="hostClientId"/>.</summary>
        internal void Reset(ulong hostClientId)
        {
            _hostClientId = hostClientId;
            _connected.Clear();
            _announced.Clear();
            _features.Clear();
        }

        internal bool IsConnected(ulong clientId)
        {
            return _connected.Contains(clientId);
        }

        /// <summary>Adds a connected, not-yet-announced client. False for the host or a known client.</summary>
        internal bool MarkConnected(ulong clientId)
        {
            if (clientId == _hostClientId || _connected.Contains(clientId))
                return false;

            _connected.Add(clientId);
            return true;
        }

        /// <summary>
        /// Records (or replaces) a client's Hello and marks it connected. The host's own id is
        /// ignored and reported as <see cref="BloodFXAnnounceResult.Unchanged"/>.
        /// </summary>
        internal BloodFXAnnounceResult Announce(ulong clientId, in BloodFXHello hello)
        {
            if (clientId == _hostClientId)
                return BloodFXAnnounceResult.Unchanged;

            MarkConnected(clientId);

            var info = new BloodFXPeerInfo(clientId, hello);
            if (!_announced.TryGetValue(clientId, out BloodFXPeerInfo previous))
            {
                _announced[clientId] = info;
                return BloodFXAnnounceResult.Added;
            }

            _announced[clientId] = info;
            bool same = previous.Protocol == info.Protocol
                && previous.Capabilities == info.Capabilities
                && string.Equals(previous.PluginVersion, info.PluginVersion, System.StringComparison.Ordinal);
            return same ? BloodFXAnnounceResult.Unchanged : BloodFXAnnounceResult.Changed;
        }

        /// <summary>
        /// Records (or replaces) the feature bits a client announced. The host's own id is ignored.
        /// True when the client's bits changed.
        /// </summary>
        internal bool AnnounceFeatures(ulong clientId, BloodFXFeatures features)
        {
            if (clientId == _hostClientId)
                return false;

            bool known = _features.TryGetValue(clientId, out BloodFXFeatures previous);
            _features[clientId] = features;
            return !known || previous != features;
        }

        /// <summary>The feature bits <paramref name="clientId"/> announced; None when it sent none.</summary>
        internal BloodFXFeatures FeaturesOf(ulong clientId)
        {
            return _features.TryGetValue(clientId, out BloodFXFeatures features) ? features : BloodFXFeatures.None;
        }

        /// <summary>Forgets a client entirely. True when it was connected or announced.</summary>
        internal bool Remove(ulong clientId)
        {
            bool wasConnected = _connected.Remove(clientId);
            bool wasAnnounced = _announced.Remove(clientId);
            _features.Remove(clientId);
            return wasConnected || wasAnnounced;
        }

        internal bool TryGet(ulong clientId, out BloodFXPeerInfo info)
        {
            return _announced.TryGetValue(clientId, out info);
        }

        /// <summary>
        /// The first connected client that does not have <paramref name="required"/> under protocol 1,
        /// or <see cref="BloodFXPeerGap.None"/> when every connected client has it (vacuously true
        /// with no clients).
        /// </summary>
        internal BloodFXPeerGap FindGap(BloodFXCapabilities required, out ulong clientId)
        {
            for (int i = 0; i < _connected.Count; i++)
            {
                ulong id = _connected[i];
                clientId = id;
                if (!_announced.TryGetValue(id, out BloodFXPeerInfo info))
                    return BloodFXPeerGap.Silent;
                if (!info.IsCompatible)
                    return BloodFXPeerGap.ProtocolMismatch;
                if (!info.Has(required))
                    return BloodFXPeerGap.MissingCapability;
            }

            clientId = 0;
            return BloodFXPeerGap.None;
        }

        /// <summary>
        /// True when some connected client did not announce every bit of <paramref name="required"/>
        /// (a client that sent no feature bits has none); <paramref name="clientId"/> is the first
        /// such client. False with no clients.
        /// </summary>
        internal bool FindFeatureGap(BloodFXFeatures required, out ulong clientId)
        {
            for (int i = 0; i < _connected.Count; i++)
            {
                ulong id = _connected[i];
                if ((FeaturesOf(id) & required) != required)
                {
                    clientId = id;
                    return true;
                }
            }

            clientId = 0;
            return false;
        }

        /// <summary>
        /// True when any client in the registry or in <paramref name="ngoConnectedClientIds"/>
        /// (other than <paramref name="hostClientId"/>) has not announced every bit of
        /// <paramref name="required"/>. Covers joiners already approved by NGO while still syncing
        /// their scene before <c>OnClientConnectedCallback</c> runs (mirroring
        /// <see cref="BloodFXHeadBodyRules.SpawnGap"/>).
        /// </summary>
        internal bool FindFeatureGap(
            BloodFXFeatures required,
            IReadOnlyList<ulong> ngoConnectedClientIds,
            ulong hostClientId,
            out ulong clientId)
        {
            if (FindFeatureGap(required, out clientId))
                return true;

            if (ngoConnectedClientIds != null)
            {
                for (int i = 0; i < ngoConnectedClientIds.Count; i++)
                {
                    ulong id = ngoConnectedClientIds[i];
                    if (id == hostClientId)
                        continue;

                    if ((FeaturesOf(id) & required) != required)
                    {
                        clientId = id;
                        return true;
                    }
                }
            }

            clientId = 0;
            return false;
        }

        /// <summary>
        /// Appends every connected client that announced, whatever its protocol, to
        /// <paramref name="having"/> when it has <paramref name="required"/> under protocol 1 and to
        /// <paramref name="lacking"/> otherwise (#1414: the Policy.v2 and Policy.v1 recipients).
        /// </summary>
        internal void PartitionAnnounced(BloodFXCapabilities required, List<ulong> lacking, List<ulong> having)
        {
            for (int i = 0; i < _connected.Count; i++)
            {
                ulong id = _connected[i];
                if (!_announced.TryGetValue(id, out BloodFXPeerInfo info))
                    continue;

                if (info.Has(required))
                    having.Add(id);
                else
                    lacking.Add(id);
            }
        }

        /// <summary>
        /// Appends every connected client that announced protocol 1 with every bit of
        /// <paramref name="required"/>, except <paramref name="except"/>. Feature broadcast recipients.
        /// </summary>
        internal void CollectCapable(BloodFXCapabilities required, ulong? except, List<ulong> into)
        {
            for (int i = 0; i < _connected.Count; i++)
            {
                ulong id = _connected[i];
                if (except.HasValue && except.Value == id)
                    continue;

                if (_announced.TryGetValue(id, out BloodFXPeerInfo info) && info.Has(required))
                    into.Add(id);
            }
        }

        /// <summary>
        /// <see cref="CollectCapable(BloodFXCapabilities, ulong?, List{ulong})"/>, keeping only the
        /// clients that also announced every bit of <paramref name="features"/>.
        /// </summary>
        internal void CollectCapable(BloodFXCapabilities required, BloodFXFeatures features, ulong? except, List<ulong> into)
        {
            for (int i = 0; i < _connected.Count; i++)
            {
                ulong id = _connected[i];
                if (except.HasValue && except.Value == id)
                    continue;

                if (_announced.TryGetValue(id, out BloodFXPeerInfo info) && info.Has(required) && (FeaturesOf(id) & features) == features)
                    into.Add(id);
            }
        }
    }
}
