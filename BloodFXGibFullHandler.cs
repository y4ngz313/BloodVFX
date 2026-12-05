namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The Full gib kind (#1301, #1414): the body bursts into pieces and leaves no body. Registered
    /// in <see cref="BloodFXGibKindRegistry"/> when the gib network installs.
    ///
    /// <para>The victim's KillPlayer runs with spawnBody false (vanilla's own RPC arguments carry
    /// it to every peer) and the drop override, so held items drop on every peer as in a vanilla
    /// no-body death. The host broadcasts the certified outcome, lays out its own pieces and
    /// hands the slot's grabbable head to <see cref="BloodFXHeadBodyHost"/>; every other peer lays
    /// out the same pieces from the outcome.</para>
    /// </summary>
    internal sealed class BloodFXGibFullHandler : IBloodFXGibKindHandler
    {
        public BloodFXGibKind Kind => BloodFXGibKind.Full;

        public bool RequiresBody => true;

        public void ApplyOwner(ref BloodFXGibKillArgs args)
        {
            args.SpawnBody = false;
            args.SetOverrideDropItems = true;
        }

        public void OnHostCertified(int slot, in BloodFXGibOutcome outcome)
        {
            BloodFXGibNetwork.BroadcastOutcome(outcome);
            BloodFXGibPieces.Spawn(outcome);
            long headStart = BloodFXGibFrameCost.Begin();
            BloodFXHeadBodyHost.OnCertifiedDeath(slot, outcome);
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Head, headStart);
        }

        public void ShowOutcome(in BloodFXGibOutcome outcome)
        {
            BloodFXGibPieces.Spawn(outcome);
        }
    }
}
