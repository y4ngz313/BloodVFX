using System;
using Unity.Netcode;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>One named-message handler: the wire name and the delegate that reads it.</summary>
    internal readonly struct BloodFXNamedMessageHandler
    {
        internal readonly string MessageName;
        internal readonly CustomMessagingManager.HandleNamedMessageDelegate Handler;

        internal BloodFXNamedMessageHandler(string messageName, CustomMessagingManager.HandleNamedMessageDelegate handler)
        {
            MessageName = (messageName ?? string.Empty).Trim();
            Handler = handler;
        }

        internal bool IsValid => MessageName.Length > 0 && Handler != null;
    }

    /// <summary>
    /// The idempotency latch for BloodFX's NGO named-message handlers (#1301). A local copy of
    /// Y4NGZCore's <c>NamedMessageRegistration</c> (#435), which BloodVFX cannot reference because
    /// it ships without Y4NGZCore.
    ///
    /// <para><b>The bug this prevents (#435).</b> NGO builds a fresh
    /// <see cref="CustomMessagingManager"/> on every <c>StartHost</c>/<c>StartClient</c>, while
    /// <see cref="NetworkManager.Singleton"/> lives for the whole process. A guard keyed on the
    /// NetworkManager reports "already registered" in the second lobby of a session and every
    /// handler silently stops receiving. So the latch is on the messaging manager, and the previous
    /// manager's handlers are unregistered as the new one is latched.</para>
    ///
    /// <para>Main thread only, getters included: <see cref="IsRegistered"/> validates the latch
    /// against live NGO state and, when stale, releases it and raises
    /// <see cref="Unregistering"/>.</para>
    /// </summary>
    internal sealed class BloodFXNamedMessageRegistration
    {
        private readonly string _label;
        private readonly BloodFXNamedMessageHandler[] _handlers;

        private CustomMessagingManager _registeredMessaging;
        private NetworkManager _registeredNetworkManager;

        internal BloodFXNamedMessageRegistration(string label, params BloodFXNamedMessageHandler[] handlers)
        {
            _label = string.IsNullOrWhiteSpace(label) ? "named messages" : label.Trim();
            _handlers = handlers ?? Array.Empty<BloodFXNamedMessageHandler>();
        }

        /// <summary>
        /// Raised right after a fresh registration, with the NetworkManager the handlers are now
        /// attached under. Attach per-session subscriptions and reset per-session state here.
        /// </summary>
        internal event Action<NetworkManager> Registered;

        /// <summary>
        /// Raised just before the previous registration is dropped, with the NetworkManager it was
        /// attached under. Detach whatever <see cref="Registered"/> attached.
        /// </summary>
        internal event Action<NetworkManager> Unregistering;

        /// <summary>
        /// True only while the handlers are attached to the manager that is currently live. A
        /// stale latch (session ended, manager replaced or destroyed) is released here.
        /// </summary>
        internal bool IsRegistered => VerifyLatch();

        /// <summary>
        /// Registers the handlers unless they are already latched onto the live messaging manager
        /// or <paramref name="sessionEnding"/> is set, unregistering the previous manager's copies
        /// first. True only on the call that performed a fresh registration. Safe every frame.
        /// </summary>
        internal bool EnsureRegistered(bool sessionEnding)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsListening)
                return false;

            CustomMessagingManager messaging = network.CustomMessagingManager;
            if (!BloodFXNamedMessageLatch.ShouldRelatch(messaging, _registeredMessaging, sessionEnding))
                return false;

            DetachPrevious();

            try
            {
                for (int i = 0; i < _handlers.Length; i++)
                {
                    BloodFXNamedMessageHandler handler = _handlers[i];
                    if (!handler.IsValid)
                        continue;

                    messaging.RegisterNamedMessageHandler(handler.MessageName, handler.Handler);
                }

                _registeredMessaging = messaging;
                _registeredNetworkManager = network;
            }
            catch (Exception ex)
            {
                // Leave the latch clear so the next tick retries rather than trusting a partial
                // registration.
                _registeredMessaging = null;
                _registeredNetworkManager = null;
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] Registering '{_label}' failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }

            Raise(Registered, network, nameof(Registered));
            return true;
        }

        /// <summary>
        /// Unregisters the handlers and clears the latch, raising <see cref="Unregistering"/>
        /// first. Idempotent.
        /// </summary>
        internal void Detach()
        {
            DetachPrevious();
        }

        private bool VerifyLatch()
        {
            if (_registeredMessaging == null)
                return false;

            NetworkManager network = _registeredNetworkManager;

            // Unity fake-null: a destroyed NetworkManager compares equal to null here even though
            // the reference is non-null, which is exactly the case to catch.
            if (network == null || !network.IsListening
                || !ReferenceEquals(network.CustomMessagingManager, _registeredMessaging))
            {
                ReleaseStaleLatch();
                return false;
            }

            return true;
        }

        /// <summary>
        /// Drops a latch whose session has gone. Does not call UnregisterNamedMessageHandler: the
        /// manager it would call into is the torn-down one, whose handler table died with it.
        /// </summary>
        private void ReleaseStaleLatch()
        {
            NetworkManager previousNetwork = _registeredNetworkManager;
            _registeredMessaging = null;
            _registeredNetworkManager = null;

            // ReferenceEquals, not `!= null`: Unity's operator reports a destroyed manager as null,
            // and a destroyed manager is precisely when the consumer must hear Unregistering.
            if (!ReferenceEquals(previousNetwork, null))
                Raise(Unregistering, previousNetwork, nameof(Unregistering));
        }

        private void DetachPrevious()
        {
            if (_registeredMessaging == null && ReferenceEquals(_registeredNetworkManager, null))
                return;

            NetworkManager previousNetwork = _registeredNetworkManager;
            CustomMessagingManager previousMessaging = _registeredMessaging;
            _registeredMessaging = null;
            _registeredNetworkManager = null;

            if (!ReferenceEquals(previousNetwork, null))
                Raise(Unregistering, previousNetwork, nameof(Unregistering));

            if (previousMessaging == null)
                return;

            for (int i = 0; i < _handlers.Length; i++)
            {
                BloodFXNamedMessageHandler handler = _handlers[i];
                if (!handler.IsValid)
                    continue;

                try
                {
                    previousMessaging.UnregisterNamedMessageHandler(handler.MessageName);
                }
                catch
                {
                    // Expected when the old manager is already torn down. Not worth a line per rehost.
                }
            }
        }

        private void Raise(Action<NetworkManager> handlers, NetworkManager network, string channel)
        {
            Action<NetworkManager> snapshot = handlers;
            if (snapshot == null)
                return;

            foreach (Delegate handler in snapshot.GetInvocationList())
            {
                try
                {
                    ((Action<NetworkManager>)handler)(network);
                }
                catch (Exception ex)
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        $"[Y4NGZCompany.BloodFX] '{_label}' {channel} handler failed: {ex.GetType().Name}: {ex.Message}");
                }
            }
        }
    }
}
