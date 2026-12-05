using System;
using System.Collections.Generic;
using System.Diagnostics;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Round-start warm-up for gib deaths (#1301 G4).
    ///
    /// <para><b>Why.</b> The frames right after the first gib burst hitched (about 100, 425, 107 and
    /// 58 ms) while BloodFX's own work in them measured about 15 ms each: the cost was first use.
    /// Every piece, decal, plume, sound source and the head visual was made lazily on the burst
    /// frame, and each mesh, material and shader variant met the GPU for the first time while the
    /// player watched.</para>
    ///
    /// <para><b>What it does.</b> Banks, through each pool's own create path, what one blast at the
    /// caps uses (<see cref="BloodFXGibPrewarmPlan"/>): the pieces, the decals
    /// (<see cref="BloodFXDecalBank"/>), the plume pool, the sound sources (routed at play time) and one head
    /// visual. Then, once per session, the warm draw: one instance of each, dressed as a burst
    /// dresses it, on a rig 2000 m under the ship, rendered once by a throwaway disabled camera
    /// into a 16x16 temporary target, so mesh uploads and shader variants happen here. Every
    /// instance goes back to its pool and nothing stays active. A draw that throws, or a render
    /// that logs an error, falls back to <c>Shader.WarmupAllShaders</c> once per session; the draw
    /// is never tried again after a throw, and nothing warms while gib deaths cannot show.</para>
    ///
    /// <para><b>When.</b> StartOfRound.Awake (the scene load, banking then the draw; a render that
    /// logs an error there runs again on the next driver tick), the first driver tick after each
    /// <see cref="BloodFXNet.RoundCleared"/> (so every round-clear handler has returned its
    /// objects), and <c>openingDoorsSequence</c> on every machine. Top-ups add only what is
    /// missing. Skipped silently when gib deaths cannot show here or the kit is missing.</para>
    ///
    /// <para><b>Routing.</b> On <c>openingDoorsSequence</c> and later runs (never in Awake) it also
    /// resolves the ragdoll variant indices and the burst sound's mixer group
    /// (<see cref="BloodFXGibPartialNetwork.PrewarmIndices"/>, <see cref="BloodFXGibAudio.PrewarmRouting"/>).
    /// The managed code of the whole death path is compiled separately, from the main menu, by
    /// <see cref="BloodFXGibCodeWarm"/> (#1863 D5).</para>
    ///
    /// <para><b>Logs.</b> One summary line per session, then one top-up line only when a later run
    /// added something.</para>
    /// </summary>
    internal static class BloodFXGibPrewarm
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";
        private const string RigName = "Y4NGZCompany_BloodFXGibWarmDraw";
        private const string CameraName = "Y4NGZCompany_BloodFXGibWarmDrawCamera";

        /// <summary>How far under the ship (or the world origin) the warm-draw rig sits.</summary>
        private const float RigDepth = 2000f;

        private const int RenderTargetSize = 16;
        private const int RenderTargetDepthBits = 24;
        private const float CameraDistance = 4f;
        private const int PlumeSimulateSteps = 4;
        private const float GridSpacing = 0.5f;
        private const int GridColumns = 6;
        private const float DecalStandOff = 0.25f;

        private static readonly List<GameObject> LentInstances = new List<GameObject>();
        private static readonly List<GameObject> LentDecals = new List<GameObject>();
        private static readonly Application.LogCallback CountRenderErrors = OnRenderLog;

        private static bool _installed;
        private static bool _summaryLogged;
        private static bool _drawn;
        private static bool _drawDeferred;
        private static bool _topUpPending;
        private static bool _shaderFallbackUsed;
        private static int _renderErrors;
        private static string _firstRenderError;
        private static Tally _first;

        /// <summary>
        /// From the bootstrap, once, when BloodFX is enabled: the round-clear hook, the driver tick
        /// and the StartOfRound patches.
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            BloodFXNet.RoundCleared += OnRoundCleared;
            BloodFXRuntimeDriver.AddTick(Tick);
            BloodFXGibCodeWarm.Install();

            try
            {
                harmony.PatchAll(typeof(BloodFXGibPrewarmPatches));
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Gib prewarm patches failed (" + e.GetType().Name + ": " + e.Message
                    + "); gib deaths still work, their first burst may hitch.");
            }
        }

        /// <summary>StartOfRound.Awake: bank, then the warm draw; a draw that misbehaves here retries next tick.</summary>
        internal static void OnRoundAwake(StartOfRound round)
        {
            Run(round, inAwake: true);
        }

        /// <summary>openingDoorsSequence, every machine: top up whatever the last round used.</summary>
        internal static void OnDoorsOpening(StartOfRound round)
        {
            Run(round, inAwake: false);
        }

        private static void OnRoundCleared()
        {
            _topUpPending = true;
        }

        /// <summary>Per frame from the runtime driver: free unless a draw or a top-up waits.</summary>
        private static void Tick()
        {
            if (_drawDeferred)
            {
                _drawDeferred = false;
                RunDeferredDraw();
            }

            if (_topUpPending)
            {
                _topUpPending = false;
                Run(StartOfRound.Instance, inAwake: false);
            }
        }

        private static void Run(StartOfRound round, bool inAwake)
        {
            try
            {
                long started = Stopwatch.GetTimestamp();
                BloodFXGibPrewarmTargets targets = ResolveTargets();
                if (!targets.Enabled)
                    return;

                Tally tally = Bank(targets);
                if (!inAwake)
                    WarmRoundRouting(round, targets.Audio > 0);

                bool first = !_summaryLogged;
                if (!_drawn && !_drawDeferred)
                {
                    bool rendered = AttemptWarmDraw(round, targets, out bool threw, out tally.DrawTicks);
                    if (rendered)
                    {
                        _drawn = true;
                        tally.Draw = "ok";
                    }
                    else if (inAwake && !threw)
                    {
                        // Inside the scene load the render may not be ready: try once more next frame.
                        _drawDeferred = true;
                    }
                    else
                    {
                        _drawn = true;
                        Fallback(threw);
                        tally.Draw = "fallback";
                    }
                }

                tally.TotalTicks = Stopwatch.GetTimestamp() - started;
                if (first)
                {
                    if (_drawDeferred)
                    {
                        _first = tally;
                        return;
                    }

                    LogSummary(tally);
                    return;
                }

                if (tally.Added > 0)
                {
                    BloodFXBootstrap.Log?.LogInfo(
                        LogPrefix + $"Gib prewarm top-up: pieces=+{tally.Pieces} plume=+{tally.Plume} decals=+{tally.Decals} "
                        + $"head=+{tally.Head} audio=+{tally.Audio} in {Ms(tally.TotalTicks)} ms.");
                }
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Gib prewarm failed (" + e.GetType().Name + ": " + e.Message + "); the round goes on, the first gib may hitch.");
            }
        }

        /// <summary>
        /// What only resolves once the round's players exist (openingDoorsSequence and later, never
        /// StartOfRound.Awake, where the local player is not there yet): the ragdoll variant
        /// indices and the burst sound's mixer group. Both are idempotent.
        /// </summary>
        private static void WarmRoundRouting(StartOfRound round, bool audio)
        {
            if (round == null)
                return;

            try
            {
                BloodFXGibPartialNetwork.PrewarmIndices();
                if (audio)
                    BloodFXGibAudio.PrewarmRouting(round);
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Gib routing prewarm failed (" + e.GetType().Name + ": " + e.Message + "); the first gib resolves it itself.");
            }
        }

        /// <summary>The Awake draw misbehaved: draw again now, outside the scene load, and log the session summary.</summary>
        private static void RunDeferredDraw()
        {
            try
            {
                BloodFXGibPrewarmTargets targets = ResolveTargets();
                if (!targets.Enabled)
                {
                    // Gib deaths turned off since Awake: no draw and no shader fallback; the next
                    // run that finds them on draws instead.
                    _first.Draw = "skipped";
                    if (!_summaryLogged)
                        LogSummary(_first);
                    return;
                }

                bool rendered = AttemptWarmDraw(StartOfRound.Instance, targets, out bool threw, out long drawTicks);
                _drawn = true;
                if (rendered)
                {
                    _first.Draw = "ok(next frame)";
                }
                else
                {
                    Fallback(threw);
                    _first.Draw = "fallback";
                }

                _first.DrawTicks += drawTicks;
                _first.TotalTicks += drawTicks;
                if (!_summaryLogged)
                    LogSummary(_first);
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Gib prewarm warm draw failed (" + e.GetType().Name + ": " + e.Message + "); the first gib may hitch.");
            }
        }

        /// <summary>
        /// The warm draw, timed. True when it rendered cleanly. False when the render threw or
        /// logged an error, or (<paramref name="threw"/>) when the draw threw outside the render;
        /// the lent instances are back either way (<see cref="TryWarmDraw"/>'s finally).
        /// </summary>
        private static bool AttemptWarmDraw(StartOfRound round, in BloodFXGibPrewarmTargets targets, out bool threw, out long ticks)
        {
            _renderErrors = 0;
            _firstRenderError = null;
            threw = false;
            bool rendered = false;
            long start = Stopwatch.GetTimestamp();
            try
            {
                rendered = TryWarmDraw(round, targets);
            }
            catch (Exception e)
            {
                threw = true;
                _firstRenderError = e.GetType().Name + ": " + e.Message;
            }

            ticks = Stopwatch.GetTimestamp() - start;
            return rendered;
        }

        private static BloodFXGibPrewarmTargets ResolveTargets()
        {
            // The host's policy decides whether gibs show here, so a client whose own 'Gore Deaths'
            // is Off still banks once the host's policy grants them.
            bool gibDeaths = (BloodFXBootstrap.Enabled?.Value ?? false)
                             && (BloodFXGoreDeaths.Parse(BloodFXBootstrap.GoreDeaths?.Value) != BloodFXGoreDeathsMode.Off
                                 || BloodFXNet.Policy.GibAllowed);
            if (!gibDeaths)
                return default;

            bool kit = BloodFXAssets.HasGibAssets;
            return BloodFXGibPrewarmPlan.Targets(
                gibDeaths,
                kit,
                BloodFXBootstrap.GibBloodPlume?.Value ?? false,
                kit ? BloodFXAssets.PlumePrefabs.Length : 0);
        }

        private static Tally Bank(in BloodFXGibPrewarmTargets targets)
        {
            var tally = new Tally { Draw = "skipped" };
            long mark = Stopwatch.GetTimestamp();
            tally.Pieces = BloodFXGibPieces.Prewarm(targets);
            tally.PiecesTicks = Lap(ref mark);
            tally.Decals = BloodFXDecalBank.Prewarm();
            tally.DecalsTicks = Lap(ref mark);
            tally.Plume = targets.Plume > 0 ? BloodFXGibParticles.Prewarm() : 0;
            tally.PlumeTicks = Lap(ref mark);
            tally.Head = targets.HeadVisual > 0 ? BloodFXHeadBody.PrewarmVisual() : 0;
            tally.HeadTicks = Lap(ref mark);
            tally.Audio = targets.Audio > 0 ? BloodFXGibAudio.Prewarm() : 0;
            tally.AudioTicks = Lap(ref mark);
            return tally;
        }

        // ------------------------------------------------------------------ warm draw

        /// <summary>
        /// One render of every banked kind on a rig far under the ship. True when the render ran
        /// without throwing or logging an error. Every lent instance is back in its pool and the
        /// rig and camera are gone when this returns, whatever happened.
        /// </summary>
        private static bool TryWarmDraw(StartOfRound round, in BloodFXGibPrewarmTargets targets)
        {
            Transform elevator = round != null ? round.elevatorTransform : null;
            Vector3 anchor = (elevator != null ? elevator.position : Vector3.zero) + Vector3.down * RigDepth;

            var rig = new GameObject(RigName);
            rig.hideFlags = HideFlags.HideAndDontSave;
            rig.transform.SetPositionAndRotation(anchor, Quaternion.identity);

            GameObject cameraObject = null;
            Camera camera = null;
            RenderTexture target = null;
            bool rendered = false;
            try
            {
                Material suit = ResolveWarmSuit(round);
                BloodFXGibPieces.LendWarmDraw(rig.transform, suit, LentInstances);
                if (targets.DrawHead)
                {
                    GameObject head = BloodFXHeadBody.LendWarmVisual(rig.transform, new Vector3(0f, -GridSpacing * 3f, 0f), suit);
                    if (head != null)
                        LentInstances.Add(head);
                }

                // Each decal stands just in front of a grid cell and projects onto the piece there.
                BloodFXDecalBank.TakeWarmDrawSet(LentDecals);
                for (int i = 0; i < LentDecals.Count; i++)
                {
                    GameObject decal = LentDecals[i];
                    if (decal == null)
                        continue;

                    Transform node = decal.transform;
                    node.SetParent(rig.transform, false);
                    node.localPosition = GridCell(i) + Vector3.back * DecalStandOff;
                    node.localRotation = Quaternion.identity;
                    decal.SetActive(true);
                }

                if (targets.DrawPlume)
                {
                    GameObject plume = BloodFXGibParticles.LendWarmDraw(anchor);
                    if (plume != null)
                        LentInstances.Add(plume);
                }

                int mask = 1 << BloodFXGibPieces.GibLayer;
                mask |= LayersOf(LentInstances);
                mask |= LayersOf(LentDecals);

                cameraObject = new GameObject(CameraName);
                cameraObject.hideFlags = HideFlags.HideAndDontSave;
                cameraObject.transform.SetPositionAndRotation(anchor + Vector3.back * CameraDistance, Quaternion.identity);
                camera = cameraObject.AddComponent<Camera>();
                camera.enabled = false;
                camera.nearClipPlane = 0.05f;
                camera.farClipPlane = 20f;
                camera.fieldOfView = 60f;
                camera.cullingMask = mask;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.black;
                camera.useOcclusionCulling = false;
                target = RenderTexture.GetTemporary(RenderTargetSize, RenderTargetSize, RenderTargetDepthBits);
                camera.targetTexture = target;

                Application.logMessageReceived += CountRenderErrors;
                try
                {
                    camera.Render();
                    rendered = _renderErrors == 0;
                }
                catch (Exception e)
                {
                    _firstRenderError = e.GetType().Name + ": " + e.Message;
                }
                finally
                {
                    Application.logMessageReceived -= CountRenderErrors;
                }
            }
            finally
            {
                if (camera != null)
                    camera.targetTexture = null;
                if (cameraObject != null)
                    Object.Destroy(cameraObject);
                if (target != null)
                    RenderTexture.ReleaseTemporary(target);

                ReturnLent();
                Object.Destroy(rig);
            }

            return rendered;
        }

        private static void ReturnLent()
        {
            try
            {
                BloodFXGibPieces.ReturnWarmDraw();
            }
            catch (Exception e)
            {
                WarnReturn("pieces", e);
            }

            try
            {
                BloodFXHeadBody.ReturnWarmVisual();
            }
            catch (Exception e)
            {
                WarnReturn("head visual", e);
            }

            try
            {
                for (int i = 0; i < LentDecals.Count; i++)
                {
                    if (LentDecals[i] != null)
                        BloodFXDecalBank.Return(LentDecals[i]);
                }
            }
            catch (Exception e)
            {
                WarnReturn("decals", e);
            }

            try
            {
                BloodFXGibParticles.ReturnWarmDraw();
            }
            catch (Exception e)
            {
                WarnReturn("plume", e);
            }

            LentInstances.Clear();
            LentDecals.Clear();
        }

        private static void WarnReturn(string what, Exception e)
        {
            BloodFXBootstrap.Log?.LogWarning(
                LogPrefix + "Gib prewarm could not return its warm-draw " + what + " (" + e.GetType().Name + ": " + e.Message
                + "); the rig is destroyed with anything left on it.");
        }

        /// <summary>
        /// The draw threw, or its render threw or logged an error: warm every shader once per
        /// session instead. Callers reach this only while gib deaths can show.
        /// </summary>
        private static void Fallback(bool threw)
        {
            string reason = threw
                ? "threw " + _firstRenderError
                : $"{_renderErrors} error(s), first: {_firstRenderError ?? "none"}";
            BloodFXBootstrap.Log?.LogWarning(
                LogPrefix + $"Gib prewarm warm draw failed ({reason}); "
                + (_shaderFallbackUsed ? "shaders were already warmed this session." : "warming every shader instead."));
            if (_shaderFallbackUsed)
                return;

            _shaderFallbackUsed = true;
            Shader.WarmupAllShaders();
        }

        private static void OnRenderLog(string condition, string stackTrace, LogType type)
        {
            if (type != LogType.Error && type != LogType.Exception && type != LogType.Assert)
                return;

            _renderErrors++;
            if (_firstRenderError == null)
                _firstRenderError = condition;
        }

        /// <summary>The local player's suit, else suit 0: the material a burst would dress the pieces in.</summary>
        private static Material ResolveWarmSuit(StartOfRound round)
        {
            PlayerControllerB local = round != null ? round.localPlayerController : null;
            Material suit = local != null ? BloodFXGibPieces.ResolveSuit(local.currentSuitID) : null;
            if (suit == null)
                suit = BloodFXGibPieces.ResolveSuit(0);

            return suit;
        }

        private static Vector3 GridCell(int index)
        {
            return new Vector3(
                (index % GridColumns - (GridColumns - 1) * 0.5f) * GridSpacing,
                (index / GridColumns - 1.5f) * GridSpacing,
                0f);
        }

        private static int LayersOf(List<GameObject> instances)
        {
            int mask = 0;
            for (int i = 0; i < instances.Count; i++)
            {
                if (instances[i] != null)
                    mask |= LayersOf(instances[i].transform);
            }

            return mask;
        }

        private static int LayersOf(Transform node)
        {
            int mask = 1 << node.gameObject.layer;
            for (int i = 0; i < node.childCount; i++)
                mask |= LayersOf(node.GetChild(i));

            return mask;
        }

        // ------------------------------------------------------------------ logging

        private static void LogSummary(in Tally tally)
        {
            _summaryLogged = true;
            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Gib prewarm: pieces={tally.Pieces} plume={tally.Plume} decals={tally.Decals} head={tally.Head} "
                + $"audio={tally.Audio} warmDraw={tally.Draw} in {Ms(tally.TotalTicks)} ms (pieces {Ms(tally.PiecesTicks)}, "
                + $"decals {Ms(tally.DecalsTicks)}, plume {Ms(tally.PlumeTicks)}, head {Ms(tally.HeadTicks)}, "
                + $"audio {Ms(tally.AudioTicks)}, draw {Ms(tally.DrawTicks)}).");
        }

        private static long Lap(ref long mark)
        {
            long now = Stopwatch.GetTimestamp();
            long lap = now - mark;
            mark = now;
            return lap;
        }

        private static string Ms(long ticks)
        {
            return (ticks * 1000d / Stopwatch.Frequency).ToString("0.0");
        }

        /// <summary>What one prewarm run added and how long each stage took.</summary>
        private struct Tally
        {
            internal int Pieces;
            internal int Decals;
            internal int Plume;
            internal int Head;
            internal int Audio;
            internal string Draw;
            internal long PiecesTicks;
            internal long DecalsTicks;
            internal long PlumeTicks;
            internal long HeadTicks;
            internal long AudioTicks;
            internal long DrawTicks;
            internal long TotalTicks;

            internal int Added => Pieces + Decals + Plume + Head + Audio;
        }
    }

    /// <summary>
    /// The gib prewarm's hooks (#1301 G4), registered by <see cref="BloodFXGibPrewarm.Install"/>.
    ///
    ///   StartOfRound.Awake                  every peer, each time the ship scene loads: bank and
    ///                                       the session's warm draw, before any round can gib.
    ///   StartOfRound.openingDoorsSequence   every peer as the ship lands (a client never runs
    ///                                       StartGame): top up what the last round used.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXGibPrewarmPatches
    {
        [HarmonyPatch(typeof(StartOfRound), "Awake")]
        [HarmonyPostfix]
        private static void StartOfRoundAwakePostfix(StartOfRound __instance)
        {
            BloodFXGibPrewarm.OnRoundAwake(__instance);
        }

        [HarmonyPatch(typeof(StartOfRound), "openingDoorsSequence")]
        [HarmonyPostfix]
        private static void OpeningDoorsSequencePostfix(StartOfRound __instance)
        {
            BloodFXGibPrewarm.OnDoorsOpening(__instance);
        }
    }
}
