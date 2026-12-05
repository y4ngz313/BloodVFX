using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using Y4NGZCompany.Experience.BloodFX;

namespace Y4NGZBloodFX
{
    /// <summary>
    /// Blood and gore visual effects.
    ///
    /// The system owns its own Harmony instance and its own config file. Blood events are
    /// client-local presentations of something the game (or another plugin) has already replicated.
    /// Its own netcode (#1301, BloodFXNet) is Unity Netcode named messages only
    /// (<c>Y4NGZ.BloodFX.*.v1</c>): the capability handshake and host policy, gib claims, outcomes
    /// and join snapshots, and the footprint relay and join snapshot. No RPCs and no
    /// NetworkBehaviour, so there is nothing to netcode-patch.
    /// Consumers treat this plugin as a soft dependency and degrade without it.
    ///
    /// #393: Awake-only by design — this class has no Update/LateUpdate and no OnDestroy, so it
    /// keeps nothing alive on BepInEx's shared manager object and is immune to that object being
    /// destroyed by another mod's cleanup. Per-frame work runs on the self-owned HideAndDontSave +
    /// DontDestroyOnLoad <c>Y4NGZCompany_BloodFXRuntime</c> object (BloodFXRuntimeDriver, #1301),
    /// never here.
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class BloodFXPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.y4ngz.bloodfx";
        public const string PluginName = "BloodVFX";
        public const string PluginVersion = "1.1.9";

        public static BloodFXPlugin Instance { get; private set; }

        public static ManualLogSource Log { get; private set; }

        private Harmony _harmony;

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            _harmony = new Harmony(PluginGuid);
            BloodFXBootstrap.Initialize(Config, Logger, _harmony);

            Log.LogInfo($"{PluginName} {PluginVersion} loaded.");
        }
    }
}
