using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Gib deaths and per-slot cleanup (#1301). Targets verified against the decompiled v81
    /// Assembly-CSharp (PCB = GameNetcodeStuff/PlayerControllerB.cs, SOR = StartOfRound.cs):
    ///
    ///   PlayerControllerB.KillPlayer (PCB:6754)          owner only past its guard (6756). It turns
    ///                                                     spawnBody false into deathAnimation -1
    ///                                                     (6764-6767), skips the owner's own body
    ///                                                     (6803-6807), sends spawnBody and the drop
    ///                                                     override in KillPlayerServerRpc (6823) and,
    ///                                                     with the override, drops the held items on
    ///                                                     every peer (6829-6832, the CadaverBloomAI:279
    ///                                                     shape) instead of the server despawning them.
    ///   PlayerControllerB.KillPlayerClientRpc (PCB:6913)  on the host, a send stage (6920-6932) and an
    ///                                                     execute stage (6933-6988); placeOfDeath is set
    ///                                                     at 6971 and isPlayerDead at 6974, before the
    ///                                                     postfix runs.
    ///   StartOfRound.OnPlayerDC (SOR:1612)                every peer, for the slot that left (the host
    ///                                                     directly, clients via OnClientDisconnectClientRpc).
    ///   StartOfRound.OnClientConnect (SOR:1688)           host only; hands the joiner a free slot (1709)
    ///                                                     and maps it in ClientPlayerList (1734).
    ///
    /// Revive (StartOfRound.ReviveDeadPlayers), the ship reaching orbit (ShipHasLeft) and disconnect
    /// reach the gib state through <c>BloodFXNet.RoundCleared</c>, which the round clear path raises.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXGibPatches
    {
        // Low priority: another mod's prefix that edits spawnBody or the cause runs first, so the
        // decision is taken on the arguments KillPlayer will actually use. A death the caller asked
        // to leave a body may be gibbed by its cause or its killer's rule; a vanilla no-body death
        // is considered only when a killer tagged it (#1414), and only a kind that needs no body
        // could take it.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.KillPlayer))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        private static void KillPlayerPrefix(
            PlayerControllerB __instance,
            Vector3 bodyVelocity,
            ref bool spawnBody,
            CauseOfDeath causeOfDeath,
            ref int deathAnimation,
            ref bool setOverrideDropItems,
            out BloodFXGibClaim? __state)
        {
            __state = null;
            if (__instance == null)
                return;

            // The owner's next KillPlayer consumes its own slot's pending source whatever happens
            // to it, so a tag never outlives the kill it was set for, and another victim's tag (the
            // host player's or a debug dummy's) is never taken.
            BloodFXGibPendingSource pending = default;
            bool hasPending = __instance.IsOwner && BloodFXGibPending.TryConsume((int)__instance.playerClientId, Time.frameCount, out pending);

            // Vanilla's guard (PCB:6756): anything else returns from KillPlayer without a death.
            if (!__instance.IsOwner || __instance.isPlayerDead || !__instance.AllowPlayerDeath())
                return;

            // The owner counts its death here, before KillPlayer spawns its corpse (PCB:6806); every
            // other machine counts it in KillPlayerClientRpcPrefix. A later prefix that skips
            // KillPlayer leaves a count with no death, which only drops the living player's waiting
            // messages of earlier deaths: counts are only compared by order.
            BloodFXGibPartialNetwork.NoteDeath((int)__instance.playerClientId);

            if (!spawnBody && !hasPending)
                return;

            long prefixStart = BloodFXGibFrameCost.Begin();
            if (!BloodFXGibNetwork.TryBeginOwnerGib(
                    __instance, bodyVelocity, causeOfDeath, spawnBody, deathAnimation, pending, out BloodFXGibClaim claim,
                    out IBloodFXGibKindHandler handler, out uint rollSeed, out BloodFXGibLimbs partialLimbs, out BloodFXGibVec3 limbAim,
                    out bool crush))
            {
                BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Prefix, prefixStart);
                return;
            }

            var args = new BloodFXGibKillArgs
            {
                SpawnBody = spawnBody,
                DeathAnimation = deathAnimation,
                SetOverrideDropItems = setOverrideDropItems,
                RollSeed = rollSeed,
                PartialLimbs = partialLimbs,
                LimbAim = limbAim,
                Crush = crush
            };
            handler.ApplyOwner(ref args);
            spawnBody = args.SpawnBody;
            deathAnimation = args.DeathAnimation;
            setOverrideDropItems = args.SetOverrideDropItems;
            __state = claim;
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Prefix, prefixStart);
        }

        // The claim goes only for a death this very call made: alive at the prefix, dead now.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.KillPlayer))]
        [HarmonyPostfix]
        private static void KillPlayerPostfix(PlayerControllerB __instance, ref BloodFXGibClaim? __state)
        {
            if (!__state.HasValue || __instance == null || !__instance.isPlayerDead)
                return;

            long claimStart = BloodFXGibFrameCost.Begin();
            BloodFXGibNetwork.SendOwnerClaim(__state.Value);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Claim, claimStart);
        }

        // The stage must be read here: the RPC body resets it to Send before returning (PCB:6937).
        // Every machine but the owner counts the slot's death here, before its execute stage spawns
        // the corpse (PCB:6963-6965), holds its pool (BloodFXPatches' postfix) or queues its
        // message; the owner counted it in KillPlayerPrefix. With the stage unreadable the host
        // counts a non-owner's death in the send stage too; NGO runs the host's own execute stage
        // inside the send stage's __endSendClientRpc, so both counts come before anything of that
        // death reads them.
        [HarmonyPatch(typeof(PlayerControllerB), "KillPlayerClientRpc")]
        [HarmonyPrefix]
        private static void KillPlayerClientRpcPrefix(PlayerControllerB __instance, int playerId, out bool __state)
        {
            bool executing = __instance != null && BloodFXRpcStage.IsExecuting(__instance);
            if (executing && !__instance.IsOwner)
                BloodFXGibPartialNetwork.NoteDeath(playerId);

            __state = executing && BloodFXNet.IsHost;
        }

        // Host only, execute stage only: the death record a claim must match, with or without its
        // body (#1414 S2: the partial kinds keep it).
        [HarmonyPatch(typeof(PlayerControllerB), "KillPlayerClientRpc")]
        [HarmonyPostfix]
        private static void KillPlayerClientRpcPostfix(int playerId, bool spawnBody, int causeOfDeath, bool __state)
        {
            if (!__state)
                return;

            long observedStart = BloodFXGibFrameCost.Begin();
            BloodFXGibNetwork.OnHostObservedDeath(playerId, causeOfDeath, spawnBody);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Claim, observedStart);
        }

        // A leaving player's slot may be taken by a joiner (lobby mods): its wounds, finisher and
        // creature channels, gib records and grabbable head must not pass on. Wounds are keyed on
        // the player object, as ResetPlayerBloodObjects clears them.
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.OnPlayerDC))]
        [HarmonyPostfix]
        private static void OnPlayerDCPostfix(StartOfRound __instance, int playerObjectNumber)
        {
            if (__instance == null || __instance.allPlayerScripts == null)
                return;
            if (playerObjectNumber < 0 || playerObjectNumber >= __instance.allPlayerScripts.Length)
                return;

            PlayerControllerB player = __instance.allPlayerScripts[playerObjectNumber];
            if (player != null)
            {
                int playerKey = player.GetInstanceID();
                BloodFXDecalRegistry.ClearBody(playerKey);
                BloodFXDecalRegistry.ClearSupplementalBodyChannels(playerKey);
            }

            BloodFXGibNetwork.OnSlotDisconnected(playerObjectNumber);
            BloodFXHeadBodyHost.OnSlotDisconnected(playerObjectNumber);
        }

        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.OnClientConnect))]
        [HarmonyPostfix]
        private static void OnClientConnectPostfix(StartOfRound __instance, ulong clientId)
        {
            if (__instance == null || !__instance.IsServer || __instance.ClientPlayerList == null)
                return;

            if (__instance.ClientPlayerList.TryGetValue(clientId, out int slot))
                BloodFXGibNetwork.OnSlotReassigned(slot);
        }
    }
}
