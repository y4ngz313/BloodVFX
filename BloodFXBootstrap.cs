using System;
using System.IO;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine.SceneManagement;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Config surface and Harmony wiring for the blood VFX system. Assets load lazily on the
    /// first hit, so a missing bundle costs nothing at startup.
    /// </summary>
    public static class BloodFXBootstrap
    {
        private static string _configFileName;

        internal static ManualLogSource Log { get; private set; }

        internal static ConfigEntry<bool> Enabled { get; private set; }
        internal static ConfigEntry<int> WorldDecalCap { get; private set; }
        internal static ConfigEntry<int> BodyDecalCap { get; private set; }
        internal static ConfigEntry<int> CreatureBodyDecalCap { get; private set; }
        internal static ConfigEntry<bool> EnableBundyDamageBlood { get; private set; }
        internal static ConfigEntry<float> IntensityMultiplier { get; private set; }
        internal static ConfigEntry<float> BloodShine { get; private set; }
        internal static ConfigEntry<float> DecalFadeSeconds { get; private set; }
        internal static ConfigEntry<float> MaxEventsPerSecond { get; private set; }
        internal static ConfigEntry<float> MaxViewerDistance { get; private set; }
        internal static ConfigEntry<bool> SuppressVanillaBlood { get; private set; }
        internal static ConfigEntry<bool> DebugLogging { get; private set; }
        internal static ConfigEntry<bool> EnableDecalsOnRoomMaterials { get; private set; }

        // Gore deaths and bloody footprints. Gore settings are the host's: it decides the policy
        // every peer follows (see BloodFXNet).
        internal static ConfigEntry<string> GoreDeaths { get; private set; }
        internal static ConfigEntry<string> GibDeathCauses { get; private set; }
        internal static ConfigEntry<float> GibPieceLifetimeSeconds { get; private set; }
        internal static ConfigEntry<bool> HeadCanBePickedUp { get; private set; }

        // Gore rules (death chance, partial rules, one kind and chance per killer source): the
        // host's, read only while 'Gore Deaths' is Custom and carried to every peer in its policy.
        internal static BloodFXGibRuleConfig GibRuleConfig { get; private set; }

        // Impact tears (velocity, window, max limbs): the host's, read only while 'Gore Deaths' is Custom.
        internal static BloodFXGibImpactConfig GibImpactConfig { get; private set; }

        internal static ConfigEntry<int> GibSurvivorPieces { get; private set; }
        internal static ConfigEntry<int> GibChunkPieces { get; private set; }
        internal static ConfigEntry<float> GibAudioVolume { get; private set; }
        internal static ConfigEntry<bool> GibBloodPlume { get; private set; }
        internal static ConfigEntry<bool> BloodyFootprintsEnabled { get; private set; }
        internal static ConfigEntry<float> FootprintLifetimeSeconds { get; private set; }
        internal static ConfigEntry<int> FootprintBudget { get; private set; }
        internal static ConfigEntry<int> FootprintStepsFromWound { get; private set; }
        internal static ConfigEntry<int> FootprintStepsFromPool { get; private set; }

        // #1439 sustained creature streams. Local, cosmetic, per-machine settings.
        internal static ConfigEntry<bool> CreatureStreamsEnabled { get; private set; }
        internal static ConfigEntry<int> CreatureStreamsPerCreature { get; private set; }
        internal static ConfigEntry<int> CreatureStreamsMax { get; private set; }
        internal static ConfigEntry<int> CreatureStreamDecalStreams { get; private set; }
        internal static ConfigEntry<float> CreatureStreamEmissionMultiplier { get; private set; }

        // ------------------------------------------------------------- public scalars
        //
        // Cross-plugin consumers (Bundy in Y4NGZCompany) read settings, never ConfigEntry
        // objects: a scalar keeps BepInEx.Configuration out of the boundary and lets the
        // defaults below stand in unchanged when this plugin has not bound its config yet.

        /// <summary>Master switch. False before <see cref="Initialize"/> has bound the config.</summary>
        public static bool BloodFXEnabled => Enabled?.Value ?? false;

        /// <summary>Whether damage dealt to Bundy may place replicated body decals.</summary>
        public static bool BundyDamageBloodEnabled => EnableBundyDamageBlood?.Value ?? true;

        /// <summary>Most blood decals carried on one creature body.</summary>
        public static int CreatureBodyDecalCapValue => CreatureBodyDecalCap?.Value ?? 10;

        /// <summary>Config-gated diagnostics channel. One line per blood event when enabled.</summary>
        public static bool Verbose => DebugLogging?.Value ?? false;

        public static void Trace(string message)
        {
            if (!Verbose)
                return;

            Log?.LogInfo("[Y4NGZCompany.BloodFX] " + message);
        }

        internal static void Initialize(ConfigFile config, ManualLogSource logger, Harmony harmony)
        {
            Log = logger;
            // #1789: a faulting gore-signal listener's one warning goes to this plugin's log.
            BloodFXGoreSignal.WarningSink = message => Log?.LogWarning(message);
            BloodFXConfigMigration.MigrateSafely(config, logger);
            BindConfig(config);

            // BloodVFXTweaks loads after this plugin, so the chainloader lists it only once every
            // plugin is in: the first scene load asks, whether or not blood effects are on.
            _configFileName = Path.GetFileName(config.ConfigFilePath);
            SceneManager.sceneLoaded += WarnIfTweaksLoaded;

            if (!Enabled.Value)
            {
                Log?.LogInfo("[Y4NGZCompany.BloodFX] Disabled via config.");
                return;
            }

            harmony.PatchAll(typeof(BloodFXPatches));
            BloodFXRoundLifecyclePatches.Install(harmony);
            harmony.PatchAll(typeof(BloodFXDecalShieldPatches));
            TryPatchNetwork(harmony);
            BloodFXGibNetwork.Install(harmony);
            BloodFXHeadBodyHost.Install(harmony);
            BloodFXGibPrewarm.Install(harmony);
            BloodFXCreaturePrewarm.Install(harmony);
            BloodFXFootprints.Initialize(harmony);
            BloodShine.SettingChanged += (sender, args) => BloodFXBloodShine.Apply();

            Log?.LogInfo(
                "[Y4NGZCompany.BloodFX] Ready: " +
                $"worldDecalCap={WorldDecalCap.Value}, bodyDecalCap={BodyDecalCap.Value}, " +
                $"creatureBodyDecalCap={CreatureBodyDecalCap.Value}, " +
                $"bundyDamageBlood={EnableBundyDamageBlood.Value}, " +
                $"intensity={IntensityMultiplier.Value}, bloodShine={BloodShine.Value}, decalFadeSeconds={DecalFadeSeconds.Value}, "
                + $"maxEventsPerSecond={MaxEventsPerSecond.Value}, " +
                $"maxViewerDistance={MaxViewerDistance.Value}, " +
                $"suppressVanillaBlood={SuppressVanillaBlood.Value}, " +
                $"debugLogging={DebugLogging.Value}, " +
                $"goreDeaths='{GoreDeaths.Value}', " +
                (BloodFXGoreDeaths.Parse(GoreDeaths.Value) == BloodFXGoreDeathsMode.Custom
                    ? $"gibDeathCauses='{GibDeathCauses.Value}', {GibRuleConfig.Describe()}, {GibImpactConfig.Describe()}, "
                    : string.Empty) +
                $"gibPieceLifetimeSeconds={GibPieceLifetimeSeconds.Value}, headCanBePickedUp={HeadCanBePickedUp.Value}, " +
                $"gibSurvivorPieces={GibSurvivorPieces.Value}, gibChunkPieces={GibChunkPieces.Value}, " +
                $"bloodyFootprints={BloodyFootprintsEnabled.Value}, " +
                $"footprintLifetimeSeconds={FootprintLifetimeSeconds.Value}, " +
                $"footprintBudget={FootprintBudget.Value}, " +
                $"footprintStepsFromWound={FootprintStepsFromWound.Value}, " +
                $"footprintStepsFromPool={FootprintStepsFromPool.Value}, " +
                $"creatureStreams={CreatureStreamsEnabled.Value}, " +
                $"creatureStreamsPerCreature={CreatureStreamsPerCreature.Value}, " +
                $"creatureStreamsMax={CreatureStreamsMax.Value}, " +
                $"creatureStreamDecalStreams={CreatureStreamDecalStreams.Value}, " +
                $"creatureStreamEmissionMultiplier={CreatureStreamEmissionMultiplier.Value}.");
        }

        private static void WarnIfTweaksLoaded(Scene scene, LoadSceneMode mode)
        {
            SceneManager.sceneLoaded -= WarnIfTweaksLoaded;
            string line = BloodFXTweaksWarning.LineFor(Chainloader.PluginInfos.ContainsKey, _configFileName);
            if (line != null)
                Log?.LogWarning(line);
        }

        /// <summary>
        /// #1301: the network core patches apart from the blood patches, so a failure costs only the
        /// StartOfRound.Start and Disconnect hooks (and, as host, live config edits reaching the
        /// policy). The runtime driver's tick still latches the handlers, sends Hello and releases a
        /// stale latch, so the player still announces BloodVFX.
        /// </summary>
        private static void TryPatchNetwork(Harmony harmony)
        {
            try
            {
                harmony.PatchAll(typeof(BloodFXNetPatches));
                BloodFXNet.Initialize();
            }
            catch (Exception e)
            {
                Log?.LogWarning(
                    "[Y4NGZCompany.BloodFX] Network patches failed (" + e.GetType().Name + ": " + e.Message
                    + "); BloodVFX still registers its messages and announces itself to the host from its runtime "
                    + "driver, but as host it no longer follows BloodFX setting changes made in game.");
            }
        }

        private static void BindConfig(ConfigFile config)
        {
            Enabled = config.Bind(BloodFXConfigSections.General, "Blood Effects Enabled", true,
                "Shows blood from hits, wounds and deaths. Only affects you, but if the host turns it off nobody in the "
                + "lobby gets gore deaths.");

            IntensityMultiplier = config.Bind(BloodFXConfigSections.General, "Blood Amount", 1f,
                new ConfigDescription(
                    "How much blood each hit sprays and splashes; 1 is normal. Only affects you.",
                    new AcceptableValueRange<float>(0.1f, 3f)));

            BloodShine = config.Bind(BloodFXConfigSections.General, "Blood Shine", 0.1f,
                new ConfigDescription(
                    "How glossy blood on floors, walls and bodies looks in light: 0 is matte and 1 is the shiny look of earlier versions. "
                    + "Only affects you.",
                    new AcceptableValueRange<float>(0f, 1f)));

            SuppressVanillaBlood = config.Bind(BloodFXConfigSections.General, "Replace Vanilla Blood", true,
                "Hides the game's own blood pools so only BloodVFX blood shows. Only affects you.");

            GoreDeaths = config.Bind(BloodFXConfigSections.GoreDeaths, "Gore Deaths", BloodFXGoreDeaths.Standard,
                new ConfigDescription(
                    "Which deaths burst a body (nothing is left to carry back) or tear off a limb. Standard is the normal gore, "
                    + "Explosions Only keeps only explosions and the Stranger's chainsaw finisher, Off turns it off, and Custom "
                    + "follows every setting that says it needs Custom. Host decides.",
                    new AcceptableValueList<string>(BloodFXGoreDeaths.Choices)));

            GibDeathCauses = config.Bind(BloodFXConfigSections.GoreDeaths, BloodFXGoreDeaths.BurstCausesKey, BloodFXGoreDeaths.DefaultBurstCauses,
                "Causes of death that burst the body, comma-separated; a killer listed in Gore By Killer follows its own setting "
                + $"instead. Supported: {BloodFXGibCauses.SupportedNames}." + BloodFXGoreDeaths.CustomOnly);

            GibRuleConfig = BloodFXGibRuleConfig.Bind(config);
            GibImpactConfig = BloodFXGibImpactConfig.Bind(config);

            GibPieceLifetimeSeconds = config.Bind(BloodFXConfigSections.GoreDeaths, "Body Piece Lifetime", 60f,
                new ConfigDescription(
                    "Seconds the pieces of a burst body stay before they disappear. Host decides.",
                    new AcceptableValueRange<float>(10f, 300f)));

            GibSurvivorPieces = config.Bind(BloodFXConfigSections.GoreDeaths, "Big Pieces Left", BloodFXGibCounts.DefaultMaxSurvivors,
                new ConfigDescription(
                    "Most large pieces (arms, legs, torso, pelvis) a burst body leaves; explosions leave all of them. Host decides.",
                    new AcceptableValueRange<int>(0, BloodFXGibCounts.MaxSurvivorsCap)));

            GibChunkPieces = config.Bind(BloodFXConfigSections.GoreDeaths, "Small Chunks Left", BloodFXGibCounts.DefaultMaxChunks,
                new ConfigDescription(
                    "Most small flesh chunks a burst body leaves; explosions leave more. Host decides.",
                    new AcceptableValueRange<int>(0, BloodFXGibCounts.MaxChunksCap)));

            // BepInEx keeps a value a cfg already stores, so say once that an older, lower count still decides.
            if (GibSurvivorPieces.Value < BloodFXGibCounts.DefaultMaxSurvivors)
            {
                Log?.LogInfo(
                    "[Y4NGZCompany.BloodFX] Body piece counts come from your config: Big Pieces Left="
                    + $"{GibSurvivorPieces.Value}, Small Chunks Left={GibChunkPieces.Value}. The defaults are now "
                    + $"{BloodFXGibCounts.DefaultMaxSurvivors} and {BloodFXGibCounts.DefaultMaxChunks}; your "
                    + "config values win. Set them to the defaults for more body pieces.");
            }

            HeadCanBePickedUp = config.Bind(BloodFXConfigSections.GoreDeaths, "Severed Head Can Be Picked Up", true,
                "On: a severed head can be scanned, picked up and carried to the ship, where it counts as a recovered body. "
                + "Off: the head stays where it fell and the body counts as lost. Host decides.");

            GibAudioVolume = config.Bind(BloodFXConfigSections.GoreDeaths, "Burst Sound Volume", BloodFXGibAudioPlan.DefaultVolume,
                new ConfigDescription(
                    "Volume of a body bursting and its pieces landing; 0 mutes it. Only affects you.",
                    new AcceptableValueRange<float>(0f, BloodFXGibAudioPlan.MaxVolume)));

            GibBloodPlume = config.Bind(BloodFXConfigSections.GoreDeaths, "Burst Blood Cloud", true,
                "Shows a cloud of blood where a body bursts; turn it off if it costs frames. Only affects you.");

            WorldDecalCap = config.Bind(BloodFXConfigSections.WallsAndFloors, "Max Wall And Floor Blood", 48,
                new ConfigDescription(
                    "Most blood splashes on walls and floors at once; past this the oldest fades, and 0 places none. "
                    + "Only affects you.",
                    new AcceptableValueRange<int>(0, 256)));

            DecalFadeSeconds = config.Bind(BloodFXConfigSections.WallsAndFloors, "Old Blood Fade Time", 1.2f,
                new ConfigDescription(
                    "Seconds an old splash takes to fade when a limit is reached; 0 removes it at once. Only affects you.",
                    new AcceptableValueRange<float>(0f, 10f)));

            BodyDecalCap = config.Bind(BloodFXConfigSections.Bodies, "Max Blood On Each Player", 8,
                new ConfigDescription(
                    "Most blood wounds shown on one player's body; the oldest fades when a new one comes, and 0 turns body "
                    + "blood off. Only affects you.",
                    new AcceptableValueRange<int>(0, 16)));

            CreatureBodyDecalCap = config.Bind(BloodFXConfigSections.Bodies, "Max Blood On Each Creature", 10,
                new ConfigDescription(
                    "Most blood marks shown on one creature's body; 0 turns them off. Only affects you.",
                    new AcceptableValueRange<int>(0, 24)));

            EnableBundyDamageBlood = config.Bind(BloodFXConfigSections.Bodies, "Blood On Bundy", true,
                "Shows blood on Bundy when he takes damage. Only affects you.");

            BloodyFootprintsEnabled = config.Bind(BloodFXConfigSections.Footprints, "Bloody Footprints Enabled", true,
                "Leaves a short trail of bloody boot prints after a wound or after stepping in a fresh blood pool. Only "
                + "affects you, but other players' prints show only when the host has it on.");

            FootprintLifetimeSeconds = config.Bind(BloodFXConfigSections.Footprints, "Footprint Fade Time", 45f,
                new ConfigDescription(
                    "Seconds a bloody footprint stays before it fades. Only affects you.",
                    new AcceptableValueRange<float>(5f, 300f)));

            FootprintBudget = config.Bind(BloodFXConfigSections.Footprints, "Max Footprints", 64,
                new ConfigDescription(
                    "Most bloody footprints shown at once, all players together; 0 shows none. Only affects you.",
                    new AcceptableValueRange<int>(0, 256)));

            FootprintStepsFromWound = config.Bind(BloodFXConfigSections.Footprints, "Steps After A Wound", 8,
                new ConfigDescription(
                    "Bloody steps your character leaves after a bleeding wound; 0 for none. Only affects your own trail.",
                    new AcceptableValueRange<int>(0, 32)));

            FootprintStepsFromPool = config.Bind(BloodFXConfigSections.Footprints, "Steps After A Blood Pool", 14,
                new ConfigDescription(
                    "Bloody steps your character leaves after walking through a blood pool; 0 for none. Only affects your "
                    + "own trail.",
                    new AcceptableValueRange<int>(0, 32)));

            CreatureStreamsEnabled = config.Bind(BloodFXConfigSections.CreatureBlood, "Creature Streams Enabled", true,
                "Lets creature mods open steady, pulsing blood streams, for example a creature feeding through pipes. Only "
                + "affects you.");

            CreatureStreamsPerCreature = config.Bind(BloodFXConfigSections.CreatureBlood, "Max Streams Per Creature", 6,
                new ConfigDescription(
                    "Most blood streams one creature can have open at once. Only affects you.",
                    new AcceptableValueRange<int>(BloodFXCreatureStreamSettings.MinPerCreature, BloodFXCreatureStreamSettings.MaxPerCreature)));

            CreatureStreamsMax = config.Bind(BloodFXConfigSections.CreatureBlood, "Max Streams Total", 12,
                new ConfigDescription(
                    "Most creature blood streams open at once; at the limit a nearer stream replaces the farthest. Only "
                    + "affects you.",
                    new AcceptableValueRange<int>(BloodFXCreatureStreamSettings.MinMax, BloodFXCreatureStreamSettings.MaxMax)));

            CreatureStreamDecalStreams = config.Bind(BloodFXConfigSections.CreatureBlood, "Streams That Splash Walls", 6,
                new ConfigDescription(
                    "How many of the streams nearest you splash blood on walls and floors; 0 for none. Only affects you.",
                    new AcceptableValueRange<int>(BloodFXCreatureStreamSettings.MinDecalStreams, BloodFXCreatureStreamSettings.MaxDecalStreams)));

            CreatureStreamEmissionMultiplier = config.Bind(BloodFXConfigSections.CreatureBlood, "Stream Thickness", 4f,
                new ConfigDescription(
                    "How thick creature blood streams flow; 1 is the thinnest. Only affects you.",
                    new AcceptableValueRange<float>(BloodFXCreatureStreamSettings.MinEmissionMultiplier, BloodFXCreatureStreamSettings.MaxEmissionMultiplier)));

            MaxEventsPerSecond = config.Bind(BloodFXConfigSections.Performance, "Max Blood Bursts Per Second", 2f,
                new ConfigDescription(
                    "Most blood bursts one player can make per second; extra hits still leave a body wound, and 0 means no "
                    + "limit. Only affects you.",
                    new AcceptableValueRange<float>(0f, 20f)));

            MaxViewerDistance = config.Bind(BloodFXConfigSections.Performance, "Hide Blood Farther Than", 100f,
                new ConfigDescription(
                    "Hits farther than this many metres from you make no spray or splash; body blood and death pools still "
                    + "show, and 0 means any distance. Only affects you.",
                    new AcceptableValueRange<float>(0f, 500f)));

            EnableDecalsOnRoomMaterials = config.Bind(BloodFXConfigSections.Advanced, "Show Blood On Facility Walls", true,
                "Lets blood show on facility walls and tiles that would otherwise hide it. Only affects you.");

            DebugLogging = config.Bind(BloodFXConfigSections.Advanced, "Debug Logging", false,
                "Writes one log line per blood event, for bug reports. Only affects you.");
        }
    }
}
