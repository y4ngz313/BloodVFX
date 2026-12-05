using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using Y4NGZCore.Configuration;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Brings <c>com.y4ngz.bloodfx.cfg</c> to the current schema before the first <c>Bind</c> and
    /// stamps <c>[00 - Migration] ConfigSchemaVersion</c>, so a launch on a file already at that
    /// schema returns without writing or reloading. Needs no Unity type.
    ///
    /// <para><b>Schema 1.</b> Every setting leaves <c>[08 - Blood FX]</c> for its
    /// <see cref="BloodFXConfigSections"/> section under a plain name (<see cref="Moves"/>); a
    /// value already under the new name wins. A file without that section first takes the
    /// section's values from <c>com.y4ngz.company.cfg</c>, which is read and never written.
    /// 'Gore Deaths' is set from the old values unless the file already has it: Off when 'Gib
    /// Deaths Enabled' was false, Custom when any setting only Custom reads differs from its old
    /// default, else Standard. Every other <c>[08 - Blood FX]</c> entry (retired, removed or
    /// unknown) is dropped. A file with nothing to move only gets the stamp.</para>
    /// </summary>
    internal static class BloodFXConfigMigration
    {
        internal const int CurrentSchemaVersion = 1;

        private const string MigrationSection = "00 - Migration";
        private const string MigrationVersionKey = "ConfigSchemaVersion";
        private const string ConfigHeader =
            "## BloodVFX configuration. Settings from older versions were moved to their new sections automatically.";
        private const string LegacySection = "08 - Blood FX";
        private const string CompanyConfigFileName = "com.y4ngz.company.cfg";

        // Literals, not the binders' constants: what an old file converts to must not follow a later rename.
        private const string GoreDeathsKey = "Gore Deaths";
        private const string GibDeathsEnabledKey = "Gib Deaths Enabled";

        /// <summary>Every <c>[08 - Blood FX]</c> key that survives, with its new section and key.</summary>
        internal static readonly (string OldKey, string Section, string NewKey)[] Moves =
        {
            ("Enabled", BloodFXConfigSections.General, "Blood Effects Enabled"),
            ("Intensity Multiplier", BloodFXConfigSections.General, "Blood Amount"),
            ("Suppress Vanilla Blood Pools", BloodFXConfigSections.General, "Replace Vanilla Blood"),

            ("Gib Death Causes", BloodFXConfigSections.GoreDeaths, "Deaths That Burst The Body"),
            ("Gib Death Chance", BloodFXConfigSections.GoreDeaths, "Burst Chance"),
            ("Gib Partial Causes", BloodFXConfigSections.GoreDeaths, "Limb Loss Deaths"),
            ("Gib Partial Chance", BloodFXConfigSections.GoreDeaths, "Limb Loss Chance"),
            ("Gib Partial Limbs", BloodFXConfigSections.GoreDeaths, "Limbs That Can Come Off"),
            ("Gib Impact Velocity", BloodFXConfigSections.GoreDeaths, "Hard Hit Limb Tear Speed"),
            ("Gib Impact Max Limbs", BloodFXConfigSections.GoreDeaths, "Max Limbs Torn"),
            ("Gib Piece Lifetime Seconds", BloodFXConfigSections.GoreDeaths, "Body Piece Lifetime"),
            ("Gib Survivor Pieces", BloodFXConfigSections.GoreDeaths, "Big Pieces Left"),
            ("Gib Chunk Pieces", BloodFXConfigSections.GoreDeaths, "Small Chunks Left"),
            ("Gib Audio Volume", BloodFXConfigSections.GoreDeaths, "Burst Sound Volume"),
            ("Gib Blood Plume", BloodFXConfigSections.GoreDeaths, "Burst Blood Cloud"),

            ("Gib Source Jester", BloodFXConfigSections.GoreByKiller, "Jester Death Effect"),
            ("Gib Source Jester Chance", BloodFXConfigSections.GoreByKiller, "Jester Death Chance"),
            ("Gib Source Ghost Girl", BloodFXConfigSections.GoreByKiller, "Ghost Girl Death Effect"),
            ("Gib Source Ghost Girl Chance", BloodFXConfigSections.GoreByKiller, "Ghost Girl Death Chance"),
            ("Gib Source Eyeless Dog", BloodFXConfigSections.GoreByKiller, "Eyeless Dog Death Effect"),
            ("Gib Source Eyeless Dog Chance", BloodFXConfigSections.GoreByKiller, "Eyeless Dog Death Chance"),
            ("Gib Source Forest Giant", BloodFXConfigSections.GoreByKiller, "Forest Giant Death Effect"),
            ("Gib Source Forest Giant Chance", BloodFXConfigSections.GoreByKiller, "Forest Giant Death Chance"),
            ("Gib Source Cadaver Bloom", BloodFXConfigSections.GoreByKiller, "Cadaver Bloom Death Effect"),
            ("Gib Source Cadaver Bloom Chance", BloodFXConfigSections.GoreByKiller, "Cadaver Bloom Death Chance"),
            ("Gib Source Creature Mod", BloodFXConfigSections.GoreByKiller, "Modded Creature Death Effect"),
            ("Gib Source Creature Mod Chance", BloodFXConfigSections.GoreByKiller, "Modded Creature Death Chance"),
            ("Gib Source Stranger Chainsaw", BloodFXConfigSections.GoreByKiller, "Stranger Chainsaw Effect"),
            ("Gib Source Stranger Chainsaw Chance", BloodFXConfigSections.GoreByKiller, "Stranger Chainsaw Chance"),

            ("World Decal Cap", BloodFXConfigSections.WallsAndFloors, "Max Wall And Floor Blood"),
            ("Decal Fade Seconds", BloodFXConfigSections.WallsAndFloors, "Old Blood Fade Time"),

            ("Body Decal Cap Per Player", BloodFXConfigSections.Bodies, "Max Blood On Each Player"),
            ("Creature Body Decal Cap", BloodFXConfigSections.Bodies, "Max Blood On Each Creature"),
            ("Enable Bundy Damage Blood", BloodFXConfigSections.Bodies, "Blood On Bundy"),

            ("Bloody Footprints Enabled", BloodFXConfigSections.Footprints, "Bloody Footprints Enabled"),
            ("Footprint Lifetime Seconds", BloodFXConfigSections.Footprints, "Footprint Fade Time"),
            ("Footprint Budget", BloodFXConfigSections.Footprints, "Max Footprints"),
            ("Footprint Steps From Wound", BloodFXConfigSections.Footprints, "Steps After A Wound"),
            ("Footprint Steps From Pool", BloodFXConfigSections.Footprints, "Steps After A Blood Pool"),

            ("Creature Streams Enabled", BloodFXConfigSections.CreatureBlood, "Creature Streams Enabled"),
            ("Creature Streams Per Creature", BloodFXConfigSections.CreatureBlood, "Max Streams Per Creature"),
            ("Creature Streams Max", BloodFXConfigSections.CreatureBlood, "Max Streams Total"),
            ("Creature Stream Decal Streams", BloodFXConfigSections.CreatureBlood, "Streams That Splash Walls"),
            ("Creature Stream Emission Multiplier", BloodFXConfigSections.CreatureBlood, "Stream Thickness"),

            ("Max Blood Events Per Second", BloodFXConfigSections.Performance, "Max Blood Bursts Per Second"),
            ("Max Viewer Distance", BloodFXConfigSections.Performance, "Hide Blood Farther Than"),

            ("Gib Full Velocity", BloodFXConfigSections.Advanced, "Burst Speed"),
            ("Gib Partial Velocity", BloodFXConfigSections.Advanced, "Limb Loss Speed"),
            ("Gib Impact Window Seconds", BloodFXConfigSections.Advanced, "Limb Tear Window"),
            ("Enable Decals On Room Materials", BloodFXConfigSections.Advanced, "Show Blood On Facility Walls"),
            ("Debug Logging", BloodFXConfigSections.Advanced, "Debug Logging")
        };

        // The old text keys only Custom reads, with their old defaults; compared without whitespace, ignoring case.
        private static readonly (string Key, string Default)[] CustomOnlyTextDefaults =
        {
            ("Gib Death Causes", "Blast"),
            ("Gib Partial Causes", ""),
            ("Gib Partial Limbs", "head,arm,leg"),
            ("Gib Source Jester", "Full"),
            ("Gib Source Ghost Girl", "Full"),
            ("Gib Source Eyeless Dog", "Tear"),
            ("Gib Source Forest Giant", "Spill"),
            ("Gib Source Cadaver Bloom", "Spill"),
            ("Gib Source Creature Mod", "Full"),
            ("Gib Source Stranger Chainsaw", "Variant")
        };

        // The old number keys only Custom reads, with their old defaults; text that is no invariant number differs.
        private static readonly (string Key, double Default)[] CustomOnlyNumberDefaults =
        {
            ("Gib Death Chance", 100),
            ("Gib Partial Chance", 0),
            ("Gib Full Velocity", 30),
            ("Gib Partial Velocity", 12),
            ("Gib Impact Velocity", 14),
            ("Gib Impact Window Seconds", 2),
            ("Gib Impact Max Limbs", 2),
            ("Gib Source Jester Chance", 100),
            ("Gib Source Ghost Girl Chance", 100),
            ("Gib Source Eyeless Dog Chance", 100),
            ("Gib Source Forest Giant Chance", 100),
            ("Gib Source Cadaver Bloom Chance", 100),
            ("Gib Source Creature Mod Chance", 100),
            ("Gib Source Stranger Chainsaw Chance", 100)
        };

        /// <summary>
        /// Runs the migration. Any failure logs one error and startup continues with the file as it
        /// was, which the atomic write guarantees; the config then saves nothing this session, since
        /// saving would write the new keys at their defaults and those would outrank the old values
        /// when the migration runs again next launch.
        /// </summary>
        internal static void MigrateSafely(ConfigFile config, ManualLogSource log)
        {
            try
            {
                Migrate(config, log);
            }
            catch (Exception ex)
            {
                if (config != null)
                    config.SaveOnConfigSet = false;
                log?.LogError(
                    "[Y4NGZCompany.BloodFX] Config migration failed; settings are not saved this session, so the move runs "
                    + $"again next launch, and default settings are in force for this session: {ex}");
                try
                {
                    if (config != null && File.Exists(config.ConfigFilePath))
                        config.Reload();
                }
                catch (Exception reloadEx)
                {
                    log?.LogWarning($"[Y4NGZCompany.BloodFX] Config reload after the failed migration also failed: {reloadEx.Message}");
                }
            }
        }

        private static void Migrate(ConfigFile config, ManualLogSource log)
        {
            string path = config.ConfigFilePath;
            Dictionary<ConfigDefinition, string> values = ConfigValuesFile.Read(path);
            if (ConfigValuesFile.ReadSchemaVersion(values, MigrationSection, MigrationVersionKey) >= CurrentSchemaVersion)
                return;

            bool imported = !HasLegacyEntry(values) && ImportCompanySection(values);
            var goreDeaths = new ConfigDefinition(BloodFXConfigSections.GoreDeaths, GoreDeathsKey);
            int moved = 0;
            if (HasLegacyEntry(values))
            {
                foreach ((string oldKey, string section, string newKey) in Moves)
                {
                    var target = new ConfigDefinition(section, newKey);
                    if (values.TryGetValue(new ConfigDefinition(LegacySection, oldKey), out string value) && !values.ContainsKey(target))
                    {
                        values.Add(target, value);
                        moved++;
                    }
                }

                if (!values.ContainsKey(goreDeaths))
                    values.Add(goreDeaths, GoreDeathsFromLegacy(values));
            }

            int removed = RemoveLegacySection(values) - moved;
            ConfigValuesFile.StampSchemaVersion(values, MigrationSection, MigrationVersionKey, CurrentSchemaVersion);
            string backupPath = ConfigValuesFile.WriteAtomic(path, values, ConfigHeader, CurrentSchemaVersion);
            config.Reload();

            values.TryGetValue(goreDeaths, out string goreDeathsValue);
            log?.LogInfo(
                $"[Y4NGZCompany.BloodFX] Config schema v{CurrentSchemaVersion} migration: moved={moved}, removed={removed}, "
                + $"goreDeaths={goreDeathsValue ?? "default"}, importedFromCompanyConfig={imported}, "
                + $"backup={backupPath ?? "none"}.");
        }

        private static bool HasLegacyEntry(Dictionary<ConfigDefinition, string> values)
        {
            foreach (ConfigDefinition definition in values.Keys)
            {
                if (definition.Section == LegacySection)
                    return true;
            }

            return false;
        }

        // Copies only the [08 - Blood FX] entries of com.y4ngz.company.cfg into the values; that file is read, never written.
        private static bool ImportCompanySection(Dictionary<ConfigDefinition, string> values)
        {
            bool imported = false;
            foreach (KeyValuePair<ConfigDefinition, string> entry in ConfigValuesFile.Read(Path.Combine(Paths.ConfigPath, CompanyConfigFileName)))
            {
                if (entry.Key.Section != LegacySection)
                    continue;

                values[entry.Key] = entry.Value;
                imported = true;
            }

            return imported;
        }

        private static string GoreDeathsFromLegacy(Dictionary<ConfigDefinition, string> values)
        {
            if (values.TryGetValue(new ConfigDefinition(LegacySection, GibDeathsEnabledKey), out string gibDeaths)
                && bool.TryParse(gibDeaths, out bool on) && !on)
                return "Off";

            foreach ((string key, string oldDefault) in CustomOnlyTextDefaults)
            {
                if (values.TryGetValue(new ConfigDefinition(LegacySection, key), out string value)
                    && !string.Equals(WithoutWhitespace(value), WithoutWhitespace(oldDefault), StringComparison.OrdinalIgnoreCase))
                    return "Custom";
            }

            foreach ((string key, double oldDefault) in CustomOnlyNumberDefaults)
            {
                if (values.TryGetValue(new ConfigDefinition(LegacySection, key), out string value)
                    && !(double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) && number == oldDefault))
                    return "Custom";
            }

            return "Standard";
        }

        private static string WithoutWhitespace(string value)
        {
            var kept = new char[value.Length];
            int length = 0;
            foreach (char c in value)
            {
                if (!char.IsWhiteSpace(c))
                    kept[length++] = c;
            }

            return new string(kept, 0, length);
        }

        private static int RemoveLegacySection(Dictionary<ConfigDefinition, string> values)
        {
            var legacy = new List<ConfigDefinition>();
            foreach (ConfigDefinition definition in values.Keys)
            {
                if (definition.Section == LegacySection)
                    legacy.Add(definition);
            }

            foreach (ConfigDefinition definition in legacy)
                values.Remove(definition);

            return legacy.Count;
        }
    }
}
