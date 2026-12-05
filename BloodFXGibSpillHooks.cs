using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The game side of Spill deaths (#1414 S3). Targets verified against the decompiled v81
    /// Assembly-CSharp (PCB = GameNetcodeStuff/PlayerControllerB.cs):
    ///
    ///   ForestGiantAI.LateUpdate (318)           snaps the held player to holdPlayerPoint (320-324);
    ///                                            the eat coroutine clears the hold (907) right before
    ///                                            its KillPlayer (908), so the last sample is the frame
    ///                                            before the kill.
    ///   PlayerControllerB.KillPlayer (PCB:6754)  owner only past its guard (6756); a spawnBody false
    ///                                            death gets deathAnimation -1 (6764-6767) before
    ///                                            LocalPlayerDieEvent (6768), and the body and the
    ///                                            RPC's spawnBody read overrideDontSpawnBody (6803, 6823).
    ///   CadaverBloomAI.BurstForth (249)          from CadaverGrowthAI.OnLocalPlayerDie (206) inside
    ///                                            that event, the victim is already dead: the else
    ///                                            branch (281-285) sets overrideDontSpawnBody.
    ///
    /// <para><b>Giant mouth.</b> On the host, every frame a giant holds a player its
    /// <see cref="BloodFXGibSpillTrack"/> records the hold point in world space, so the Spill
    /// handler finds the giant that held that player and launches the chunks from the certified
    /// place of death in the giant's own space, with the mouth's motion
    /// (<see cref="TryGetGiantAnchor"/>). A giant that holds no one returns at once and allocates
    /// nothing; a destroyed giant's track goes back to a free list.</para>
    ///
    /// <para><b>Dying-infected bloom.</b> A Cadaver Bloom that bursts out of a player another
    /// cause is already killing is not tagged by <see cref="BloodFXGibSources"/> (its prefix sees a
    /// dead victim), and vanilla ends that death without a body. On the machine that owns the
    /// victim (its local player, or on the host a debug dummy, y4ngz313/Y4NGZPerformance#48) this
    /// claims it late, from the KillPlayer postfix, as a CadaverBloom death without a body, and
    /// sends the claim only when it resolves to Spill. It never changes KillPlayer's arguments.
    /// A Full or Spill claim of <see cref="BloodFXGibPatches"/> cannot be doubled: Full's spawnBody
    /// false makes deathAnimation -1, as do the ForestGiant, CadaverBloom and EarthLeviathan kills
    /// a Spill claim rides (their vanilla calls pass spawnBody false), and
    /// CadaverGrowthAI.OnLocalPlayerDie returns on deathAnimation -1 (CadaverGrowthAI.cs:170-176)
    /// before any bloom bursts. A Partial, Split or Tear claim (#1414 S2) keeps the body and its
    /// ragdoll, so a bloom may still burst out of that death and end it without a body; so may a
    /// creature mod asking <see cref="BloodFXGibApi"/> for Spill under one of those keys on a kill
    /// that keeps its body. Then both claims go, this postfix's first; the host ledger accepts the
    /// first claim of the death and refuses the second.</para>
    ///
    /// <para>Each part patches on its own, so a missing target disables only that part.</para>
    /// </summary>
    internal static class BloodFXGibSpillHooks
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        private static readonly List<GiantTrack> Giants = new List<GiantTrack>(4);
        private static readonly Stack<BloodFXGibSpillTrack> FreeTracks = new Stack<BloodFXGibSpillTrack>(4);

        private static bool _installed;

        // The victim this machine owns (its local player, or on the host a debug dummy) while its
        // own KillPlayer runs (prefix to finalizer), and the bloom that burst out of it inside that call.
        private static PlayerControllerB _killInProgress;
        private static CadaverBloomAI _dyingBurst;

        /// <summary>From <see cref="BloodFXGibNetwork.Install"/>, after the gib sources: every part in its own try/catch.</summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            TryPatch(harmony, typeof(GiantHold), "Forest Giant mouth", "Forest Giant spills launch from the place of death");
            TryPatch(harmony, typeof(OwnerKill), "dying-infected claim", "a bloom bursting out of a dying player shows no spill");
            TryPatch(harmony, typeof(DyingBurst), "dying-infected burst", "a bloom bursting out of a dying player shows no spill");
        }

        /// <summary>Round clear and session reset: every giant track and any claim in progress are forgotten.</summary>
        internal static void Clear()
        {
            for (int i = Giants.Count - 1; i >= 0; i--)
                Release(i);

            _killInProgress = null;
            _dyingBurst = null;
        }

        /// <summary>
        /// Host: the spawned giant that most recently held <paramref name="slot"/>, at most
        /// <paramref name="maxAgeSeconds"/> before <paramref name="now"/>: its NGO id,
        /// <paramref name="deathPlace"/> (world) in its own space, and the hold point's recent
        /// world velocity. The offset is the certified place of death, not this host's hold
        /// sample: vanilla snaps the held victim to holdPlayerPoint every LateUpdate
        /// (ForestGiantAI.cs:319-324) and kills it in the frame it lets go (907-908), so the
        /// victim's place of death is the mouth as the victim saw it, while this host's giant may
        /// be off-screen with a culled Animator and a stale mouth pose.
        /// </summary>
        internal static bool TryGetGiantAnchor(
            int slot, in BloodFXGibVec3 deathPlace, double now, double maxAgeSeconds, out BloodFXGibSpillAnchor anchor)
        {
            anchor = default;
            BloodFXGibSpillTrack best = null;
            NetworkObject bestNetwork = null;
            for (int i = Giants.Count - 1; i >= 0; i--)
            {
                GiantTrack entry = Giants[i];
                if (entry.Giant == null)
                {
                    Release(i);
                    continue;
                }

                BloodFXGibSpillTrack track = entry.Track;
                if (track.Count == 0 || track.Slot != slot || now - track.LastTime > maxAgeSeconds)
                    continue;
                if (best != null && track.LastTime <= best.LastTime)
                    continue;

                NetworkObject network = entry.Giant.NetworkObject;
                if (network == null || !network.IsSpawned)
                    continue;

                best = track;
                bestNetwork = network;
            }

            if (best == null || !best.TryGetVelocity(out BloodFXGibVec3 velocity))
                return false;

            Vector3 local = bestNetwork.transform.InverseTransformPoint(ToVector(deathPlace));
            anchor = new BloodFXGibSpillAnchor(bestNetwork.NetworkObjectId, ToGib(local), velocity);
            return true;
        }

        private static void TryPatch(Harmony harmony, Type patch, string part, string consequence)
        {
            try
            {
                harmony.PatchAll(patch);
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"Spill hook '{part}' patch failed (" + e.GetType().Name + ": " + e.Message + "); " + consequence + ".");
            }
        }

        private static BloodFXGibSpillTrack TrackFor(ForestGiantAI giant)
        {
            for (int i = 0; i < Giants.Count; i++)
            {
                if (ReferenceEquals(Giants[i].Giant, giant))
                    return Giants[i].Track;
            }

            for (int i = Giants.Count - 1; i >= 0; i--)
            {
                if (Giants[i].Giant == null)
                    Release(i);
            }

            BloodFXGibSpillTrack track = FreeTracks.Count > 0 ? FreeTracks.Pop() : new BloodFXGibSpillTrack();
            Giants.Add(new GiantTrack(giant, track));
            return track;
        }

        /// <summary>Removes entry <paramref name="index"/> (swapping the last one in) and banks its track.</summary>
        private static void Release(int index)
        {
            BloodFXGibSpillTrack track = Giants[index].Track;
            track.Clear();
            FreeTracks.Push(track);

            int last = Giants.Count - 1;
            Giants[index] = Giants[last];
            Giants.RemoveAt(last);
        }

        /// <summary>
        /// Victim's machine, from the KillPlayer postfix: claims the death the dying-infected bloom
        /// burst out of, as a CadaverBloom-sourced death without a body. Only a Spill resolution is
        /// sent; KillPlayer has already run with its own arguments, so the roll seed, limb rules and
        /// limb aim the partial kinds' ApplyOwner reads (#1414 S2, #1571) are not needed. Without a
        /// body the death animation is vanilla's -1 (PCB:6764-6767).
        /// </summary>
        private static void ClaimDyingBurst(PlayerControllerB player, Vector3 bodyVelocity, CauseOfDeath cause, CadaverBloomAI bloom)
        {
            var source = new BloodFXGibPendingSource(
                BloodFXGibSourceTable.Key(BloodFXGibSourceTable.CadaverBloomIndex), BloodFXGibKind.None, Time.frameCount, bloom, 0);
            if (!BloodFXGibNetwork.TryBeginOwnerGib(
                    player, bodyVelocity, cause, false, -1, source, out BloodFXGibClaim claim, out IBloodFXGibKindHandler handler,
                    out _, out _, out _, out _))
            {
                return;
            }

            if (handler.Kind != BloodFXGibKind.Spill)
            {
                BloodFXBootstrap.Trace(
                    $"Gib: slot {claim.Slot}'s dying-infected bloom burst resolved to {BloodFXGibKinds.ConfigName(handler.Kind)}, "
                    + "not Spill; no claim sent.");
                return;
            }

            BloodFXGibNetwork.SendOwnerClaim(claim);
        }

        private static BloodFXGibVec3 ToGib(Vector3 value)
        {
            return new BloodFXGibVec3(value.x, value.y, value.z);
        }

        private static Vector3 ToVector(in BloodFXGibVec3 value)
        {
            return new Vector3(value.X, value.Y, value.Z);
        }

        private readonly struct GiantTrack
        {
            internal readonly ForestGiantAI Giant;
            internal readonly BloodFXGibSpillTrack Track;

            internal GiantTrack(ForestGiantAI giant, BloodFXGibSpillTrack track)
            {
                Giant = giant;
                Track = track;
            }
        }

        // ------------------------------------------------------------------ patches

        // ForestGiantAI.cs:318-324: runs on every peer, records on the host only.
        [HarmonyPatch(typeof(ForestGiantAI), "LateUpdate")]
        private static class GiantHold
        {
            [HarmonyPostfix]
            private static void Postfix(ForestGiantAI __instance)
            {
                if (__instance == null)
                    return;

                PlayerControllerB held = __instance.inSpecialAnimationWithPlayer;
                if (held == null)
                    return;

                Transform hold = __instance.holdPlayerPoint;
                if (hold == null || !BloodFXNet.IsHost)
                    return;

                TrackFor(__instance).Record((int)held.playerClientId, BloodFXGibNetwork.SpillClock, ToGib(hold.position));
            }
        }

        // PCB:6754-6756: the prefix marks the own kill of the victim this machine owns (its local
        // player, or on the host a debug dummy) once vanilla's guard holds, the postfix claims the
        // bloom that burst out of it inside the call, the finalizer forgets both. The prefix runs at
        // low priority, like BloodFXGibPatches' prefix: the guard reads the state KillPlayer actually
        // runs with.
        [HarmonyPatch(typeof(PlayerControllerB), nameof(PlayerControllerB.KillPlayer))]
        private static class OwnerKill
        {
            [HarmonyPrefix]
            [HarmonyPriority(Priority.Low)]
            private static void Prefix(PlayerControllerB __instance, out bool __state)
            {
                __state = false;
                if (__instance == null || !__instance.IsOwner || __instance.isPlayerDead || !__instance.AllowPlayerDeath())
                    return;

                // Decided here, while the victim is alive and controlled: a debug dummy's quiet death
                // may already have marked it dead when the bloom bursts. A client's only owned, alive
                // player is its local player, so nothing changes off the host.
                if (!BloodFXGibApiHost.DescribeVictim(__instance).IsLocal)
                    return;

                _killInProgress = __instance;
                _dyingBurst = null;
                __state = true;
            }

            // The claim goes only for a death this very call made: alive at the prefix, dead now.
            // High priority, ahead of BloodFXGibPatches' postfix: the Spill claim reaches the host before any body-keeping claim.
            [HarmonyPostfix]
            [HarmonyPriority(Priority.High)]
            private static void Postfix(PlayerControllerB __instance, Vector3 bodyVelocity, CauseOfDeath causeOfDeath, bool __state)
            {
                if (!__state)
                    return;

                CadaverBloomAI bloom = _dyingBurst;
                _dyingBurst = null;
                if (bloom == null || __instance == null || !__instance.isPlayerDead)
                    return;

                ClaimDyingBurst(__instance, bodyVelocity, causeOfDeath, bloom);
            }

            [HarmonyFinalizer]
            private static void Finalizer(bool __state)
            {
                if (!__state)
                    return;

                _killInProgress = null;
                _dyingBurst = null;
            }
        }

        // CadaverBloomAI.cs:249-287: only a killing burst out of the victim this machine owns (its
        // local player, or on the host a debug dummy) whose own KillPlayer is running and who is
        // already dead without a body (the else branch, 281-285); OwnerKill's prefix admits only
        // such a victim. The live path (279) kills inside BurstForth, so its KillPlayer has finished
        // by this postfix.
        [HarmonyPatch(
            typeof(CadaverBloomAI),
            nameof(CadaverBloomAI.BurstForth),
            new[] { typeof(PlayerControllerB), typeof(bool), typeof(Vector3), typeof(Vector3) })]
        private static class DyingBurst
        {
            [HarmonyPostfix]
            private static void Postfix(CadaverBloomAI __instance, PlayerControllerB player, bool kill)
            {
                if (!kill || __instance == null || player == null)
                    return;

                PlayerControllerB victim = _killInProgress;
                if (victim == null || victim != player || !player.isPlayerDead || !player.overrideDontSpawnBody)
                    return;

                _dyingBurst = __instance;
            }
        }
    }
}
