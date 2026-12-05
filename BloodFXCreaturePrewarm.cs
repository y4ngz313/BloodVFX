using System;
using System.Collections.Generic;
using System.Diagnostics;
using HarmonyLib;
using UnityEngine;
using UnityEngine.VFX;
using Object = UnityEngine.Object;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Round-start warm-up for creature blood (#1439 W10-1, Y4NGZUpgrades#765).
    ///
    /// <para><b>Why.</b> The first chainsaw hit on a creature hitched hard. That hit was the first
    /// use of the wound set's VFX Graphs (the gush with its drip, the floor splash), the slash pool
    /// and the body mark projector. Each one was instantiated and switched on for the first time on
    /// the hit frame.</para>
    ///
    /// <para><b>What it does.</b> Builds a plan with <see cref="BloodFXCreaturePrewarmPlan"/>: one wound
    /// set made through the wound rig's own create path, every slash slot and one body mark. Each
    /// one is switched on for one frame on a rig 2000 m under the ship, at most
    /// <see cref="BloodFXCreaturePrewarmPlan.MaxActivationsPerFrame"/> per frame, and a VFX Graph is
    /// stepped once (<c>Simulate(1/60 s, 4)</c>). On the next frame each one goes back. The wound
    /// set is parked into the wound book's idle pool, so the first real wound rents it. A slash
    /// slot is parked and not live, so the first real slash plays it exactly as it plays a new
    /// slot. The body mark is destroyed. Nothing is switched on in the request's own frame.</para>
    ///
    /// <para><b>When.</b> StartOfRound.Awake and openingDoorsSequence on every machine, and
    /// <see cref="BloodFXCreatureBlood.PrewarmCreatureBlood"/>. A request while a run is going, or
    /// with nothing missing, adds no work. If the round clears or a switch the plan needed turns off
    /// mid-run, everything is returned at once and the run stops. Presentation only: nothing is
    /// sent.</para>
    ///
    /// <para><b>Logs.</b> One summary per session. After that, a top-up line only when a later run
    /// added something.</para>
    /// </summary>
    internal static class BloodFXCreaturePrewarm
    {
        internal const string TriggerAwake = "awake";
        internal const string TriggerDoors = "doors";
        internal const string TriggerApi = "api";

        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Creature] ";
        private const string RigName = "Y4NGZCompany_BloodFXCreatureWarm";

        /// <summary>How far under the ship (or the world origin) the rig sits, as the gib warm draw's.</summary>
        private const float RigDepth = 2000f;

        private const float SimulateStepSeconds = 1f / 60f;
        private const uint SimulateSteps = 4u;

        private static readonly BloodFXCreaturePrewarmStep[] Steps =
            new BloodFXCreaturePrewarmStep[BloodFXCreaturePrewarmPlan.MaxSteps(BloodFXCreatureSlashBook.PoolSize)];

        // PlaceCreatureBodyMark's profile at scale 1.
        private static readonly BloodFXBodyDecals.Profile MarkProfile = new BloodFXBodyDecals.Profile(
            BloodFXCreatureMarkRule.Radius,
            BloodFXCreatureMarkRule.MinWidth,
            BloodFXCreatureMarkRule.MaxWidth,
            BloodFXCreatureMarkRule.Depth,
            BloodFXCreatureMarkRule.FrontMargin,
            BloodFXCreatureMarkRule.HeavyScale);

        private static readonly List<VisualEffect> ScratchEffects = new List<VisualEffect>(4);
        private static readonly Action TickAction = Tick;
        private static readonly Action RoundClearedAction = OnRoundCleared;

        private static bool _installed;
        private static bool _hooked;
        private static bool _running;
        private static bool _summaryLogged;
        private static bool _bodyWarm;
        private static bool _planWounds;
        private static bool _planMarks;
        private static int _count;
        private static int _next;
        private static int _lentFrom;
        private static int _woundStepsLeft;
        private static int _requestFrame;
        private static string _trigger;
        private static GameObject _rig;
        private static GameObject _lentSplash;
        private static GameObject _bodyMark;
        private static Tally _tally;

        /// <summary>From the bootstrap, once, when BloodFX is enabled: the round-clear hook, the driver tick and the StartOfRound patches.</summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            EnsureHooks();

            try
            {
                harmony.PatchAll(typeof(BloodFXCreaturePrewarmPatches));
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Creature blood prewarm patches failed (" + e.GetType().Name + ": " + e.Message
                    + "); creature blood still works, its first wound may hitch unless another mod requests the prewarm.");
            }
        }

        /// <summary>
        /// Plan and schedule the prewarm (synchronous here: the gates, the bundle open when it was
        /// never opened, the plan). True when work was scheduled, a run is going, or nothing is
        /// missing; false when Blood FX is off or the bundle is unavailable.
        /// </summary>
        internal static bool Request(string trigger)
        {
            try
            {
                bool blood = BloodFXBootstrap.Enabled?.Value ?? false;
                if (!blood)
                    return false;

                if (_running)
                    return true;

                bool wounds = BloodFXCreatureWound.WoundsEnabled();
                int cap = BodyMarkCap();
                if (!BloodFXCreaturePrewarmPlan.Wanted(blood, wounds, cap))
                    return true;

                long started = Stopwatch.GetTimestamp();
                bool opens = BloodFXCreaturePrewarmPlan.NeedsOpen(blood, wounds, cap, BloodFXAssets.IsLoaded);
                bool available = BloodFXAssets.IsAvailable;
                long openTicks = opens ? Stopwatch.GetTimestamp() - started : 0L;
                if (!available)
                    return false;

                BloodFXCreaturePrewarmInputs inputs = ReadInputs(blood, wounds, cap, available);
                int count = BloodFXCreaturePrewarmPlan.Build(in inputs, Steps);
                if (count == 0)
                    return true;

                Schedule(count, trigger, openTicks, Stopwatch.GetTimestamp() - started - openTicks);
                return true;
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Creature blood prewarm request failed (" + e.GetType().Name + ": " + e.Message
                    + "); creature blood still works, its first wound may hitch.");
                return false;
            }
        }

        /// <summary>
        /// No run is going and the current plan has nothing left to warm. Also true when nothing can
        /// show here. Never opens the bundle: an unopened bundle that something needs reads as not warm.
        /// </summary>
        internal static bool IsComplete()
        {
            if (_running)
                return false;

            bool blood = BloodFXBootstrap.Enabled?.Value ?? false;
            bool wounds = BloodFXCreatureWound.WoundsEnabled();
            int cap = BodyMarkCap();
            if (BloodFXCreaturePrewarmPlan.NeedsOpen(blood, wounds, cap, BloodFXAssets.IsLoaded))
                return false;

            if (!BloodFXCreaturePrewarmPlan.Wanted(blood, wounds, cap))
                return true;

            BloodFXCreaturePrewarmInputs inputs = ReadInputs(blood, wounds, cap, BloodFXAssets.IsAvailable);
            return BloodFXCreaturePrewarmPlan.Build(in inputs, Steps) == 0;
        }

        private static void EnsureHooks()
        {
            if (_hooked)
                return;

            _hooked = true;
            BloodFXNet.RoundCleared += RoundClearedAction;
            BloodFXRuntimeDriver.AddTick(TickAction);
        }

        private static void Schedule(int count, string trigger, long openTicks, long planTicks)
        {
            _count = count;
            _next = 0;
            _lentFrom = 0;
            _woundStepsLeft = 0;
            _planWounds = false;
            _planMarks = false;
            for (int i = 0; i < count; i++)
            {
                BloodFXCreaturePrewarmItem item = Steps[i].Item;
                if (IsWoundStep(item))
                    _woundStepsLeft++;

                if (item == BloodFXCreaturePrewarmItem.BodyMark)
                    _planMarks = true;
                else
                    _planWounds = true;
            }

            _requestFrame = Time.frameCount;
            _trigger = trigger;
            _lentSplash = null;
            _bodyMark = null;
            _tally = new Tally { OpenTicks = openTicks, WorkTicks = planTicks };
            EnsureHooks();
            _running = true;
        }

        private static void OnRoundCleared()
        {
            if (_running)
                Cancel("the round was cleared");
        }

        /// <summary>Per frame from the runtime driver: free unless a run is going. Returns last frame's batch, then shows the next.</summary>
        private static void Tick()
        {
            if (!_running || Time.frameCount == _requestFrame)
                return;

            long started = Stopwatch.GetTimestamp();
            try
            {
                if (!GatesHold())
                {
                    Cancel("a switch it needed turned off");
                    return;
                }

                Retire();
                if (_next >= _count)
                {
                    _tally.WorkTicks += Stopwatch.GetTimestamp() - started;
                    Finish();
                    return;
                }

                ShowBatch();
                _tally.Frames++;
                _tally.WorkTicks += Stopwatch.GetTimestamp() - started;
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Creature blood prewarm stopped (" + e.GetType().Name + ": " + e.Message
                    + "); what it lent goes back, the first creature wound may hitch.");
                Cancel("it failed");
            }
        }

        /// <summary>Blood is still on, and nothing the plan counted on (wounds, body marks) turned off.</summary>
        private static bool GatesHold()
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false))
                return false;

            if (_planWounds && !BloodFXCreatureWound.WoundsEnabled())
                return false;

            return !_planMarks || BodyMarkCap() > 0;
        }

        /// <summary>Every step of the next frame of the plan, switched on under the rig.</summary>
        private static void ShowBatch()
        {
            Transform rig = EnsureRig();
            int frame = Steps[_next].Frame;
            _lentFrom = _next;
            while (_next < _count && Steps[_next].Frame == frame)
            {
                BloodFXCreaturePrewarmStep step = Steps[_next];

                // Counted as lent before it runs, so the next retire returns a step that threw halfway.
                _next++;
                try
                {
                    Show(in step, rig);
                }
                catch (Exception e)
                {
                    Warn("show", in step, e);
                }
            }
        }

        private static void Show(in BloodFXCreaturePrewarmStep step, Transform rig)
        {
            switch (step.Item)
            {
                case BloodFXCreaturePrewarmItem.WoundGush:
                    // A wound opened since the plan was made has warmed the graphs itself.
                    if (BloodFXCreatureWound.PrewarmWoundSetPooled
                        || !BloodFXCreatureWound.PrewarmLendWoundSet(out GameObject gush, out _lentSplash))
                    {
                        return;
                    }

                    Activate(gush, rig);
                    _tally.Wound++;
                    return;

                case BloodFXCreaturePrewarmItem.WoundSplash:
                    if (_lentSplash == null)
                        return;

                    Activate(_lentSplash, rig);
                    _tally.Splash++;
                    return;

                case BloodFXCreaturePrewarmItem.Slash:
                    GameObject slash = BloodFXCreatureWound.PrewarmLendSlash(step.Slot);
                    if (slash == null)
                        return;

                    Activate(slash, rig);
                    _tally.Slash++;
                    return;

                case BloodFXCreaturePrewarmItem.BodyMark:
                    GameObject prefab = BloodFXAssets.BodyPrefab;
                    if (prefab == null)
                        return;

                    // PlaceCreatureBodyMark's placement without its registration: the projector is
                    // made active under the active rig and sized as a real mark.
                    _bodyMark = BloodFXBodyDecals.SpawnAt(rig, rig.position, Vector3.down, in MarkProfile, false, true, prefab, out _);
                    _bodyWarm = true;
                    _tally.Body++;
                    return;
            }
        }

        /// <summary>
        /// Switch <paramref name="instance"/> on under the active rig and step its graphs once. It is
        /// turned off under its inactive parent first, so it is posed before it turns on.
        /// </summary>
        private static void Activate(GameObject instance, Transform rig)
        {
            instance.SetActive(false);
            Transform node = instance.transform;
            node.SetParent(rig, false);
            node.localPosition = Vector3.zero;
            node.localRotation = Quaternion.identity;
            instance.SetActive(true);

            instance.GetComponentsInChildren(false, ScratchEffects);
            for (int i = 0; i < ScratchEffects.Count; i++)
            {
                if (ScratchEffects[i] != null)
                    ScratchEffects[i].Simulate(SimulateStepSeconds, SimulateSteps);
            }

            ScratchEffects.Clear();
        }

        /// <summary>Return last frame's batch to where it came from. Nothing it lent stays active.</summary>
        private static void Retire()
        {
            for (int i = _lentFrom; i < _next; i++)
            {
                BloodFXCreaturePrewarmStep step = Steps[i];
                try
                {
                    RetireStep(in step);
                }
                catch (Exception e)
                {
                    Warn("return", in step, e);
                }
            }

            _lentFrom = _next;
        }

        private static void RetireStep(in BloodFXCreaturePrewarmStep step)
        {
            switch (step.Item)
            {
                case BloodFXCreaturePrewarmItem.WoundGush:
                case BloodFXCreaturePrewarmItem.WoundSplash:
                    _woundStepsLeft--;
                    BloodFXCreatureWound.PrewarmParkWoundSet();
                    if (_woundStepsLeft == 0)
                    {
                        // Every part has had its frame: the set joins the book's idle pool.
                        _lentSplash = null;
                        BloodFXCreatureWound.PrewarmReturnWoundSet(true);
                    }

                    return;

                case BloodFXCreaturePrewarmItem.Slash:
                    BloodFXCreatureWound.PrewarmReturnSlash(step.Slot);
                    return;

                case BloodFXCreaturePrewarmItem.BodyMark:
                    DestroyBodyMark();
                    return;
            }
        }

        private static void Cancel(string reason)
        {
            Retire();
            Stop();
            BloodFXBootstrap.Trace("creature blood prewarm stopped: " + reason + ".");
        }

        private static void Finish()
        {
            Stop();
            if (!_summaryLogged)
            {
                _summaryLogged = true;
                BloodFXBootstrap.Log?.LogInfo(LogPrefix + $"Creature blood prewarm ({_trigger}): " + Describe(""));
                return;
            }

            if (_tally.Added > 0)
                BloodFXBootstrap.Log?.LogInfo(LogPrefix + $"Creature blood prewarm top-up ({_trigger}): " + Describe("+"));
        }

        /// <summary>
        /// End the run: a wound set still lent (a part never had its frame) is destroyed so a later
        /// run warms a whole one, a body mark still standing goes, and the rig goes with anything a
        /// failed return left on it.
        /// </summary>
        private static void Stop()
        {
            _running = false;
            _lentSplash = null;
            try
            {
                BloodFXCreatureWound.PrewarmReturnWoundSet(false);
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Creature blood prewarm could not drop its unfinished wound set (" + e.GetType().Name + ": "
                    + e.Message + "); the rig is destroyed with anything left on it.");
            }

            DestroyBodyMark();
            if (_rig != null)
                Object.Destroy(_rig);
            _rig = null;
        }

        private static void DestroyBodyMark()
        {
            GameObject mark = _bodyMark;
            _bodyMark = null;
            if (mark == null)
                return;

            mark.SetActive(false);
            Object.Destroy(mark);
        }

        /// <summary>The active rig far under the ship; made again if something destroyed it.</summary>
        private static Transform EnsureRig()
        {
            if (_rig != null)
                return _rig.transform;

            StartOfRound round = StartOfRound.Instance;
            Transform elevator = round != null ? round.elevatorTransform : null;
            Vector3 anchor = (elevator != null ? elevator.position : Vector3.zero) + Vector3.down * RigDepth;

            _rig = new GameObject(RigName);
            _rig.hideFlags = HideFlags.HideAndDontSave;
            Object.DontDestroyOnLoad(_rig);
            _rig.transform.SetPositionAndRotation(anchor, Quaternion.identity);
            return _rig.transform;
        }

        private static BloodFXCreaturePrewarmInputs ReadInputs(bool blood, bool wounds, int cap, bool available)
        {
            return new BloodFXCreaturePrewarmInputs(
                blood,
                wounds,
                cap,
                available && Has(BloodFXAssets.GushPrefabs),
                available && Has(BloodFXAssets.GushDripPrefabs),
                available && Has(BloodFXAssets.GushSplashPrefabs),
                available && Has(BloodFXAssets.GushSlashPrefabs),
                available && BloodFXAssets.HasBodyPrefabs,
                BloodFXCreatureSlashBook.PoolSize,
                BloodFXCreatureWound.PrewarmWoundSetPooled,
                WarmSlashMask(),
                _bodyWarm);
        }

        private static int WarmSlashMask()
        {
            int mask = 0;
            for (int slot = 0; slot < BloodFXCreatureSlashBook.PoolSize; slot++)
            {
                if (BloodFXCreatureWound.PrewarmSlashMade(slot))
                    mask |= 1 << slot;
            }

            return mask;
        }

        private static int BodyMarkCap()
        {
            return BloodFXCreatureMarkRule.Cap(BloodFXBootstrap.CreatureBodyDecalCapValue);
        }

        /// <summary>The wound rig's own test: a category whose first prefab is there.</summary>
        private static bool Has(GameObject[] prefabs)
        {
            return prefabs != null && prefabs.Length > 0 && prefabs[0] != null;
        }

        private static bool IsWoundStep(BloodFXCreaturePrewarmItem item)
        {
            return item == BloodFXCreaturePrewarmItem.WoundGush || item == BloodFXCreaturePrewarmItem.WoundSplash;
        }

        private static void Warn(string stage, in BloodFXCreaturePrewarmStep step, Exception e)
        {
            BloodFXBootstrap.Log?.LogWarning(
                LogPrefix + $"Creature blood prewarm could not {stage} {step.Item} {step.Slot} ({e.GetType().Name}: {e.Message}); "
                + "the rest goes on, that part's first use may hitch.");
        }

        private static string Describe(string sign)
        {
            return $"wound={sign}{_tally.Wound} splash={sign}{_tally.Splash} slash={sign}{_tally.Slash} body={sign}{_tally.Body} "
                   + $"over {_tally.Frames} frame(s), at most {BloodFXCreaturePrewarmPlan.MaxActivationsPerFrame} per frame; "
                   + $"bundle open {Ms(_tally.OpenTicks)} ms, warm {Ms(_tally.WorkTicks)} ms.";
        }

        private static string Ms(long ticks)
        {
            return (ticks * 1000d / Stopwatch.Frequency).ToString("0.0");
        }

        /// <summary>What one run warmed, its frames and its main-thread time.</summary>
        private struct Tally
        {
            internal int Wound;
            internal int Splash;
            internal int Slash;
            internal int Body;
            internal int Frames;
            internal long OpenTicks;
            internal long WorkTicks;

            internal int Added => Wound + Splash + Slash + Body;
        }
    }

    /// <summary>
    /// The creature blood prewarm's hooks (#1439 W10-1), registered by <see cref="BloodFXCreaturePrewarm.Install"/>.
    ///
    ///   StartOfRound.Awake                  every peer, each time the ship scene loads: plan, and
    ///                                       open the bundle if no one has yet.
    ///   StartOfRound.openingDoorsSequence   every peer as the ship lands (a client never runs
    ///                                       StartGame): warm what the last round used up.
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXCreaturePrewarmPatches
    {
        [HarmonyPatch(typeof(StartOfRound), "Awake")]
        [HarmonyPostfix]
        private static void StartOfRoundAwakePostfix()
        {
            BloodFXCreaturePrewarm.Request(BloodFXCreaturePrewarm.TriggerAwake);
        }

        [HarmonyPatch(typeof(StartOfRound), "openingDoorsSequence")]
        [HarmonyPostfix]
        private static void OpeningDoorsSequencePostfix()
        {
            BloodFXCreaturePrewarm.Request(BloodFXCreaturePrewarm.TriggerDoors);
        }
    }
}
