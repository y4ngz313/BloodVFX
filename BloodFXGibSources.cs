using System;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Killer source identity for gib deaths (#1414): which vanilla killer is about to kill a
    /// victim this machine owns, tagged in <see cref="BloodFXGibPending"/> under that victim's slot
    /// so its KillPlayer prefix resolves the death through that killer's "Death Effect" rule. Targets
    /// verified against the decompiled v81 Assembly-CSharp:
    ///
    ///   JesterAI.KillPlayerClientRpc (379)      killPlayerAnimation, KillPlayer(zero, true, Mauling)
    ///                                           at 409, before its first yield
    ///   DressGirlAI.OnCollideWithPlayer (646)   KillPlayer(zero, true, Unknown, 1) at 666
    ///   MouthDogAI.KillPlayerClientRpc (711)    coroutine KillPlayer(int), KillPlayer(zero, true,
    ///                                           Mauling) at 756, before its first yield
    ///   ForestGiantAI.EatPlayerAnimation (883)  MoveNext; KillPlayer(zero, false, Crushing) at 908
    ///   CadaverBloomAI.BurstForth (249)         KillPlayer(zero, false, Suffocation, 0, default,
    ///                                           true) at 279; CadaverGrowthAI kills through it too
    ///   SandWormAI.EatPlayer (380)              KillPlayer(zero, false) at 389, cause Unknown; only
    ///                                           the local player, only while emerged
    ///
    /// The spike trap and the Barber have no source since #1571: the body velocity they hand
    /// KillPlayer (17 m/s down, 14 m/s up on the sliced ragdoll) decides their deaths through the
    /// velocity rules (<see cref="BloodFXGibResolver"/>).
    ///
    /// <para><b>Tag scope.</b> Each patch is a prefix that tags when the call is about to kill a
    /// victim this machine owns: its local player or, on the host only, a living Y4NGZDebugTools
    /// debug dummy (y4ngz313/Y4NGZPerformance#48), one tag per victim slot (<see cref="TagVictim"/>);
    /// and a void finalizer (it observes only; an exception still propagates) that clears the tag
    /// it set. Every target runs KillPlayer synchronously inside the patched call (on the host,
    /// DebugTools kills a dummy inside the same calls), so the tag lives exactly as long as the
    /// kill that can consume it. The giant is patched on its eat coroutine's MoveNext because its
    /// starter runs about 4.7 s before the kill; the guard reads the state machine's
    /// <c>playerBeingEaten</c> and <c>&lt;&gt;4__this</c> fields, never its compiler state numbers.</para>
    ///
    /// <para>Each source patches on its own, so a missing target disables only that source,
    /// whose deaths then follow the velocity and cause rules like any death without a known killer.</para>
    /// </summary>
    internal static class BloodFXGibSources
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        private static bool _installed;

        /// <summary>
        /// From <see cref="BloodFXGibNetwork.Install"/>: the creature API goes live first, then
        /// every vanilla source patch, each in its own try/catch.
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            BloodFXGibApi.Host = new BloodFXGibApiHost();

            TryPatch(harmony, typeof(JesterSource), BloodFXGibSourceTable.JesterIndex);
            TryPatch(harmony, typeof(GhostGirlSource), BloodFXGibSourceTable.GhostGirlIndex);
            TryPatch(harmony, typeof(EyelessDogSource), BloodFXGibSourceTable.EyelessDogIndex);
            TryPatchForestGiant(harmony);
            TryPatch(harmony, typeof(CadaverBloomSource), BloodFXGibSourceTable.CadaverBloomIndex);
            TryPatch(harmony, typeof(EarthLeviathanSource), BloodFXGibSourceTable.EarthLeviathanIndex);
        }

        /// <summary>
        /// Tags <paramref name="victim"/>'s next death with the source at
        /// <paramref name="sourceIndex"/>, under its own slot, when this machine owns it alive: its
        /// local player or, on the host only, a debug dummy
        /// (<see cref="BloodFXGibApiGate.TagSource"/>). Returns the tag's token, or 0 when nothing
        /// was tagged.
        /// </summary>
        internal static int TagVictim(int sourceIndex, PlayerControllerB victim, object killer)
        {
            return victim == null
                ? 0
                : BloodFXGibApiGate.TagSource(
                    BloodFXGibApiHost.DescribeVictim(victim), BloodFXGibSourceTable.Key(sourceIndex), Time.frameCount, killer);
        }

        private static void TryPatch(Harmony harmony, Type patch, int sourceIndex)
        {
            try
            {
                harmony.PatchAll(patch);
            }
            catch (Exception e)
            {
                WarnPatchFailed(sourceIndex, e);
            }
        }

        /// <summary>
        /// The giant's coroutine lookup runs inside the patch's try/catch, so a game build that
        /// breaks it disables only the giant source and never escapes <see cref="Install"/>.
        /// </summary>
        private static void TryPatchForestGiant(Harmony harmony)
        {
            int sourceIndex = BloodFXGibSourceTable.ForestGiantIndex;
            try
            {
                if (!ForestGiantSource.TryResolve(out string missing))
                {
                    BloodFXBootstrap.Log?.LogWarning(
                        LogPrefix + $"'{BloodFXGibRuleConfig.SourceKindKey(sourceIndex)}' cannot apply: {missing} was not found in "
                        + $"this game build. These kills follow '{BloodFXGoreDeaths.BurstCausesKey}'.");
                    return;
                }

                harmony.PatchAll(typeof(ForestGiantSource));
            }
            catch (Exception e)
            {
                WarnPatchFailed(sourceIndex, e);
            }
        }

        private static void WarnPatchFailed(int sourceIndex, Exception e)
        {
            BloodFXBootstrap.Log?.LogWarning(
                LogPrefix + $"'{BloodFXGibRuleConfig.SourceKindKey(sourceIndex)}' cannot apply: its patch failed ("
                + e.GetType().Name + ": " + e.Message + "). These kills follow '" + BloodFXGoreDeaths.BurstCausesKey + "'.");
        }

        private static PlayerControllerB PlayerAt(int playerId)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null || playerId < 0 || playerId >= round.allPlayerScripts.Length)
                return null;

            return round.allPlayerScripts[playerId];
        }

        // ------------------------------------------------------------------ sources

        // JesterAI.cs:379-409: the ClientRpc starts killPlayerAnimation, which kills before its first yield.
        [HarmonyPatch(typeof(JesterAI), nameof(JesterAI.KillPlayerClientRpc), new[] { typeof(int) })]
        private static class JesterSource
        {
            [HarmonyPrefix]
            private static void Prefix(JesterAI __instance, int playerId, out int __state)
            {
                __state = TagVictim(BloodFXGibSourceTable.JesterIndex, PlayerAt(playerId), __instance);
            }

            [HarmonyFinalizer]
            private static void Finalizer(int __state)
            {
                BloodFXGibPending.ClearIf(__state);
            }
        }

        // DressGirlAI.cs:646-666: only the haunted player, only when it is the touched one (652, 658),
        // only in the chase state (664). hauntingLocalPlayer is not read: vanilla's own gate at 649
        // already stops a kill where it is false; TagVictim decides the victim (the local player
        // anywhere, a debug dummy only on the host), and a tag without a kill is cleared by the
        // finalizer.
        [HarmonyPatch(typeof(DressGirlAI), nameof(DressGirlAI.OnCollideWithPlayer), new[] { typeof(Collider) })]
        private static class GhostGirlSource
        {
            [HarmonyPrefix]
            private static void Prefix(DressGirlAI __instance, Collider other, out int __state)
            {
                __state = 0;
                if (__instance == null || __instance.currentBehaviourStateIndex != 1 || other == null)
                    return;

                PlayerControllerB haunted = __instance.hauntingPlayer;
                if (haunted == null || haunted.isPlayerDead || other.GetComponent<PlayerControllerB>() != haunted)
                    return;

                __state = TagVictim(BloodFXGibSourceTable.GhostGirlIndex, haunted, __instance);
            }

            [HarmonyFinalizer]
            private static void Finalizer(int __state)
            {
                BloodFXGibPending.ClearIf(__state);
            }
        }

        // MouthDogAI.cs:711-756: the ClientRpc starts the KillPlayer coroutine, which kills before its first yield.
        [HarmonyPatch(typeof(MouthDogAI), nameof(MouthDogAI.KillPlayerClientRpc), new[] { typeof(int) })]
        private static class EyelessDogSource
        {
            [HarmonyPrefix]
            private static void Prefix(MouthDogAI __instance, int playerId, out int __state)
            {
                __state = TagVictim(BloodFXGibSourceTable.EyelessDogIndex, PlayerAt(playerId), __instance);
            }

            [HarmonyFinalizer]
            private static void Finalizer(int __state)
            {
                BloodFXGibPending.ClearIf(__state);
            }
        }

        // ForestGiantAI.cs:883-908: the eat coroutine kills about 4.7 s after it starts, inside one
        // MoveNext step; every step while a victim this machine owns is held tags, and only the
        // killing step consumes the tag.
        [HarmonyPatch]
        private static class ForestGiantSource
        {
            private static MethodInfo _moveNext;
            private static AccessTools.FieldRef<object, PlayerControllerB> _playerBeingEaten;
            private static AccessTools.FieldRef<object, ForestGiantAI> _giant;

            /// <summary>Resolves the eat coroutine's MoveNext and its two fields, once. False names what is missing.</summary>
            internal static bool TryResolve(out string missing)
            {
                missing = null;
                if (_moveNext != null)
                    return true;

                MethodInfo eat = AccessTools.Method(typeof(ForestGiantAI), "EatPlayerAnimation");
                MethodInfo moveNext = eat != null ? AccessTools.EnumeratorMoveNext(eat) : null;
                if (moveNext == null || moveNext.DeclaringType == null)
                {
                    missing = "ForestGiantAI.EatPlayerAnimation's coroutine";
                    return false;
                }

                Type machine = moveNext.DeclaringType;
                if (AccessTools.Field(machine, "playerBeingEaten") == null)
                {
                    missing = "the eat coroutine's playerBeingEaten field";
                    return false;
                }

                if (AccessTools.Field(machine, "<>4__this") == null)
                {
                    missing = "the eat coroutine's giant field";
                    return false;
                }

                _playerBeingEaten = AccessTools.FieldRefAccess<PlayerControllerB>(machine, "playerBeingEaten");
                _giant = AccessTools.FieldRefAccess<ForestGiantAI>(machine, "<>4__this");
                _moveNext = moveNext;
                return true;
            }

            [HarmonyTargetMethod]
            private static MethodBase TargetMethod()
            {
                return _moveNext;
            }

            [HarmonyPrefix]
            private static void Prefix(object __instance, out int __state)
            {
                __state = 0;
                if (__instance == null)
                    return;

                PlayerControllerB victim = _playerBeingEaten(__instance);
                if (victim == null || victim.isPlayerDead)
                    return;

                ForestGiantAI giant = _giant(__instance);
                if (giant == null || victim.inAnimationWithEnemy != giant)
                    return;

                __state = TagVictim(BloodFXGibSourceTable.ForestGiantIndex, victim, giant);
            }

            [HarmonyFinalizer]
            private static void Finalizer(int __state)
            {
                BloodFXGibPending.ClearIf(__state);
            }
        }

        // CadaverBloomAI.cs:249-279: only the killing burst; CadaverGrowthAI's infection kill also lands here.
        [HarmonyPatch(
            typeof(CadaverBloomAI),
            nameof(CadaverBloomAI.BurstForth),
            new[] { typeof(PlayerControllerB), typeof(bool), typeof(Vector3), typeof(Vector3) })]
        private static class CadaverBloomSource
        {
            [HarmonyPrefix]
            private static void Prefix(CadaverBloomAI __instance, PlayerControllerB player, bool kill, out int __state)
            {
                __state = kill ? TagVictim(BloodFXGibSourceTable.CadaverBloomIndex, player, __instance) : 0;
            }

            [HarmonyFinalizer]
            private static void Finalizer(int __state)
            {
                BloodFXGibPending.ClearIf(__state);
            }
        }

        // SandWormAI.cs:367-389: OnCollideWithPlayer eats only the local player, only while emerged;
        // EatPlayer kills it synchronously, without a body.
        [HarmonyPatch(typeof(SandWormAI), nameof(SandWormAI.EatPlayer), new[] { typeof(PlayerControllerB) })]
        private static class EarthLeviathanSource
        {
            [HarmonyPrefix]
            private static void Prefix(SandWormAI __instance, PlayerControllerB playerScript, out int __state)
            {
                __state = TagVictim(BloodFXGibSourceTable.EarthLeviathanIndex, playerScript, __instance);
            }

            [HarmonyFinalizer]
            private static void Finalizer(int __state)
            {
                BloodFXGibPending.ClearIf(__state);
            }
        }
    }

    /// <summary>The game side of <see cref="BloodFXGibApi"/> (#1414), installed with the gib sources.</summary>
    internal sealed class BloodFXGibApiHost : IBloodFXGibApiHost
    {
        public bool GibKitReady => (BloodFXBootstrap.Enabled?.Value ?? false) && BloodFXAssets.HasGibAssets;

        public BloodFXPolicy Policy => BloodFXNet.Policy;

        public int Frame => Time.frameCount;

        public BloodFXGibApiVictim Describe(PlayerControllerB victim)
        {
            return DescribeVictim(victim);
        }

        /// <summary>
        /// The victim as this machine sees it: its local player, or on the host a debug dummy
        /// (<see cref="DescribeHostDummy"/>); default for null and any other player. Shared by
        /// <see cref="BloodFXGibApi.RequestGib"/>, the vanilla source tags
        /// (<see cref="BloodFXGibSources.TagVictim"/>) and the dying-infected claim
        /// (<see cref="BloodFXGibSpillHooks"/>), so all three accept the same victims.
        /// </summary>
        internal static BloodFXGibApiVictim DescribeVictim(PlayerControllerB victim)
        {
            if (victim == null)
                return default;

            GameNetworkManager manager = GameNetworkManager.Instance;
            if (manager == null)
                return default;

            if (manager.localPlayerController == victim)
                return new BloodFXGibApiVictim(true, !victim.isPlayerDead, (int)victim.playerClientId);

            return DescribeHostDummy(victim);
        }

        /// <summary>
        /// y4ngz313/Y4NGZPerformance#48: on the host, a DebugTools dummy (a controlled, host-owned
        /// slot with no client behind it) is a victim too. The slot facts are gathered exactly as
        /// <see cref="BloodFXNet.SenderOwnsSlot(ulong, int)"/> gathers them for the later gib claim,
        /// with this machine as the sender, so a dummy accepted here is one the claim check accepts.
        /// A client returns before the slot lookup, so nothing changes off the host.
        /// </summary>
        private static BloodFXGibApiVictim DescribeHostDummy(PlayerControllerB victim)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer)
                return default;

            // Shortcut for what OwnsVictim refuses anyway: on the host a remote client's player is
            // owned by that client, and a spare or disconnected slot is not controlled, so the slot
            // lookup below runs only for a candidate dummy.
            if (!victim.isPlayerControlled || !victim.IsOwner)
                return default;

            StartOfRound round = StartOfRound.Instance;
            int slot = (int)victim.playerClientId;
            if (round == null || round.allPlayerScripts == null || round.ClientPlayerList == null
                || slot < 0 || slot >= round.allPlayerScripts.Length)
            {
                return default;
            }

            PlayerControllerB player = round.allPlayerScripts[slot];
            if (player != victim)
                return default;

            ulong? owner = null;
            if (round.allPlayerObjects != null && slot < round.allPlayerObjects.Length && round.allPlayerObjects[slot] != null)
            {
                NetworkObject networkObject = round.allPlayerObjects[slot].GetComponent<NetworkObject>();
                if (networkObject != null)
                    owner = networkObject.OwnerClientId;
            }

            if (!BloodFXGibApiGate.OwnsVictim(
                    isLocalPlayer: false, player.isPlayerControlled, network.LocalClientId, NetworkManager.ServerClientId,
                    slot, player.actualClientId, owner, round.ClientPlayerList))
            {
                return default;
            }

            return new BloodFXGibApiVictim(true, !victim.isPlayerDead, slot);
        }

        public void Trace(string line)
        {
            BloodFXBootstrap.Trace("GibApi: " + line);
        }
    }
}
