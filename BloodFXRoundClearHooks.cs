namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>One vanilla method whose postfix clears the round's gore.</summary>
    internal readonly struct BloodFXRoundClearHook
    {
        /// <summary>Declaring type, by name, in Assembly-CSharp's global namespace.</summary>
        internal readonly string TypeName;

        internal readonly string MethodName;

        /// <summary>The method destroyed every corpse, so corpse materials are released before the clear.</summary>
        internal readonly bool ReleasesCorpseMaterials;

        internal BloodFXRoundClearHook(string typeName, string methodName, bool releasesCorpseMaterials)
        {
            TypeName = typeName;
            MethodName = methodName;
            ReleasesCorpseMaterials = releasesCorpseMaterials;
        }
    }

    /// <summary>
    /// The vanilla methods after which every machine clears the round's gore (#1301): world
    /// decals, pools, wounds, gib pieces and the transient director state. Plain BCL, so
    /// <c>tests/BloodFXNetRegression</c> pins the set; <c>BloodFXRoundLifecyclePatches</c> patches
    /// exactly this table. Targets verified against the decompiled v81 Assembly-CSharp
    /// (SOR = StartOfRound.cs, EAE = ElevatorAnimationEvents.cs):
    ///
    ///   StartOfRound.ShipHasLeft (SOR:3025)    every peer, from the departure animation's
    ///                                          ElevatorFullyRunning event (EAE:114), on a lever
    ///                                          pull and on the all-dead departure alike. The
    ///                                          host's moon unload and tally start here and run
    ///                                          2 s later (unloadSceneForAllPlayers, SOR:3037-3046).
    ///   StartOfRound.ReviveDeadPlayers         every peer; it has just destroyed every corpse.
    ///   GameNetworkManager.Disconnect          the local session ends.
    ///
    /// <para>Never ShipLeave or ShipLeaveAutomatically. When the last player dies, vanilla calls
    /// ShipLeaveAutomatically inside that death, and its gameOverAnimation calls ShipLeave about
    /// one frame later (SOR:2664-2723): a clear at either wiped the gib pieces, decals and pool of
    /// that death before the game-over shot could show them.</para>
    /// </summary>
    internal static class BloodFXRoundClearHooks
    {
        internal static readonly BloodFXRoundClearHook[] All =
        {
            new BloodFXRoundClearHook("StartOfRound", "ShipHasLeft", releasesCorpseMaterials: false),
            new BloodFXRoundClearHook("StartOfRound", "ReviveDeadPlayers", releasesCorpseMaterials: true),
            new BloodFXRoundClearHook("GameNetworkManager", "Disconnect", releasesCorpseMaterials: false)
        };

        /// <summary>The table index of that method, or -1 when it does not clear the round.</summary>
        internal static int IndexOf(string typeName, string methodName)
        {
            for (int i = 0; i < All.Length; i++)
            {
                if (string.Equals(All[i].TypeName, typeName, System.StringComparison.Ordinal)
                    && string.Equals(All[i].MethodName, methodName, System.StringComparison.Ordinal))
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
