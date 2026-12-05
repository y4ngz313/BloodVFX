using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Network rules of the grabbable head (#1301): its prefab hash, which peers may be shown a
    /// head, when the host may spawn one, and the per-NetworkManager registration latch. Plain BCL
    /// so the regression suite executes the same decisions the Unity side takes.
    /// </summary>
    internal static class BloodFXHeadBodyRules
    {
        internal const string PrefabName = "BloodFX_HeadBody";

        /// <summary>What a peer must announce to be shown heads: it draws them from its gib kit.</summary>
        internal const BloodFXCapabilities Required = BloodFXCapabilities.Gib | BloodFXCapabilities.HeadBody;

        /// <summary>
        /// The head's <c>GlobalObjectIdHash</c>: the first four bytes of MD5("<paramref name="pluginGuid"/>.<paramref name="prefabName"/>"),
        /// little-endian, the SpareBattery scheme. Every peer computes the same value without
        /// coordination. Never 0, which NGO reads as "no hash".
        /// </summary>
        internal static uint StableHash(string pluginGuid, string prefabName)
        {
            byte[] digest;
            using (MD5 md5 = MD5.Create())
                digest = md5.ComputeHash(Encoding.UTF8.GetBytes(pluginGuid + "." + prefabName));

            uint hash = digest[0] | ((uint)digest[1] << 8) | ((uint)digest[2] << 16) | ((uint)digest[3] << 24);
            return hash != 0u ? hash : 1u;
        }

        /// <summary>
        /// The host may spawn a head only when every connected client can be shown it: a head hidden
        /// from one peer would leave vanilla's grab, drop and carry RPCs pointing at an object that
        /// peer does not have. <see cref="BloodFXPeerGap.None"/> when allowed.
        ///
        /// <para>Two views of "connected": the registry's (BloodFXNet marks a client on NGO's
        /// <c>OnClientConnectedCallback</c>, which the server raises only at the joiner's
        /// SynchronizeComplete, NetworkSceneManager.cs:1318-1320) and NGO's own
        /// <paramref name="ngoConnectedClientIds"/> (<c>NetworkManager.ConnectedClientsIds</c>, filled
        /// at approval by NetworkConnectionManager.AddClient :617-625). A joiner still syncing its
        /// scene is only in the second, and is a gap until it announces. The host's own id
        /// (<paramref name="hostClientId"/>) is never a gap.</para>
        /// </summary>
        internal static BloodFXPeerGap SpawnGap(
            BloodFXCapabilityRegistry peers, IReadOnlyList<ulong> ngoConnectedClientIds, ulong hostClientId, out ulong clientId)
        {
            BloodFXPeerGap gap = peers.FindGap(Required, out clientId);
            if (gap != BloodFXPeerGap.None || ngoConnectedClientIds == null)
                return gap;

            for (int i = 0; i < ngoConnectedClientIds.Count; i++)
            {
                ulong id = ngoConnectedClientIds[i];
                if (id == hostClientId)
                    continue;

                clientId = id;
                if (!peers.TryGet(id, out BloodFXPeerInfo info))
                    return BloodFXPeerGap.Silent;
                if (!info.IsCompatible)
                    return BloodFXPeerGap.ProtocolMismatch;
                if (!info.Has(Required))
                    return BloodFXPeerGap.MissingCapability;
            }

            clientId = 0;
            return BloodFXPeerGap.None;
        }

        /// <summary>
        /// <c>NetworkObject.CheckObjectVisibility</c> for heads: the host, or a client that announced
        /// protocol 1 with <see cref="Required"/>. A vanilla or silent client never receives the
        /// object, because it has no handler to build it with. A <paramref name="noPickup"/> head
        /// also needs <see cref="BloodFXFeatures.HeadBodyNoPickup"/>: an older head-capable build
        /// would refuse its tag and leave an invisible head anyone can grab.
        /// </summary>
        internal static bool IsVisibleTo(ulong clientId, ulong hostClientId, BloodFXCapabilityRegistry peers, bool noPickup)
        {
            if (clientId == hostClientId)
                return true;

            return peers != null && peers.TryGet(clientId, out BloodFXPeerInfo info) && info.Has(Required)
                && HonoursPickup(peers.FeaturesOf(clientId), noPickup);
        }

        /// <summary>
        /// A client that just announced <paramref name="announced"/> and <paramref name="features"/>
        /// gets every live head it cannot see yet (a joiner's scene sync ran before its Hello, so it
        /// was not an observer then), under the rule of <see cref="IsVisibleTo"/>.
        /// </summary>
        internal static bool ShouldShowOnReady(BloodFXCapabilities announced, BloodFXFeatures features, bool noPickup, bool alreadyVisible)
        {
            return !alreadyVisible && (announced & Required) == Required && HonoursPickup(features, noPickup);
        }

        private static bool HonoursPickup(BloodFXFeatures features, bool noPickup)
        {
            return !noPickup || (features & BloodFXFeatures.HeadBodyNoPickup) != 0;
        }
    }

    /// <summary>
    /// The head's prefab handler goes onto each NetworkManager instance once (#1301). NGO keeps a
    /// manager's prefab handler for the manager's lifetime, across sessions, so one registration per
    /// instance is enough and a second one would be refused by NGO anyway. Reference identity, as in
    /// <see cref="BloodFXNamedMessageLatch"/>. Plain BCL.
    /// </summary>
    internal sealed class BloodFXHeadBodyRegistrationLatch
    {
        private object _registeredOn;

        /// <summary>True when <paramref name="manager"/> exists and is not the instance already registered.</summary>
        internal bool ShouldRegister(object manager)
        {
            return manager != null && !ReferenceEquals(manager, _registeredOn);
        }

        internal void MarkRegistered(object manager)
        {
            _registeredOn = manager;
        }

        internal bool IsRegisteredOn(object manager)
        {
            return manager != null && ReferenceEquals(manager, _registeredOn);
        }
    }
}
