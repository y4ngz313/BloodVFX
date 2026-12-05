using HarmonyLib;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Session lifecycle for the BloodFX network core (#1301). Targets verified against the
    /// decompiled v81 Assembly-CSharp:
    ///
    ///   StartOfRound.Start             (StartOfRound.cs:872)      every peer, once per lobby after
    ///                                                              the scene loads: create the driver
    ///                                                              and latch the handlers.
    ///   GameNetworkManager.Disconnect  (GameNetworkManager.cs:713) the local peer leaves or the host
    ///                                                              closes: unregister before NGO
    ///                                                              shuts down.
    ///
    /// Joins and leaves are not patched: the host subscribes NGO's OnClientConnectedCallback and
    /// OnClientDisconnectCallback when its handlers latch (<see cref="BloodFXNet"/>). NGO raises the
    /// disconnect callback even for a client that left before StartOfRound.OnClientConnect added it
    /// to ClientPlayerList, where vanilla's OnClientDisconnect (StartOfRound.cs:1506) returns early
    /// and OnPlayerDC never runs, so a patch there would leave that client recorded as connected
    /// and silent, keeping gib deaths revoked for the rest of the session.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXNetPatches
    {
        [HarmonyPatch(typeof(StartOfRound), "Start")]
        [HarmonyPostfix]
        private static void StartOfRoundStartPostfix()
        {
            BloodFXRuntimeDriver.Ensure();
            BloodFXNet.EnsureRegistered();
        }

        // Prefix: Disconnect starts NetworkManager.Shutdown synchronously (via the first step of
        // DisconnectProcess, GameNetworkManager.cs:737-740), so unregistering first keeps the
        // handlers off a manager that is being torn down. isDisconnecting (set inside, line 717)
        // and ShutdownInProgress then stop the driver tick from latching straight back on.
        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPrefix]
        private static void DisconnectPrefix()
        {
            BloodFXNet.OnLocalDisconnect();
        }
    }
}
