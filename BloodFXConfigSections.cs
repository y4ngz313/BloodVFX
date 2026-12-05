namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The sections of <c>com.y4ngz.bloodfx.cfg</c>, in the order a player reads them. BepInEx
    /// writes sections sorted by name, so each name carries a one-digit prefix. Plain BCL.
    /// </summary>
    internal static class BloodFXConfigSections
    {
        internal const string General = "1 - General";
        internal const string GoreDeaths = "2 - Gore Deaths";
        internal const string GoreByKiller = "3 - Gore By Killer";
        internal const string WallsAndFloors = "4 - Blood On Walls And Floors";
        internal const string Bodies = "5 - Blood On Bodies";
        internal const string Footprints = "6 - Footprints";
        internal const string CreatureBlood = "7 - Creature Blood";
        internal const string Performance = "8 - Performance";
        internal const string Advanced = "9 - Advanced";
    }
}
