using System;
using HarmonyLib;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The vanilla hooks of the Partial, Split and Tear deaths (#1414 S2). Targets verified
    /// against the decompiled v81 Assembly-CSharp:
    ///
    ///   DeadBodyInfo.SetBodyPartsKinematic(bool) (498-517)  public; sets every bodyPart kinematic
    ///                                                        or back (all but the pinned limb).
    ///   DeadBodyInfo.EnableCollisionOnBodyParts() (482-488) private; re-enables every bodyPart's
    ///                                                        first Collider (un-pin at 386).
    ///   MouthDogAI.TakeBodyInMouth(DeadBodyInfo) (841-847)  private; pins bodyParts[5] to mouthGrip,
    ///                                                        every peer, from the kill coroutine (767).
    ///   MouthDogAI.StopKillAnimation() (787-799)            private; stops the kill coroutine and
    ///                                                        drops the body, from its ClientRpc (836)
    ///                                                        and KillEnemy (863).
    ///
    /// <para>Each class patches on its own: a corpse hook that fails leaves torn limbs as they
    /// were hidden, though vanilla may wake their physics again; a dog hook that fails withdraws
    /// the Tear kind before any policy names it, so Eyeless Dog deaths follow the cause rules.</para>
    /// </summary>
    internal static class BloodFXGibPartialPatches
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        private static bool _installed;

        /// <summary>From <see cref="BloodFXGibPartialNetwork.Install"/>, once.</summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            try
            {
                harmony.PatchAll(typeof(CorpsePatches));
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Partial gib corpse patches failed (" + e.GetType().Name + ": " + e.Message
                    + "); a torn limb may wake again when the game moves the body.");
            }

            try
            {
                harmony.PatchAll(typeof(DogPatches));
            }
            catch (Exception e)
            {
                BloodFXGibKindRegistry.Unregister(BloodFXGibKind.Tear);
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Eyeless Dog tear patches failed (" + e.GetType().Name + ": " + e.Message
                    + "); the Tear outcome is off and dog deaths follow the cause rules.");
            }
        }

        [HarmonyPatch]
        private static class CorpsePatches
        {
            [HarmonyPatch(typeof(DeadBodyInfo), "SetBodyPartsKinematic", new[] { typeof(bool) })]
            [HarmonyPostfix]
            private static void SetBodyPartsKinematicPostfix(DeadBodyInfo __instance)
            {
                BloodFXGibPartialBody.Reapply(__instance);
            }

            [HarmonyPatch(typeof(DeadBodyInfo), "EnableCollisionOnBodyParts", new Type[0])]
            [HarmonyPostfix]
            private static void EnableCollisionOnBodyPartsPostfix(DeadBodyInfo __instance)
            {
                BloodFXGibPartialBody.Reapply(__instance);
            }
        }

        [HarmonyPatch]
        private static class DogPatches
        {
            [HarmonyPatch(typeof(MouthDogAI), "TakeBodyInMouth", new[] { typeof(DeadBodyInfo) })]
            [HarmonyPostfix]
            private static void TakeBodyInMouthPostfix(MouthDogAI __instance, DeadBodyInfo body)
            {
                BloodFXGibPartialDog.OnPinned(__instance, body);
            }

            [HarmonyPatch(typeof(MouthDogAI), "StopKillAnimation", new Type[0])]
            [HarmonyPrefix]
            private static void StopKillAnimationPrefix(MouthDogAI __instance)
            {
                BloodFXGibPartialDog.OnStopped(__instance);
            }
        }
    }
}
