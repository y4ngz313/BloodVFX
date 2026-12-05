using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The one log line for a loaded BloodVFXTweaks add-on: its settings no longer change BloodVFX,
    /// but its patches still make heads unpickable and override Blood Shine locally, so the line asks
    /// the player to remove it. Plain BCL, so the regression suite runs the real id and text.
    /// </summary>
    internal static class BloodFXTweaksWarning
    {
        internal const string PluginGuid = "com.mavka.bloodvfxtweaks";

        /// <summary>
        /// The warning when <paramref name="isLoaded"/> says the add-on is loaded, else null.
        /// <paramref name="configFileName"/> is BloodVFX's own settings file name.
        /// </summary>
        internal static string LineFor(Func<string, bool> isLoaded, string configFileName)
        {
            return isLoaded(PluginGuid)
                ? "[Y4NGZCompany.BloodFX] BloodVFXTweaks is loaded. Its settings no longer change BloodVFX, but it still makes "
                  + "severed heads unpickable and overrides Blood Shine on your game. Remove it; "
                  + $"BloodVFX's own settings are in BepInEx/config/{configFileName}."
                : null;
        }
    }
}
