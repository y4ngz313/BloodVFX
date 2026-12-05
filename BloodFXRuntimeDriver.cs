using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The one per-frame host for BloodFX runtime work (#1301). <c>BloodFXPlugin</c> stays
    /// Awake-only (#393), so per-frame work lives on this self-owned GameObject instead of
    /// BepInEx's shared manager object, which another mod's cleanup can destroy.
    ///
    /// <para>Created lazily by <see cref="Ensure"/> (first <c>StartOfRound.Start</c>, or the first
    /// <see cref="AddTick"/>), HideAndDontSave and DontDestroyOnLoad, so it survives scene loads
    /// and lobbies. Each frame it ticks <see cref="BloodFXNet"/> first, then every registered
    /// feature tick in registration order. A throwing tick is logged once and keeps running; it
    /// never stops the ticks after it.</para>
    /// </summary>
    internal sealed class BloodFXRuntimeDriver : MonoBehaviour
    {
        internal const string ObjectName = "Y4NGZCompany_BloodFXRuntime";

        private static readonly List<Action> Ticks = new List<Action>();
        private static readonly List<bool> TickFaultLogged = new List<bool>();
        private static BloodFXRuntimeDriver _instance;
        private static bool _netFaultLogged;
        private static int _fixedStepsSinceUpdate;

        /// <summary>
        /// FixedUpdate steps Unity ran this frame, before this driver's Update (#1301 gib-frame
        /// telemetry). Latched at the start of each Update; a long frame shows up as extra steps on
        /// the frame after it.
        /// </summary>
        internal static int LastFrameFixedSteps { get; private set; }

        /// <summary>The driver's own transform (a permanent, never-null key for throwaway warm-up collections), or null before <see cref="Ensure"/>.</summary>
        internal static Transform Anchor => _instance != null ? _instance.transform : null;

        /// <summary>Creates the driver object if it does not exist (or was destroyed).</summary>
        internal static void Ensure()
        {
            if (_instance != null)
                return;

            var host = new GameObject(ObjectName);
            host.hideFlags = HideFlags.HideAndDontSave;
            DontDestroyOnLoad(host);
            _instance = host.AddComponent<BloodFXRuntimeDriver>();
        }

        /// <summary>
        /// Runs <paramref name="tick"/> every frame after the network tick. Adding the same
        /// delegate twice is a no-op. Creates the driver if needed.
        /// </summary>
        internal static void AddTick(Action tick)
        {
            if (tick == null || Ticks.Contains(tick))
                return;

            Ticks.Add(tick);
            TickFaultLogged.Add(false);
            Ensure();
        }

        internal static void RemoveTick(Action tick)
        {
            int index = Ticks.IndexOf(tick);
            if (index < 0)
                return;

            Ticks.RemoveAt(index);
            TickFaultLogged.RemoveAt(index);
        }

        private void FixedUpdate()
        {
            _fixedStepsSinceUpdate++;
        }

        private void Update()
        {
            LastFrameFixedSteps = _fixedStepsSinceUpdate;
            _fixedStepsSinceUpdate = 0;
            BloodFXGibFrameCost.NoteFrame(Time.frameCount, Time.unscaledDeltaTime);

            try
            {
                BloodFXNet.Tick();
            }
            catch (Exception ex)
            {
                if (!_netFaultLogged)
                {
                    _netFaultLogged = true;
                    BloodFXBootstrap.Log?.LogWarning(
                        $"[Y4NGZCompany.BloodFX] Network tick failed: {ex.GetType().Name}: {ex.Message}");
                }
            }

            for (int i = 0; i < Ticks.Count; i++)
            {
                Action tick = Ticks[i];
                int countBefore = Ticks.Count;
                try
                {
                    tick();
                }
                catch (Exception ex)
                {
                    // Looked up again: the tick may have removed itself before throwing.
                    int index = Ticks.IndexOf(tick);
                    if (index >= 0 && !TickFaultLogged[index])
                    {
                        TickFaultLogged[index] = true;
                        BloodFXBootstrap.Log?.LogWarning(
                            $"[Y4NGZCompany.BloodFX] Runtime tick '{tick.Method.Name}' failed: "
                            + $"{ex.GetType().Name}: {ex.Message}");
                    }
                }

                // A tick that removed itself shifted the rest down: step back so the next one still runs this frame.
                if (Ticks.Count < countBefore && (i >= Ticks.Count || Ticks[i] != tick))
                    i--;
            }
        }

        private void OnDestroy()
        {
            if (_instance == this)
                _instance = null;
        }
    }
}
