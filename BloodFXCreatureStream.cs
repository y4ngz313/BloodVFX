using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// A sustained, pulsed blood stream out of a creature (#1439), driven by the creature mod's
    /// beats. It runs the finisher's dedicated chute particles (<see cref="BloodFXChuteRig"/>) at a
    /// low idle drip, swells on every beat and decays back, and spends a few world-decal sprays.
    ///
    /// <b>Client-local presentation.</b> Nothing here is networked: every machine runs its own
    /// streams off the creature mod's own replicated state, like the finisher chute. Every policy
    /// decision that does not need Unity — keys, caps, eviction, decal ranking, beat maths, idle
    /// timeout — lives in <see cref="BloodFXCreatureStreamLedger{TSource}"/>; this driver only
    /// feeds it distances, time, liveness and rolls and applies what it answers.
    ///
    /// <b>Its own registry.</b> Creature keys never share the finisher's key space, so a creature
    /// key equal to a Bundy key cannot end his chute.
    /// </summary>
    internal sealed class BloodFXCreatureStream : MonoBehaviour
    {
        private const string DriverObjectName = "Y4NGZCompany_BloodFXCreatureStream";
        private const string ChuteNameSuffix = "_CreatureStream";

        private static readonly BloodFXCreatureStreamLedger<Transform> Ledger =
            new BloodFXCreatureStreamLedger<Transform>();

        private static readonly Dictionary<int, BloodFXCreatureStream> Active =
            new Dictionary<int, BloodFXCreatureStream>(BloodFXCreatureStreamSettings.MaxMax);

        /// <summary>Ended streams whose live particles are still finishing.</summary>
        private static readonly List<BloodFXCreatureStream> Fading = new List<BloodFXCreatureStream>(8);

        private static readonly List<BloodFXCreatureStreamEnded> ScratchEnded = new List<BloodFXCreatureStreamEnded>(8);
        private static readonly List<BloodFXCreatureStream> ScratchDrivers = new List<BloodFXCreatureStream>(8);

        // Typed on Transform so Unity's destroyed-object null check applies inside the ledger.
        private static readonly System.Func<Transform, bool> SourceAlive = source => source != null;

        private static int _tickedFrame = -1;

        private readonly List<ParticleSystem> _systems = new List<ParticleSystem>(4);
        private float[] _authoredRates = System.Array.Empty<float>();

        // Each system's authored burst probabilities, flat: system i owns [_burstStarts[i], _burstStarts[i + 1]).
        private int[] _burstStarts = System.Array.Empty<int>();
        private float[] _authoredBurstProbabilities = System.Array.Empty<float>();
        private float _appliedLevel = float.NaN;

        // Settings-clamped Stream Thickness, refreshed where settings are read
        // (Begin, Pulse); _appliedMultiplier is the one ApplyLevel last wrote.
        private float _emissionMultiplier = BloodFXCreatureStreamSettings.DefaultEmissionMultiplier;
        private float _appliedMultiplier = float.NaN;

        private int _key;
        private string _label;
        private Transform _sourceRoot;
        private BloodFXWoundPose _pose;
        private float _scale;

        // The caller's blood colour for this stream; alpha 0 (Color.clear) keeps the authored red and
        // writes nothing to the chute renderers. Per driver, so a restart of an open key (a fresh
        // driver with fresh chute instances) never inherits the old tint.
        private Color _tint = Color.clear;
        private Vector3 _origin;
        private Vector3 _direction;
        private int _beats;
        private int _decals;
        private bool _ending;

        /// <summary>
        /// Open (or restart) the stream owned by <paramref name="key"/>. False when a gate declined
        /// it; the reason goes to the trace log. <paramref name="tint"/> recolours the chute
        /// particles (a property block on each chute renderer's blood colours) and the stream decals,
        /// see <see cref="BloodFXTint"/>; alpha 0 keeps them as authored and writes nothing.
        /// </summary>
        internal static bool Begin(
            int key, Transform sourceRoot, BloodFXWoundPose pose, float scale, string label, Color tint)
        {
            BloodFXCreatureStreamSettings settings = ReadSettings();
            bool chuteAvailable = settings.Enabled && ChuteAvailable();
            bool sourceAlive = sourceRoot != null;

            Vector3 origin = Vector3.zero;
            Vector3 direction = Vector3.forward;
            bool poseValid = false;
            float distance = 0f;
            if (BloodFXCreatureStreamLedger.Precheck(in settings, chuteAvailable, sourceAlive)
                == BloodFXCreatureStreamRefusal.None)
            {
                poseValid = TryPollPose(pose, out origin, out direction)
                            && BloodFXChuteRig.IsFinite(origin)
                            && BloodFXChuteRig.IsFinite(direction);
                if (poseValid)
                    distance = BloodFXDirector.CreatureStreamViewerDistance(origin, out _);
            }

            int creatureId = sourceAlive ? sourceRoot.GetInstanceID() : 0;

            // A restart of an open key ends the old stream only when the ledger admits the new one;
            // its driver is faded by FadeEnded below, never before.
            ScratchEnded.Clear();
            bool opened = Ledger.TryBegin(
                key,
                creatureId,
                sourceAlive ? sourceRoot : null,
                sourceAlive,
                poseValid,
                distance,
                Time.time,
                in settings,
                chuteAvailable,
                ScratchEnded,
                out BloodFXCreatureStreamRefusal refusal);
            FadeEnded(ScratchEnded);

            if (!opened)
            {
                BloodFXBootstrap.Trace(
                    $"creature stream REFUSED key={key} label='{label}' reason={refusal} "
                    + $"open={Ledger.Count}/{settings.Max}.");
                return false;
            }

            GameObject driverObject = null;
            BloodFXCreatureStream driver = null;
            try
            {
                driverObject = new GameObject(DriverObjectName);
                Object.DontDestroyOnLoad(driverObject);
                driver = driverObject.AddComponent<BloodFXCreatureStream>();

                driver._key = key;
                driver._label = label;
                driver._sourceRoot = sourceRoot;
                driver._pose = pose;
                driver._scale = Mathf.Max(0.05f, float.IsNaN(scale) || float.IsInfinity(scale) ? 1f : scale);
                driver._origin = origin;
                driver._direction = BloodFXChuteRig.Normalize(direction);
                driver._emissionMultiplier = settings.EmissionMultiplier;
                driver._tint = tint;

                BloodFXChuteRig.ApplyPose(driver.transform, driver._origin, driver._direction, driver._scale);
                int spawned = BloodFXChuteRig.Spawn(driver.transform, ChuteNameSuffix, driver._systems);
                if (spawned == 0)
                {
                    // Every manifest chute entry was null or had no particle system. A restarted
                    // key's old stream was already ended when the ledger admitted this one, so a
                    // failed restart leaves the key closed; acceptable for a broken bundle.
                    Ledger.End(key);
                    driver._ending = true;
                    Object.Destroy(driverObject);
                    BloodFXBootstrap.Trace(
                        $"creature stream REFUSED key={key} label='{label}' reason={BloodFXCreatureStreamRefusal.Unavailable} "
                        + "(no chute particle systems).");
                    return false;
                }

                driver.ApplyRendererTint();
                driver.CaptureAuthoredEmission();
                driver.ApplyLevel(Ledger.EmissionLevel(key, Time.time));
                Active[key] = driver;

                BloodFXBootstrap.Trace(
                    $"creature stream START key={key} label='{label}' creature={creatureId} scale={driver._scale:0.##} "
                    + $"tint=({tint.r:0.##},{tint.g:0.##},{tint.b:0.##},{tint.a:0.##}) "
                    + $"origin={BloodFXDirector.Format(origin)} dir={BloodFXDirector.Format(driver._direction)} "
                    + $"prefabs={spawned} systems={driver._systems.Count} viewerDist={distance:0.#}m "
                    + $"open={Ledger.Count}/{settings.Max} creatureOpen={Ledger.CountFor(creatureId)}/{settings.PerCreature}.");
                return true;
            }
            catch (System.Exception e)
            {
                // As with a missing chute, a restarted key's old stream is already gone.
                if (Active.TryGetValue(key, out BloodFXCreatureStream registered) && registered == driver)
                    Active.Remove(key);
                Ledger.End(key);
                if (driver != null)
                    driver._ending = true;
                if (driverObject != null)
                    Object.Destroy(driverObject);
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature stream key={key} label='{label}' failed to start "
                    + $"({e.GetType().Name}: {e.Message}); it is not shown.");
                return false;
            }
        }

        /// <summary>One beat of the stream owned by <paramref name="key"/>; a no-op when none is open.</summary>
        internal static void Pulse(int key, float intensity)
        {
            if (Active.Count == 0 || !Active.TryGetValue(key, out BloodFXCreatureStream driver) || driver == null)
                return;

            float distance = BloodFXDirector.CreatureStreamViewerDistance(driver._origin, out bool inRange);
            Ledger.UpdateDistance(key, distance);

            BloodFXCreatureStreamSettings settings = ReadSettings();
            if (!Ledger.TryPulse(key, intensity, Time.time, Random.value, inRange, in settings, out BloodFXCreatureStreamBeat beat))
                return;

            driver._emissionMultiplier = settings.EmissionMultiplier;
            driver.ApplyBeat(in beat);
        }

        /// <summary>Close the stream owned by <paramref name="key"/>, if one is open.</summary>
        internal static void End(int key, string reason)
        {
            if (Active.Count == 0 || !Active.TryGetValue(key, out BloodFXCreatureStream driver))
                return;

            Active.Remove(key);
            Ledger.End(key);
            if (driver != null)
                driver.BeginFade(reason);
        }

        /// <summary>Round reset / plugin teardown: every stream, fading ones included, goes now.</summary>
        internal static void StopAll(string reason)
        {
            Ledger.ClearAll(reason, null);

            ScratchDrivers.Clear();
            foreach (KeyValuePair<int, BloodFXCreatureStream> entry in Active)
                ScratchDrivers.Add(entry.Value);
            Active.Clear();

            for (int i = 0; i < ScratchDrivers.Count; i++)
            {
                if (ScratchDrivers[i] != null)
                    ScratchDrivers[i].DestroyNow(reason);
            }

            ScratchDrivers.Clear();
            ScratchDrivers.AddRange(Fading);
            Fading.Clear();
            for (int i = 0; i < ScratchDrivers.Count; i++)
            {
                if (ScratchDrivers[i] != null)
                    Object.Destroy(ScratchDrivers[i].gameObject);
            }

            ScratchDrivers.Clear();
        }

        private void Update()
        {
            if (_ending)
                return;

            float now = Time.time;
            if (_tickedFrame != Time.frameCount)
            {
                _tickedFrame = Time.frameCount;
                ScratchEnded.Clear();
                Ledger.Tick(now, SourceAlive, ScratchEnded);
                FadeEnded(ScratchEnded);
                if (_ending)
                    return;
            }

            bool posed = TryPollPose(_pose, out Vector3 origin, out Vector3 direction);

            // The consumer's delegate may have ended or restarted this key (or every stream).
            if (_ending)
                return;

            if (!posed)
            {
                if (Active.TryGetValue(_key, out BloodFXCreatureStream registered) && registered == this)
                    End(_key, BloodFXCreatureStreamLedger.ReasonPoseLost);
                else
                    BeginFade(BloodFXCreatureStreamLedger.ReasonPoseLost);
                return;
            }

            if (BloodFXChuteRig.IsFinite(origin))
                _origin = origin;
            if (direction.sqrMagnitude > 0.0001f && BloodFXChuteRig.IsFinite(direction))
                _direction = direction.normalized;

            BloodFXChuteRig.ApplyPose(transform, _origin, _direction, _scale);
            Ledger.UpdateDistance(_key, BloodFXDirector.CreatureStreamViewerDistance(_origin, out _));
            ApplyLevel(Ledger.EmissionLevel(_key, now));
        }

        private void OnDestroy()
        {
            Fading.Remove(this);

            // Destroyed by something other than this driver: keep the ledger in step.
            if (!_ending && Active.TryGetValue(_key, out BloodFXCreatureStream driver) && driver == this)
            {
                Active.Remove(_key);
                Ledger.End(_key);
            }
        }

        private void ApplyBeat(in BloodFXCreatureStreamBeat beat)
        {
            _beats++;
            ApplyLevel(beat.Level);

            float multiplier = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
            int particles = Mathf.RoundToInt(beat.Particles * multiplier);
            int count = _systems.Count;
            if (particles > 0 && count > 0)
            {
                int each = particles / count;
                int remainder = particles % count;
                for (int i = 0; i < count; i++)
                {
                    int share = each + (i < remainder ? 1 : 0);
                    ParticleSystem system = _systems[i];
                    if (share > 0 && system != null)
                        system.Emit(share);
                }
            }

            if (beat.PlaceDecal)
            {
                Transform source = _sourceRoot != null ? _sourceRoot : null;
                _decals += BloodFXDirector.EmitCreatureStreamDecal(
                    _key,
                    source,
                    _origin,
                    _direction,
                    beat.Intensity,
                    BloodFXCreatureStreamLedger.DecalsPerSpray,
                    _tint);
            }
        }

        /// <summary>Record each system's authored rate over time and burst probabilities, once at start.</summary>
        private void CaptureAuthoredEmission()
        {
            int count = _systems.Count;
            _authoredRates = new float[count];
            _burstStarts = new int[count + 1];
            int bursts = 0;
            for (int i = 0; i < count; i++)
            {
                ParticleSystem.EmissionModule emission = _systems[i].emission;
                _authoredRates[i] = emission.rateOverTimeMultiplier;
                _burstStarts[i] = bursts;
                bursts += emission.burstCount;
            }

            _burstStarts[count] = bursts;
            _authoredBurstProbabilities = new float[bursts];
            for (int i = 0; i < count; i++)
            {
                ParticleSystem.EmissionModule emission = _systems[i].emission;
                for (int b = _burstStarts[i]; b < _burstStarts[i + 1]; b++)
                    _authoredBurstProbabilities[b] = emission.GetBurst(b - _burstStarts[i]).probability;
            }
        }

        /// <summary>
        /// Tint every chute system's renderer to <see cref="_tint"/>, once at start, through
        /// <see cref="BloodFXTint.ApplyParticleTint"/>: the particle shader ignores the particle
        /// colour, so the blood colour is the renderer's material colour. Does nothing for an
        /// untinted stream, so no block is ever written on the authored path. The instances are this
        /// driver's own (spawned per stream, never pooled, destroyed with it), so nothing is cleared
        /// and nothing carries over to the next stream. The block is read at draw time, so the
        /// chute's first frame is already tinted even though the rig started it in Spawn.
        /// </summary>
        private void ApplyRendererTint()
        {
            if (!BloodFXTint.IsTinted(_tint))
                return;

            int count = _systems.Count;
            for (int i = 0; i < count; i++)
            {
                ParticleSystem system = _systems[i];
                if (system != null && system.TryGetComponent(out ParticleSystemRenderer renderer))
                    BloodFXTint.ApplyParticleTint(renderer, _tint);
            }
        }

        /// <summary>
        /// Emission at <paramref name="level"/> x the emission multiplier x each system's authored
        /// rate over time, and burst probabilities scaled the same way and clamped to [0,1]; skipped
        /// while neither the level nor the multiplier changed.
        /// </summary>
        private void ApplyLevel(float level)
        {
            if (level == _appliedLevel && _emissionMultiplier == _appliedMultiplier)
                return;

            _appliedLevel = level;
            _appliedMultiplier = _emissionMultiplier;
            float rateScale = BloodFXCreatureStreamLedger.RateScale(level, _emissionMultiplier);
            for (int i = 0; i < _systems.Count; i++)
            {
                ParticleSystem system = _systems[i];
                if (system == null)
                    continue;

                ParticleSystem.EmissionModule emission = system.emission;
                emission.rateOverTimeMultiplier = _authoredRates[i] * rateScale;

                int first = _burstStarts[i];
                for (int b = first; b < _burstStarts[i + 1]; b++)
                {
                    ParticleSystem.Burst burst = emission.GetBurst(b - first);
                    burst.probability = BloodFXCreatureStreamLedger.BurstProbability(
                        _authoredBurstProbabilities[b], level, _emissionMultiplier);
                    emission.SetBurst(b - first, burst);
                }
            }
        }

        /// <summary>
        /// Stop emitting and play the live particles fast enough to finish within EndDrainSeconds
        /// (0.5 s), then destroy the stream at EndFadeSeconds (0.6 s) at the latest (#1439 W11-B).
        /// The driver is never pooled, so the speed is not restored.
        /// </summary>
        private void BeginFade(string reason)
        {
            if (_ending)
                return;

            _ending = true;
            TraceEnd(reason);

            float longestLifetime = 0f;
            for (int i = 0; i < _systems.Count; i++)
            {
                ParticleSystem system = _systems[i];
                if (system == null)
                    continue;

                longestLifetime = Mathf.Max(longestLifetime, LongestLifetime(system.main.startLifetime));
                system.Stop(withChildren: false, ParticleSystemStopBehavior.StopEmitting);
            }

            // Lifetimes longer than EndDrainSeconds play fast enough to finish within it (#1439 W11-B).
            float playRate = BloodFXCreatureStreamLedger.EndPlayRate(longestLifetime);
            if (playRate != 1f)
            {
                for (int i = 0; i < _systems.Count; i++)
                {
                    ParticleSystem system = _systems[i];
                    if (system == null)
                        continue;

                    ParticleSystem.MainModule main = system.main;
                    main.simulationSpeed *= playRate;
                }
            }

            Fading.Add(this);
            Object.Destroy(gameObject, Mathf.Clamp(longestLifetime, 0f, BloodFXCreatureStreamLedger.EndFadeSeconds));
        }

        /// <summary>The longest start lifetime a curve can draw, by its mode.</summary>
        private static float LongestLifetime(ParticleSystem.MinMaxCurve lifetime)
        {
            switch (lifetime.mode)
            {
                case ParticleSystemCurveMode.Constant:
                    return lifetime.constant;
                case ParticleSystemCurveMode.TwoConstants:
                    return lifetime.constantMax;
                default:
                    return lifetime.curveMultiplier;
            }
        }

        private void DestroyNow(string reason)
        {
            if (!_ending)
            {
                _ending = true;
                TraceEnd(reason);
            }

            Object.Destroy(gameObject);
        }

        private void TraceEnd(string reason)
        {
            BloodFXBootstrap.Trace(
                $"creature stream END key={_key} label='{_label}' beats={_beats} decals={_decals} reason={reason}.");
        }

        /// <summary>Fade the drivers of streams the ledger closed on its own (restart, eviction, tick).</summary>
        private static void FadeEnded(List<BloodFXCreatureStreamEnded> ended)
        {
            for (int i = 0; i < ended.Count; i++)
            {
                BloodFXCreatureStreamEnded closed = ended[i];
                if (!Active.TryGetValue(closed.Key, out BloodFXCreatureStream driver))
                    continue;

                Active.Remove(closed.Key);
                if (driver != null)
                    driver.BeginFade(closed.Reason);
            }

            ended.Clear();
        }

        /// <summary>A consumer's pose delegate, which may be null or throw; either reads as no pose.</summary>
        private static bool TryPollPose(BloodFXWoundPose pose, out Vector3 origin, out Vector3 direction)
        {
            origin = Vector3.zero;
            direction = Vector3.forward;
            if (pose == null)
                return false;

            try
            {
                return pose(out origin, out direction);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Trace($"creature stream pose threw {e.GetType().Name}: {e.Message}");
                return false;
            }
        }

        private static bool ChuteAvailable()
        {
            if (!BloodFXAssets.IsAvailable)
                return false;

            GameObject[] prefabs = BloodFXAssets.ChutePrefabs;
            return prefabs != null && prefabs.Length > 0;
        }

        private static BloodFXCreatureStreamSettings ReadSettings()
        {
            return new BloodFXCreatureStreamSettings(
                (BloodFXBootstrap.Enabled?.Value ?? false) && (BloodFXBootstrap.CreatureStreamsEnabled?.Value ?? true),
                BloodFXBootstrap.CreatureStreamsPerCreature?.Value ?? 6,
                BloodFXBootstrap.CreatureStreamsMax?.Value ?? 12,
                BloodFXBootstrap.CreatureStreamDecalStreams?.Value ?? 6,
                BloodFXBootstrap.CreatureStreamEmissionMultiplier?.Value ?? 4f);
        }
    }
}
