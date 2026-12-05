using HarmonyLib;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The vanilla hook of impact tears (#1571 Track B), verified against the decompiled v81
    /// Assembly-CSharp: <c>DeadBodyInfo.Start</c> (private) runs once per spawned corpse on every
    /// peer, after <c>SpawnDeadBody</c> set <c>playerScript</c>, <c>playerObjectId</c> and the
    /// spawn velocity of every part. The host arms the corpse there; other peers do nothing.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXGibImpactPatches
    {
        [HarmonyPatch(typeof(DeadBodyInfo), "Start")]
        [HarmonyPostfix]
        private static void StartPostfix(DeadBodyInfo __instance)
        {
            long corpseStart = BloodFXGibFrameCost.Begin();
            BloodFXGibImpactNetwork.OnCorpseStarted(__instance);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Corpse, corpseStart);
        }
    }
}
