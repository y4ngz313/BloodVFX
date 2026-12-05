using GameNetcodeStuff;
using HarmonyLib;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Owner footstep contacts for bloody footprints (#1301). Target verified against the decompiled
    /// v81 Assembly-CSharp (GameNetcodeStuff/PlayerControllerB.cs = PCB):
    ///
    ///   PlayFootstepLocal (PCB:4370-4385)  animation event on the owner's body animator
    ///                                      (PlayerAnimationEvents.cs:8-16); its guard
    ///                                      (!isClimbingLadder && !inSpecialInteractAnimation &&
    ///                                      IsOwner && isPlayerControlled) passes on the owner only.
    ///
    /// PlayFootstepServer (PCB:4353-4368), the observers' twin, is deliberately not patched:
    /// observers have no real grounded, jump or fall state, and they show only host-relayed prints.
    /// Registered by <see cref="BloodFXFootprints.Initialize"/>.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXFootprintPatches
    {
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.PlayFootstepLocal))]
        [HarmonyPostfix]
        private static void PlayFootstepLocalPostfix(PlayerControllerB __instance)
        {
            BloodFXFootprints.OnOwnerFootstep(__instance);
        }
    }
}
