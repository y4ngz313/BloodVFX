using System;
using System.Globalization;
using BepInEx.Configuration;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The impact tear keys only Custom reads: the tear speed and the limb cap (section 2 - Gore
    /// Deaths) and the window after a death (9 - Advanced). Every key is the host's: only the host
    /// reads them, and only while 'Gore Deaths' is Custom, into the
    /// <see cref="BloodFXGibImpactRules"/> its policy carries; a client's own values never decide anything.
    /// </summary>
    internal sealed class BloodFXGibImpactConfig
    {
        internal const string VelocityKey = "Hard Hit Limb Tear Speed";
        internal const string WindowSecondsKey = "Limb Tear Window";
        internal const string MaxLimbsKey = "Max Limbs Torn";

        internal readonly ConfigEntry<float> Velocity;
        internal readonly ConfigEntry<float> WindowSeconds;
        internal readonly ConfigEntry<int> MaxLimbs;

        private BloodFXGibImpactConfig(ConfigEntry<float> velocity, ConfigEntry<float> windowSeconds, ConfigEntry<int> maxLimbs)
        {
            Velocity = velocity;
            WindowSeconds = windowSeconds;
            MaxLimbs = maxLimbs;
        }

        internal static BloodFXGibImpactConfig Bind(ConfigFile config)
        {
            ConfigEntry<float> velocity = config.Bind(BloodFXConfigSections.GoreDeaths, VelocityKey, BloodFXGibImpactRules.DefaultVelocity,
                new ConfigDescription(
                    "A dead body loses a limb when it hits a wall or floor at least this fast, in metres per second; 0 turns it "
                    + "off. A body dropping to the floor hits at about 5." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<float>(0f, BloodFXGibImpactRules.MaxVelocity)));

            ConfigEntry<float> windowSeconds = config.Bind(BloodFXConfigSections.Advanced, WindowSecondsKey, BloodFXGibImpactRules.DefaultWindowSeconds,
                new ConfigDescription(
                    "Seconds after a death during which a hard hit can tear off a limb; 0 turns it off." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<float>(0f, BloodFXGibImpactRules.MaxWindowSeconds)));

            ConfigEntry<int> maxLimbs = config.Bind(BloodFXConfigSections.GoreDeaths, MaxLimbsKey, BloodFXGibImpactRules.DefaultMaxLimbs,
                new ConfigDescription(
                    "Most limbs one body loses to hard hits; 0 turns it off." + BloodFXGoreDeaths.CustomOnly,
                    new AcceptableValueRange<int>(0, BloodFXGibImpactRules.MaxLimbCount)));

            return new BloodFXGibImpactConfig(velocity, windowSeconds, maxLimbs);
        }

        /// <summary>Raises <paramref name="handler"/> whenever any key above changes.</summary>
        internal void SubscribeSettingChanged(EventHandler handler)
        {
            Velocity.SettingChanged += handler;
            WindowSeconds.SettingChanged += handler;
            MaxLimbs.SettingChanged += handler;
        }

        /// <summary>The rules these values describe, each clamped to its range (not a number reads as 0, off).</summary>
        internal BloodFXGibImpactRules Read()
        {
            return BloodFXGibImpactRules.Clamped(Velocity.Value, WindowSeconds.Value, MaxLimbs.Value);
        }

        /// <summary>The raw values, for the startup log line.</summary>
        internal string Describe()
        {
            return "gibImpactVelocity=" + Velocity.Value.ToString(CultureInfo.InvariantCulture)
                + ", gibImpactWindowSeconds=" + WindowSeconds.Value.ToString(CultureInfo.InvariantCulture)
                + ", gibImpactMaxLimbs=" + MaxLimbs.Value.ToString(CultureInfo.InvariantCulture);
        }
    }
}
