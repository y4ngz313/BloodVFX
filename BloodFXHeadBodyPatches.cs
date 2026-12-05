using HarmonyLib;
using Unity.Netcode;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Round tally, removal and bag refusal of the grabbable heads (#1301). Targets verified
    /// against the decompiled v81 Assembly-CSharp (SOR = StartOfRound.cs, RM = RoundManager.cs,
    /// BB = BeltBagItem.cs):
    ///
    ///   StartOfRound.GetBodiesInShip (SOR:3058)            private; only caller the host's
    ///                                                       unloadSceneForAllPlayers (:3046), whose
    ///                                                       result every peer receives as
    ///                                                       EndOfGameClientRpc(bodiesInsured) (:3055)
    ///                                                       and charges in HUDManager.ApplyPenalty.
    ///   RoundManager.DespawnPropsAtEndOfRound (RM:1327)    server only (:1329); EndOfGame calls it
    ///                                                       (SOR:3243) after the tally, before
    ///                                                       ReviveDeadPlayers (:3278).
    ///   StartOfRound.ReviveDeadPlayers                     every peer; the host's heads go.
    ///   GameNetworkManager.Disconnect (GameNetworkManager.cs:713)  the local session ends.
    ///   BeltBagItem.TryAddObjectToBag (BB:103-114)        the bag owner's only way to add an item
    ///                                                       (from ItemInteractLeftRight :755-771).
    ///
    /// The per-slot leave goes through BloodFXGibPatches' OnPlayerDC postfix.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXHeadBodyPatches
    {
        // A bagged item is unparented and parked at (3000, -400, 3000) with isHeld false
        // (putObjectInBagAnimation, BB:238-256), where no ship check sees it, and vanilla marks bag
        // contents in the ship only inside DespawnPropsAtEndOfRound (RM:1357-1373), after the tally.
        // So a head stays out of bags, the way vanilla keeps scrap out at the same point (BB:766).
        // Skipping the method stops it before tryingAddToBag is set (:110) and before
        // TryAddObjectToBagServerRpc (:111): no bag state, sound, animation or RPC on any peer.
        // Every peer that can see a head has this patch: HeadBody is announced only after it applied.
        [HarmonyPatch(typeof(BeltBagItem), nameof(BeltBagItem.TryAddObjectToBag))]
        [HarmonyPrefix]
        private static bool TryAddObjectToBagPrefix(GrabbableObject gObject)
        {
            return !(gObject is BloodFXHeadBody);
        }

        [HarmonyPatch(typeof(StartOfRound), "GetBodiesInShip")]
        [HarmonyPostfix]
        private static void GetBodiesInShipPostfix(StartOfRound __instance, ref int __result)
        {
            if (__instance == null || !__instance.IsServer)
                return;

            __result += BloodFXHeadBodyHost.CountInsuredHeads(__instance);
        }

        [HarmonyPatch(typeof(RoundManager), nameof(RoundManager.DespawnPropsAtEndOfRound))]
        [HarmonyPostfix]
        private static void DespawnPropsAtEndOfRoundPostfix(RoundManager __instance)
        {
            if (__instance == null || !__instance.IsServer)
                return;

            BloodFXHeadBodyHost.OnRoundEnded();
        }

        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.ReviveDeadPlayers))]
        [HarmonyPostfix]
        private static void ReviveDeadPlayersPostfix()
        {
            BloodFXHeadBodyHost.OnAllRevived();
        }

        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPrefix]
        private static void DisconnectPrefix()
        {
            BloodFXHeadBodyHost.OnSessionEnded();
        }
    }

    /// <summary>
    /// Registers the head's prefab handler on every peer before any session (#1301), the way the
    /// repo's runtime item prefabs register in a GameNetworkManager.Start postfix
    /// (GameNetworkManager.cs:274). Applied only after <see cref="BloodFXHeadBodyPatches"/> held.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXHeadBodyRegistrationPatches
    {
        [HarmonyPatch(typeof(GameNetworkManager), "Start")]
        [HarmonyPostfix]
        private static void GameNetworkManagerStartPostfix(GameNetworkManager __instance)
        {
            NetworkManager manager = __instance != null ? __instance.GetComponent<NetworkManager>() : null;
            BloodFXHeadBodyPrefab.EnsureRegistered(manager != null ? manager : NetworkManager.Singleton);
        }
    }
}
