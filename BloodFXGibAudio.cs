using UnityEngine;
using UnityEngine.Audio;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Gib death sounds (#1301 phase 2): <c>sfx_gib_burst</c> where a gib outcome is rendered live
    /// and <c>sfx_gib_land</c> on the first landing of each piece. Local presentation on every
    /// peer that renders the outcome; nothing is networked. The decisions live in
    /// <see cref="BloodFXGibAudioPlan"/>, <see cref="BloodFXGibSoundGate"/> and
    /// <see cref="BloodFXGibLaunchLatch"/>.
    ///
    /// <para><b>Burst.</b> Two layers at once: the primary clip at pitch 1 and a different clip
    /// 3 dB quieter at a random pitch, their sum capped by
    /// <see cref="BloodFXGibAudioPlan.LayerGains"/>.</para>
    ///
    /// <para><b>Routing.</b> Vanilla never assigns a world-SFX mixer group in code: the groups come
    /// from prefab and scene data, and the only <c>outputAudioMixerGroup</c> writes are voice chat
    /// (StartOfRound.cs:4112, 4177, 4187, 4196). The burst borrows the group of the vanilla
    /// Landmine's <c>mineAudio</c>, which plays the mine's own explosion (Landmine.cs:373), found
    /// once on the Landmine prefab of any level's <c>spawnableMapObjects</c> and logged once. Landing
    /// sounds, and the burst when no Landmine prefab is reachable, copy the group at play time from
    /// a vanilla 3D source that carries it: the local player's <c>movementAudio</c>
    /// (PlayerControllerB.cs:144), which plays the vanilla gore sound <c>bloodGoreSFX</c>
    /// (PlayerControllerB.cs:8219), else <c>StartOfRound.ship3DAudio</c> (StartOfRound.cs:190).
    /// That keeps gib sounds inside the <c>diageticMixer</c> (SoundManager.cs:68), so deafening
    /// and echo apply to them as to every world sound. Cached groups and sources are re-resolved
    /// when destroyed; with none reachable the clip plays through
    /// <c>AudioSource.PlayClipAtPoint</c>.</para>
    ///
    /// <para><b>Sources.</b> A small pool under its own DontDestroyOnLoad root: fully 3D, no
    /// doppler, linear rolloff from <see cref="BloodFXGibAudioPlan.MinDistanceMetres"/> to
    /// <see cref="BloodFXGibAudioPlan.MaxDistanceMetres"/>, and <c>spatialize</c> off like every
    /// vanilla source (StartOfRound.cs:911-914). A play takes an idle source, else the oldest
    /// source playing a landing; only a burst may cut a burst, so a landing never cuts one. A
    /// source started this frame is never taken: its clip may still be loading, so it is not
    /// <c>isPlaying</c> yet, and the burst's second layer would otherwise cut its first.</para>
    /// </summary>
    internal static class BloodFXGibAudio
    {
        private const int SourceCount = BloodFXGibPrewarmPlan.AudioSourceCount;
        private const string RootName = "Y4NGZCompany_BloodFXGibAudio";
        private const string LogPrefix = "[Y4NGZCompany.BloodFX] ";

        private static readonly BloodFXGibSoundGate LandGate = new BloodFXGibSoundGate();
        private static readonly AudioSource[] Sources = new AudioSource[SourceCount];
        private static readonly bool[] SourceIsBurst = new bool[SourceCount];
        private static readonly long[] SourceStarted = new long[SourceCount];
        private static readonly int[] SourceStartFrame = new int[SourceCount];

        private static Transform _root;
        private static long _plays;
        private static AudioSource _mixerSource;

        private static AudioMixerGroup _landmineGroup;
        private static bool _landmineSearched;
        private static bool _burstGroupLogged;
        private static bool _clipStatesLogged;

        /// <summary>
        /// Round-start prewarm (#1301 G4): makes every pooled source now instead of on the first
        /// plays, and logs each gib clip's load state once per session. Returns the sources it made.
        /// Routing is resolved at the first play, or earlier by PrewarmRouting at round start (#1863):
        /// this runs in StartOfRound.Awake, before the local player exists, so resolving the mixer
        /// group here could cache the fallback source for the session.
        /// </summary>
        internal static int Prewarm()
        {
            EnsureRoot();
            int created = 0;
            for (int i = 0; i < SourceCount; i++)
            {
                if (Sources[i] != null)
                    continue;

                CreateSource(i);
                created++;
            }

            if (!_clipStatesLogged)
            {
                _clipStatesLogged = true;
                var line = new System.Text.StringBuilder(LogPrefix + "Gib clip load states:");
                AppendClipStates(line, " burst", BloodFXAssets.GibBurstClips);
                AppendClipStates(line, "; land", BloodFXAssets.GibLandClips);
                BloodFXBootstrap.Log?.LogInfo(line.Append('.').ToString());
            }

            LoadClipData(BloodFXAssets.GibBurstClips);
            LoadClipData(BloodFXAssets.GibLandClips);

            return created;
        }

        /// <summary>
        /// Starts decoding every gib clip still unloaded, so the first play does not decode it on the
        /// burst frame (#1863 D5). Touches nothing else: safe at StartOfRound.Awake.
        /// </summary>
        private static void LoadClipData(AudioClip[] clips)
        {
            for (int i = 0; i < clips.Length; i++)
            {
                AudioClip clip = clips[i];
                if (clip != null && clip.loadState == AudioDataLoadState.Unloaded)
                    clip.LoadAudioData();
            }
        }

        /// <summary>
        /// Resolves the burst sound's mixer group (the one-time Landmine prefab scan) ahead of the
        /// first burst (#1863 D5). Only once the local player's movement source exists, from
        /// openingDoorsSequence on: earlier, the fallback would cache the ship source for the
        /// session (see <see cref="Prewarm"/>). Idempotent.
        /// </summary>
        internal static void PrewarmRouting(StartOfRound round)
        {
            if (round == null || round.localPlayerController == null || round.localPlayerController.movementAudio == null)
                return;

            ResolveBurstMixerGroup();
        }

        private static void AppendClipStates(System.Text.StringBuilder line, string label, AudioClip[] clips)
        {
            line.Append(label).Append('=');
            if (clips.Length == 0)
            {
                line.Append("none");
                return;
            }

            for (int i = 0; i < clips.Length; i++)
            {
                if (i > 0)
                    line.Append(',');
                AudioClip clip = clips[i];
                line.Append(clip != null ? clip.name + ":" + clip.loadState : "<null>");
            }
        }

        /// <summary>The burst sound of a gib outcome rendered live. Never for snapshot pieces.</summary>
        internal static void PlayBurst(Vector3 point)
        {
            AudioClip[] clips = BloodFXAssets.GibBurstClips;
            float volume = BloodFXGibAudioPlan.ClampVolume(ConfigVolume());
            if (!BloodFXGibAudioPlan.ShouldPlay(clips.Length, volume, BloodFXDirector.IsWithinViewerRange(point, out _)))
                return;

            int first = BloodFXGibAudioPlan.PickClip(clips.Length, Random.value);
            int second = BloodFXGibAudioPlan.PickSecondClip(clips.Length, first, Random.value);
            BloodFXGibAudioPlan.LayerGains(volume, out float primaryGain, out float secondaryGain);
            float secondPitch = Random.Range(BloodFXGibAudioPlan.SecondLayerPitchMin, BloodFXGibAudioPlan.SecondLayerPitchMax);

            AudioMixerGroup group = ResolveBurstMixerGroup();
            Emit(clips[first], point, primaryGain, 1f, group, burst: true);
            Emit(clips[second], point, secondaryGain, secondPitch, group, burst: true);
        }

        /// <summary>
        /// The landing sound of one piece; the caller guarantees once per launch. A chunk plays
        /// 6 dB quieter and takes at most four of the six landing slots per second.
        /// </summary>
        internal static void PlayLand(Vector3 point, bool chunk = false)
        {
            AudioClip[] clips = BloodFXAssets.GibLandClips;
            float volume = BloodFXGibAudioPlan.LandGain(ConfigVolume(), chunk);
            if (!BloodFXGibAudioPlan.ShouldPlay(clips.Length, volume, BloodFXDirector.IsWithinViewerRange(point, out _)))
                return;
            if (!LandGate.TryAdmit(Time.realtimeSinceStartup, chunk))
                return;

            AudioClip clip = clips[BloodFXGibAudioPlan.PickClip(clips.Length, Random.value)];
            Emit(clip, point, volume, 1f, ResolveMixerGroup(), burst: false);
        }

        private static float ConfigVolume()
        {
            return BloodFXBootstrap.GibAudioVolume?.Value ?? BloodFXGibAudioPlan.DefaultVolume;
        }

        private static void Emit(AudioClip clip, Vector3 point, float volume, float pitch, AudioMixerGroup group, bool burst)
        {
            if (clip == null)
                return;

            if (group == null)
            {
                AudioSource.PlayClipAtPoint(clip, point, volume);
                return;
            }

            AudioSource source = TakeSource(burst);
            if (source == null)
                return;

            source.outputAudioMixerGroup = group;
            source.transform.position = point;
            source.clip = clip;
            source.volume = volume;
            source.pitch = pitch;
            source.Play();
        }

        /// <summary>
        /// The vanilla world-SFX mixer group (see Routing), or null when no vanilla source is
        /// reachable yet. Also routes the grabbable head's own AudioSource (#1301).
        /// </summary>
        internal static AudioMixerGroup ResolveMixerGroup()
        {
            if (_mixerSource == null)
            {
                StartOfRound round = StartOfRound.Instance;
                if (round == null)
                    return null;

                if (round.localPlayerController != null && round.localPlayerController.movementAudio != null)
                    _mixerSource = round.localPlayerController.movementAudio;
                else if (round.ship3DAudio != null)
                    _mixerSource = round.ship3DAudio;
                else
                    return null;
            }

            return _mixerSource.outputAudioMixerGroup;
        }

        /// <summary>
        /// The Landmine explosion's mixer group (see Routing), searched once per session (again
        /// only if the found group is destroyed), else <see cref="ResolveMixerGroup"/>.
        /// </summary>
        private static AudioMixerGroup ResolveBurstMixerGroup()
        {
            if (_landmineGroup != null)
                return _landmineGroup;

            if (!ReferenceEquals(_landmineGroup, null))
            {
                // The found group was destroyed: search again.
                _landmineGroup = null;
                _landmineSearched = false;
            }

            StartOfRound round = StartOfRound.Instance;
            if (!_landmineSearched && round != null)
            {
                _landmineSearched = true;
                _landmineGroup = FindLandmineMixerGroup(round);
                if (_landmineGroup != null)
                {
                    LogBurstGroup($"'{_landmineGroup.name}' from the Landmine prefab's mineAudio");
                    return _landmineGroup;
                }
            }

            AudioMixerGroup fallback = ResolveMixerGroup();
            if (_landmineSearched && !_burstGroupLogged)
            {
                LogBurstGroup(fallback != null
                    ? $"'{fallback.name}' from the fallback (local player movementAudio or ship3DAudio); no Landmine prefab with a routed mineAudio on any level"
                    : "none (no Landmine prefab and no vanilla source reachable); bursts play through PlayClipAtPoint");
            }

            return fallback;
        }

        private static AudioMixerGroup FindLandmineMixerGroup(StartOfRound round)
        {
            SelectableLevel[] levels = round.levels;
            if (levels == null)
                return null;

            for (int i = 0; i < levels.Length; i++)
            {
                SpawnableMapObject[] mapObjects = levels[i] != null ? levels[i].spawnableMapObjects : null;
                if (mapObjects == null)
                    continue;

                for (int j = 0; j < mapObjects.Length; j++)
                {
                    GameObject prefab = mapObjects[j]?.prefabToSpawn;
                    if (prefab == null)
                        continue;

                    Landmine mine = prefab.GetComponentInChildren<Landmine>(true);
                    if (mine != null && mine.mineAudio != null && mine.mineAudio.outputAudioMixerGroup != null)
                        return mine.mineAudio.outputAudioMixerGroup;
                }
            }

            return null;
        }

        private static void LogBurstGroup(string description)
        {
            if (_burstGroupLogged)
                return;

            _burstGroupLogged = true;
            BloodFXBootstrap.Log?.LogInfo(LogPrefix + "Gib burst sound mixer group: " + description + ".");
        }

        /// <summary>
        /// An idle source, else the oldest source playing a landing, else (for a burst only) the
        /// oldest source of all; a source started this frame counts as busy and is never cut.
        /// Null for a landing when every source plays a burst, and for any play when every
        /// source started this frame.
        /// </summary>
        private static AudioSource TakeSource(bool burst)
        {
            EnsureRoot();

            int frame = Time.frameCount;
            int idle = -1;
            int oldestLand = -1;
            int oldestAny = -1;
            for (int i = 0; i < SourceCount; i++)
            {
                AudioSource candidate = Sources[i];
                if (candidate == null)
                {
                    idle = i;
                    break;
                }

                if (SourceStartFrame[i] == frame)
                    continue;
                if (!candidate.isPlaying)
                {
                    idle = i;
                    break;
                }

                if (!SourceIsBurst[i] && (oldestLand < 0 || SourceStarted[i] < SourceStarted[oldestLand]))
                    oldestLand = i;
                if (oldestAny < 0 || SourceStarted[i] < SourceStarted[oldestAny])
                    oldestAny = i;
            }

            int slot = idle >= 0 ? idle : oldestLand >= 0 ? oldestLand : burst ? oldestAny : -1;
            if (slot < 0)
                return null;

            AudioSource source = Sources[slot];
            if (source == null)
                source = CreateSource(slot);

            SourceIsBurst[slot] = burst;
            SourceStarted[slot] = ++_plays;
            SourceStartFrame[slot] = frame;
            return source;
        }

        private static void EnsureRoot()
        {
            if (_root != null)
                return;

            // Destroyed with its root by something else: start the pool again.
            var root = new GameObject(RootName);
            Object.DontDestroyOnLoad(root);
            _root = root.transform;
            System.Array.Clear(Sources, 0, Sources.Length);
        }

        private static AudioSource CreateSource(int slot)
        {
            var holder = new GameObject("BloodFX_GibAudio_" + slot.ToString());
            holder.transform.SetParent(_root, false);
            AudioSource source = holder.AddComponent<AudioSource>();
            source.playOnAwake = false;
            source.loop = false;
            source.spatialBlend = 1f;
            source.spatialize = false;
            source.dopplerLevel = 0f;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = BloodFXGibAudioPlan.MinDistanceMetres;
            source.maxDistance = BloodFXGibAudioPlan.MaxDistanceMetres;
            Sources[slot] = source;
            return source;
        }
    }
}
