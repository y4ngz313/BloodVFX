namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Once-per-round gate for the victim's "the &lt;Kind&gt; outcome is not in this build" line
    /// (#1414): a source rule whose kind has no handler falls through to the cause rules, and a
    /// cause-path Partial without a handler stays vanilla; either way the player learns why once
    /// per kind per round, not at every death. Plain BCL; reset on every round clear.
    /// </summary>
    internal static class BloodFXGibKindNotice
    {
        private static int _loggedKinds;

        /// <summary>True the first time <paramref name="kind"/> is asked about since the last <see cref="Reset"/>.</summary>
        internal static bool ShouldLog(BloodFXGibKind kind)
        {
            if (!BloodFXGibKinds.IsDefined((int)kind))
                return false;

            int bit = BloodFXGibKinds.Bit(kind);
            if (bit == 0 || (_loggedKinds & bit) != 0)
                return false;

            _loggedKinds |= bit;
            return true;
        }

        internal static void Reset()
        {
            _loggedKinds = 0;
        }
    }
}
