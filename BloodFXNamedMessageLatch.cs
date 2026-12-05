namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The named-message registration rule, as pure arithmetic on two references (#1301). A local
    /// copy of Y4NGZCore's <c>NamedMessageLatch</c> (#435): BloodVFX ships without Y4NGZCore, so it
    /// cannot reference it. Plain BCL so the regression suite can execute it.
    /// </summary>
    internal static class BloodFXNamedMessageLatch
    {
        /// <summary>
        /// True when the handlers must be registered now: the session is not ending, there is a
        /// live messaging manager, and it is not the one they are already attached to.
        ///
        /// <para><b>Why the live messaging manager and not the NetworkManager (#435).</b> NGO builds
        /// a fresh <c>CustomMessagingManager</c> on every <c>StartHost</c>/<c>StartClient</c>,
        /// while <c>NetworkManager.Singleton</c> lives for the whole process. Comparing the
        /// NetworkManager answers "already registered" in the <em>second</em> lobby of a session,
        /// and every handler it guards silently stops receiving.</para>
        ///
        /// <para><b>Why <paramref name="sessionEnding"/>.</b> BloodFX unregisters on
        /// <c>GameNetworkManager.Disconnect</c>, but the dying session's manager stays live for a
        /// few frames while NGO shuts down. Without this gate the next driver tick would latch
        /// straight back onto it.</para>
        ///
        /// <para>Reference identity, not equality: two distinct managers must never compare equal,
        /// whatever a future NGO version does to <c>Equals</c>.</para>
        /// </summary>
        internal static bool ShouldRelatch(object liveMessagingManager, object latchedMessagingManager, bool sessionEnding)
        {
            return !sessionEnding
                && liveMessagingManager != null
                && !ReferenceEquals(liveMessagingManager, latchedMessagingManager);
        }
    }
}
