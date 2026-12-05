using System;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Every damage/death path the blood system reacts to. Targets were verified against the
    /// shipped Assembly-CSharp (v81, decompiled GameNetcodeStuff/PlayerControllerB.cs = PCB):
    ///
    ///   DamagePlayer (PCB:1088)              owner only  (early-returns unless IsOwner)
    ///   DamageOnOtherClients (PCB:1294)      observers   (execute stage of DamagePlayerClientRpc, PCB:1286-1290)
    ///   MakeCriticallyInjuredClientRpc       every client (PCB:1471; the hit that first drops a player
    ///                                        below 10 health sends this instead, PCB:1111-1115)
    ///   DamagePlayerFromOtherClientClientRpc every client (PCB:8175; carries hitDirection)
    ///   KillPlayerClientRpc (PCB:6913)       every client
    ///   SpawnDeadBody (PCB:6991)             owner inline in KillPlayer (PCB:6806), others in
    ///                                        KillPlayerClientRpc (PCB:6963-6965)
    ///
    /// #1301: one canonical wound source per machine, so one hit is one wound. The owner's wound
    /// comes from DamagePlayer (the health it actually lost), everyone else's from
    /// DamageOnOtherClients, or from MakeCriticallyInjuredClientRpc for the hit that sends no
    /// DamagePlayerClientRpc. The player-vs-player RPC only lends its direction and a burst.
    ///
    /// RPC methods run on the host twice, in the send stage and then the execute stage; the RPC
    /// patches act on the execute stage only (<see cref="BloodFXRpcStage"/>).
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXPatches
    {
        // Owner-side damage from every source that routes through DamagePlayer. The prefix records
        // health so the postfix sees what was actually lost: vanilla clamps a non-critical hit to
        // leave 5 health (PCB:1094-1101), so the requested damage overstates it.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayer))]
        [HarmonyPrefix]
        private static void DamagePlayerPrefix(PlayerControllerB __instance, out int __state)
        {
            __state = __instance != null ? __instance.health : 0;
        }

        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayer))]
        [HarmonyPostfix]
        private static void DamagePlayerPostfix(PlayerControllerB __instance, Vector3 force, int __state)
        {
            if (__instance == null)
                return;

            int lost = __state - __instance.health;
            if (lost <= 0)
                return;

            BloodFXDirector.OnPlayerDamaged(__instance, lost, force, "owner");
        }

        // Remote observers of an owner-side hit (the host included when it is not the owner).
        // Private; called only from DamagePlayerClientRpc's execute stage, so this never
        // double-fires on the host. The owner also executes that RPC and is skipped here: its
        // wound already came from DamagePlayer.
        [HarmonyPatch(typeof(PlayerControllerB), "DamageOnOtherClients")]
        [HarmonyPostfix]
        private static void DamageOnOtherClientsPostfix(PlayerControllerB __instance, int damageNumber)
        {
            if (__instance == null || __instance.IsOwner)
                return;

            BloodFXDirector.OnPlayerDamaged(__instance, damageNumber, Vector3.zero, "observer");
        }

        // Damage handed to the observer wound for the critical hit: the medium tier, so it gets the
        // ordinary wound and burst. Observers never learn how much that hit took (vanilla sends them
        // no health for it).
        private const int CriticalHitObserverDamage = 20;

        // The hit that first drops a living player below 10 health never sends DamagePlayerClientRpc:
        // vanilla calls MakeCriticallyInjured(true) in its place (PCB:1111-1115, the only enable=true
        // caller), so this ClientRpc is the only trace of that hit an observer gets. The prefix arms
        // the wound on the execute stage, on a non-owner, while the player is not yet critically
        // injured: the body (PCB:1486) is what makes it so. The wound gate's duplicate window stays
        // the backstop should a DamagePlayerClientRpc for the same hit arrive too.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.MakeCriticallyInjuredClientRpc))]
        [HarmonyPrefix]
        private static void MakeCriticallyInjuredClientRpcPrefix(PlayerControllerB __instance, out bool __state)
        {
            __state = __instance != null
                && !__instance.IsOwner
                && !__instance.criticallyInjured
                && BloodFXRpcStage.IsExecuting(__instance);
        }

        // No direction of its own: OnPlayerDamaged takes a stashed player-vs-player direction if one
        // is waiting.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.MakeCriticallyInjuredClientRpc))]
        [HarmonyPostfix]
        private static void MakeCriticallyInjuredClientRpcPostfix(PlayerControllerB __instance, bool __state)
        {
            if (!__state || __instance == null || !__instance.criticallyInjured)
                return;

            if (BloodFXDirector.IsHealReassert(__instance))
            {
                BloodFXBootstrap.Trace(
                    $"observer-critical SKIPPED (re-assert after heal) player='{BloodFXDecalSurfaces.SafeName(__instance)}'.");
                return;
            }

            BloodFXDirector.OnPlayerDamaged(__instance, CriticalHitObserverDamage, Vector3.zero, "observer-critical");
        }

        // A heal followed at once by a critical-injury re-assert (another mod restoring vanilla
        // critical injury after HealClientRpc cleared it on non-owners, PCB:1540-1541) is not a hit.
        // Stamp the heal on the execute stage, on a non-owner, so the observer-critical postfix
        // above can tell the two apart.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.HealClientRpc))]
        [HarmonyPrefix]
        private static void HealClientRpcPrefix(PlayerControllerB __instance, out bool __state)
        {
            __state = __instance != null
                && !__instance.IsOwner
                && BloodFXRpcStage.IsExecuting(__instance);
        }

        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.HealClientRpc))]
        [HarmonyPostfix]
        private static void HealClientRpcPostfix(PlayerControllerB __instance, bool __state)
        {
            if (__state)
                BloodFXDirector.MarkHealed(__instance);
        }

        // Player-vs-player and IHittable melee, the only vanilla damage path that carries a
        // direction. The prefix stashes it for this machine's canonical wound: the owner's inner
        // DamagePlayer (PCB:8211, inside this execute stage) or an observer's DamageOnOtherClients
        // (MakeCriticallyInjuredClientRpc for a hit that makes the player critically injured) one
        // round trip later. On the host the server half of DamagePlayerFromOtherClientServerRpc
        // first enters this method in its send stage (PCB:8168-8169), which is ignored.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayerFromOtherClientClientRpc))]
        [HarmonyPrefix]
        private static void DamageFromOtherClientPrefix(
            PlayerControllerB __instance,
            Vector3 hitDirection,
            out bool __state)
        {
            __state = __instance != null && BloodFXRpcStage.IsExecuting(__instance);
            if (__state)
                BloodFXDirector.StashHitDirection(__instance, hitDirection);
        }

        // Burst only, never a wound. Vanilla returns before any damage when AllowPlayerDeath() is
        // false (PCB:8197), so no blood either.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DamagePlayerFromOtherClientClientRpc))]
        [HarmonyPostfix]
        private static void DamageFromOtherClientPostfix(
            PlayerControllerB __instance,
            int damageAmount,
            Vector3 hitDirection,
            bool __state)
        {
            if (!__state || __instance == null || !__instance.AllowPlayerDeath())
                return;

            BloodFXDirector.OnPlayerHitCosmetic(__instance, damageAmount, hitDirection, "fromOtherClient");
        }

        // Death, on every client. Execute stage only: on the host the send stage runs first, before
        // the host has spawned a non-owner's corpse (PCB:6920-6936).
        [HarmonyPatch(typeof(PlayerControllerB), "KillPlayerClientRpc")]
        [HarmonyPrefix]
        private static void KillPlayerClientRpcPrefix(PlayerControllerB __instance, out bool __state)
        {
            __state = __instance != null && BloodFXRpcStage.IsExecuting(__instance);
        }

        [HarmonyPatch(typeof(PlayerControllerB), "KillPlayerClientRpc")]
        [HarmonyPostfix]
        private static void KillPlayerClientRpcPostfix(int playerId, bool spawnBody, Vector3 bodyVelocity, bool __state)
        {
            if (!__state)
                return;

            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null)
                return;
            if (playerId < 0 || playerId >= round.allPlayerScripts.Length)
                return;

            long burstStart = BloodFXGibFrameCost.Begin();
            BloodFXDirector.OnPlayerKilled(round.allPlayerScripts[playerId], bodyVelocity, spawnBody);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.DeathBurst, burstStart);
        }

        // The corpse exists from here (deadBody is set at PCB:7031). Every vanilla caller passes the
        // dying player as both the instance and deadPlayerController (PCB:6806, PCB:6965,
        // CadaverBloomAI.cs:616); a mod that spawns a body for another player id from someone else's
        // controller must not move that controller's live wounds.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.SpawnDeadBody))]
        [HarmonyPostfix]
        private static void SpawnDeadBodyPostfix(PlayerControllerB __instance, int playerId)
        {
            if (__instance == null || (int)__instance.playerClientId != playerId)
                return;

            DeadBodyInfo body = __instance.deadBody;
            if (body == null || body.playerObjectId != playerId)
                return;

            long corpseStart = BloodFXGibFrameCost.Begin();
            BloodFXDirector.OnCorpseSpawned(__instance, body);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Corpse, corpseStart);
        }

        // The corpse's suit material and renderingLayerMask are assigned here, after SpawnDeadBody
        // (DeadBodyInfo.cs:164-171), so its receiver check has to follow it.
        [HarmonyPatch(typeof(DeadBodyInfo), "Start")]
        [HarmonyPostfix]
        private static void DeadBodyInfoStartPostfix(DeadBodyInfo __instance)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || BloodFXDecalRegistry.BodyWoundCap == 0)
                return;

            long ensureStart = BloodFXGibFrameCost.Begin();
            BloodFXDecalSurfaces.EnsureCorpseReceivesDecals(__instance);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Corpse, ensureStart);
        }

        // A suit switch assigns the shared suit material over slot 0 of all four player renderers
        // (UnlockableSuit.cs:110-114), replacing any per-renderer copy BloodFX installed.
        [HarmonyPatch(typeof(UnlockableSuit), nameof(UnlockableSuit.SwitchSuitForPlayer))]
        [HarmonyPostfix]
        private static void SwitchSuitForPlayerPostfix(PlayerControllerB player)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || BloodFXDecalRegistry.BodyWoundCap == 0)
                return;

            BloodFXDecalSurfaces.EnsurePlayerReceivesDecals(player);
        }

        // Vanilla blood pools. Suppressed by clearing leaveBlood rather than skipping the
        // method, because DropBlood also places snow footprints, which must keep working.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.DropBlood))]
        [HarmonyPrefix]
        private static void DropBloodPrefix(ref bool leaveBlood)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false))
                return;
            if (!(BloodFXBootstrap.SuppressVanillaBlood?.Value ?? true))
                return;

            leaveBlood = false;
        }

        // Respawn: vanilla clears its own body decals here, so ours go with them.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.ResetPlayerBloodObjects))]
        [HarmonyPostfix]
        private static void ResetPlayerBloodObjectsPostfix(PlayerControllerB __instance, bool resetBodyBlood)
        {
            if (__instance == null || !resetBodyBlood)
                return;

            BloodFXDecalRegistry.ClearBody(__instance.GetInstanceID());
            BloodFXDecalRegistry.ClearSupplementalBodyChannels(__instance.GetInstanceID());
        }
    }

    /// <summary>
    /// Round lifecycle: every machine clears the round's gore after each method in
    /// <see cref="BloodFXRoundClearHooks"/> (ShipHasLeft, ReviveDeadPlayers, Disconnect), and
    /// after nothing else. ReviveDeadPlayers is where vanilla itself resets blood.
    /// </summary>
    internal static class BloodFXRoundLifecyclePatches
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX] ";

        /// <summary>
        /// From the bootstrap, once, when BloodFX is enabled. A hook that does not resolve or does
        /// not patch is skipped with a warning; the others still clear.
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            var postfix = new HarmonyMethod(AccessTools.Method(typeof(BloodFXRoundLifecyclePatches), nameof(ClearRoundPostfix)));
            BloodFXRoundClearHook[] hooks = BloodFXRoundClearHooks.All;
            for (int i = 0; i < hooks.Length; i++)
            {
                string name = hooks[i].TypeName + "." + hooks[i].MethodName;
                try
                {
                    // Every hook type is in Assembly-CSharp; looking only there never finds another
                    // mod's type of the same name.
                    Type type = typeof(StartOfRound).Assembly.GetType(hooks[i].TypeName, false);
                    MethodInfo method = type != null ? AccessTools.Method(type, hooks[i].MethodName) : null;
                    if (method == null)
                    {
                        BloodFXBootstrap.Log?.LogWarning(LogPrefix + $"Round clear hook {name} was not found; gore is not cleared there.");
                        continue;
                    }

                    harmony.Patch(method, postfix: postfix);
                }
                catch (Exception e)
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        LogPrefix + $"Round clear hook {name} could not be patched ({e.GetType().Name}: {e.Message}); gore is not cleared there.");
                }
            }
        }

        private static void ClearRoundPostfix(MethodBase __originalMethod)
        {
            string typeName = __originalMethod?.DeclaringType?.Name;
            string methodName = __originalMethod?.Name;
            int index = BloodFXRoundClearHooks.IndexOf(typeName, methodName);

            // ReviveDeadPlayers has just destroyed every corpse (StartOfRound.cs:4060-4063).
            if (index >= 0 && BloodFXRoundClearHooks.All[index].ReleasesCorpseMaterials)
                BloodFXDecalSurfaces.ReleaseCorpseMaterials();

            ClearRound(typeName + "." + methodName);
        }

        private static void ClearRound(string hook)
        {
            // Counted before the clear returns and destroys them.
            int pieces = BloodFXGibPieces.LiveCount;
            int decals = BloodFXDecalRegistry.WorldCount;
            int pools = BloodFXDecalRegistry.PoolCount;

            BloodFXDecalRegistry.ClearAll();
            BloodFXDirector.ResetTransientState();
            BloodFXNet.RaiseRoundCleared();

            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Round clear ({hook}): returned {pieces} live gib piece(s), cleared {decals} world decal(s) and {pools} pool(s).");
        }
    }
}
