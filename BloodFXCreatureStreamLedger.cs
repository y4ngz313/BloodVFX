using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>Why <c>BloodFXCreatureBlood.BeginCreatureStream</c> declined a stream (#1439).</summary>
    internal enum BloodFXCreatureStreamRefusal
    {
        None,

        /// <summary>Master <c>Blood Effects Enabled</c> or <c>Creature Streams Enabled</c> is off.</summary>
        Disabled,

        /// <summary>No bundle or no chute prefabs. Streams need the dedicated chute.</summary>
        Unavailable,

        /// <summary>The source root is null or destroyed.</summary>
        InvalidSource,

        /// <summary>No pose delegate, or its first poll failed, threw or was not finite.</summary>
        InvalidPose,

        /// <summary>The creature already has <c>Max Streams Per Creature</c> open streams.</summary>
        CreatureCap,

        /// <summary><c>Max Streams Total</c> streams are open and none is farther than the newcomer.</summary>
        GlobalCap
    }

    /// <summary>
    /// The five creature stream settings (#1439), clamped to the ranges their config entries accept.
    /// </summary>
    internal readonly struct BloodFXCreatureStreamSettings
    {
        internal const int MinPerCreature = 1;
        internal const int MaxPerCreature = 8;
        internal const int MinMax = 1;
        internal const int MaxMax = 32;
        internal const int MinDecalStreams = 0;
        internal const int MaxDecalStreams = 32;
        internal const float MinEmissionMultiplier = 1f;
        internal const float MaxEmissionMultiplier = 10f;
        internal const float DefaultEmissionMultiplier = 4f;

        /// <summary>Master <c>Blood Effects Enabled</c> and <c>Creature Streams Enabled</c> together.</summary>
        internal readonly bool Enabled;

        /// <summary><c>Max Streams Per Creature</c>: most open streams on one source root.</summary>
        internal readonly int PerCreature;

        /// <summary><c>Max Streams Total</c>: most open streams in total.</summary>
        internal readonly int Max;

        /// <summary><c>Streams That Splash Walls</c>: how many of the nearest streams may place decals.</summary>
        internal readonly int DecalStreams;

        /// <summary>
        /// <c>Stream Thickness</c>: scales stream particles (rate over time, burst
        /// probability, beat particles); never the level, decals or caps. Non-finite reads as the default.
        /// </summary>
        internal readonly float EmissionMultiplier;

        internal BloodFXCreatureStreamSettings(bool enabled, int perCreature, int max, int decalStreams, float emissionMultiplier)
        {
            Enabled = enabled;
            PerCreature = Math.Max(MinPerCreature, Math.Min(MaxPerCreature, perCreature));
            Max = Math.Max(MinMax, Math.Min(MaxMax, max));
            DecalStreams = Math.Max(MinDecalStreams, Math.Min(MaxDecalStreams, decalStreams));
            EmissionMultiplier = float.IsNaN(emissionMultiplier) || float.IsInfinity(emissionMultiplier)
                ? DefaultEmissionMultiplier
                : Math.Max(MinEmissionMultiplier, Math.Min(MaxEmissionMultiplier, emissionMultiplier));
        }
    }

    /// <summary>What one beat of an open stream asks the driver to do.</summary>
    internal readonly struct BloodFXCreatureStreamBeat
    {
        /// <summary>Extra particles to emit now: round(<see cref="BloodFXCreatureStreamLedger.MaxBeatParticles"/> x intensity x emission multiplier).</summary>
        internal readonly int Particles;

        /// <summary>Whether this beat may spend one decal spray.</summary>
        internal readonly bool PlaceDecal;

        /// <summary>The emission level right after the beat, a fraction of the authored chute emission before the emission multiplier.</summary>
        internal readonly float Level;

        /// <summary>The beat's intensity after clamping to [0,1] (NaN as 0).</summary>
        internal readonly float Intensity;

        internal BloodFXCreatureStreamBeat(int particles, bool placeDecal, float level, float intensity)
        {
            Particles = particles;
            PlaceDecal = placeDecal;
            Level = level;
            Intensity = intensity;
        }
    }

    /// <summary>One stream the ledger closed on its own, and why.</summary>
    internal readonly struct BloodFXCreatureStreamEnded
    {
        internal readonly int Key;
        internal readonly string Reason;

        internal BloodFXCreatureStreamEnded(int key, string reason)
        {
            Key = key;
            Reason = reason;
        }
    }

    /// <summary>Creature stream constants and the pure beat maths (#1439). Plain BCL.</summary>
    internal static class BloodFXCreatureStreamLedger
    {
        /// <summary>Fraction of the authored chute emission an unpulsed stream drips at, before the emission multiplier.</summary>
        internal const float IdleDripLevel = 0.08f;

        /// <summary>After a beat the level falls linearly from the beat's intensity to <see cref="IdleDripLevel"/> over this long.</summary>
        internal const float BeatDecaySeconds = 0.35f;

        /// <summary>Extra particles a full-intensity beat emits at emission multiplier 1.</summary>
        internal const int MaxBeatParticles = 24;

        /// <summary>A beat's decal chance is this times its intensity.</summary>
        internal const float DecalChanceAtFullIntensity = 0.75f;

        /// <summary>Shortest gap between two decal sprays of one stream.</summary>
        internal const float DecalMinIntervalSeconds = 0.25f;

        /// <summary>Decal sprays one stream may place in its life; world decals share the round-long FIFO.</summary>
        internal const int DecalSpraysPerStream = 4;

        /// <summary>Decals one spray places.</summary>
        internal const int DecalsPerSpray = 1;

        /// <summary>A stream with no pulse for this long closes.</summary>
        internal const float IdleTimeoutSeconds = 30f;

        /// <summary>
        /// An ended stream's or released wound's live particles play fast enough to finish this long
        /// after the end, leaving a few frames before <see cref="EndFadeSeconds"/> removes them
        /// (#1439 W11-B).
        /// </summary>
        internal const float EndDrainSeconds = 0.5f;

        /// <summary>
        /// An ended stream is destroyed, and a released wound set parks, at most this long after the
        /// end (#1439 W11-B).
        /// </summary>
        internal const float EndFadeSeconds = 0.6f;

        internal const string ReasonRestarted = "restarted";
        internal const string ReasonEvictedFar = "evicted (far)";
        internal const string ReasonSourceDestroyed = "source destroyed";
        internal const string ReasonPoseLost = "pose lost";
        internal const string ReasonIdleTimeout = "idle timeout";

        /// <summary>Intensity clamped to [0,1]; NaN and negative values are 0.</summary>
        internal static float ClampIntensity(float intensity)
        {
            if (!(intensity > 0f))
                return 0f;

            return intensity >= 1f ? 1f : intensity;
        }

        /// <summary>
        /// Extra particles a beat of this (unclamped) intensity emits under a settings-clamped
        /// <paramref name="emissionMultiplier"/>: round(<see cref="MaxBeatParticles"/> x intensity x multiplier).
        /// </summary>
        internal static int BeatParticles(float intensity, float emissionMultiplier)
        {
            return (int)Math.Round(MaxBeatParticles * ClampIntensity(intensity) * emissionMultiplier, MidpointRounding.AwayFromZero);
        }

        /// <summary>Factor on each system's authored rate over time: level x emission multiplier.</summary>
        internal static float RateScale(float level, float emissionMultiplier)
        {
            return level * emissionMultiplier;
        }

        /// <summary>
        /// A burst's probability: authored probability x level x emission multiplier, clamped to [0,1]
        /// (NaN as 0).
        /// </summary>
        internal static float BurstProbability(float authoredProbability, float level, float emissionMultiplier)
        {
            float probability = authoredProbability * level * emissionMultiplier;
            if (!(probability > 0f))
                return 0f;

            return probability >= 1f ? 1f : probability;
        }

        /// <summary>
        /// The play rate that finishes live particles needing <paramref name="drainSeconds"/> at
        /// normal speed within <see cref="EndDrainSeconds"/>: drain / EndDrainSeconds when the drain
        /// is longer, otherwise 1 (also 1 for NaN, negative or zero drains, and for drains so large the
        /// rate is not finite). Shared by the stream fade and the wound book (#1439 W11-B).
        /// </summary>
        internal static float EndPlayRate(float drainSeconds)
        {
            if (!(drainSeconds > EndDrainSeconds))
                return 1f;

            float rate = drainSeconds / EndDrainSeconds;
            return float.IsNaN(rate) || float.IsInfinity(rate) ? 1f : rate;
        }

        /// <summary>A beat's decal chance: <see cref="DecalChanceAtFullIntensity"/> x intensity.</summary>
        internal static float DecalChance(float intensity)
        {
            return DecalChanceAtFullIntensity * ClampIntensity(intensity);
        }

        /// <summary>
        /// Emission level <paramref name="secondsSinceBeat"/> after a beat of
        /// <paramref name="beatIntensity"/>: max(idle, intensity x (1 - t / decay)), clamped to
        /// [<see cref="IdleDripLevel"/>, 1].
        /// </summary>
        internal static float Level(float beatIntensity, double secondsSinceBeat)
        {
            double t = Math.Max(0.0, secondsSinceBeat);
            double level = ClampIntensity(beatIntensity) * (1.0 - t / BeatDecaySeconds);
            if (!(level > IdleDripLevel))
                return IdleDripLevel;

            return level >= 1.0 ? 1f : (float)level;
        }

        /// <summary>The gates that need neither the pose nor the caps, in contract order.</summary>
        internal static BloodFXCreatureStreamRefusal Precheck(
            in BloodFXCreatureStreamSettings settings,
            bool chuteAvailable,
            bool sourceAlive)
        {
            if (!settings.Enabled)
                return BloodFXCreatureStreamRefusal.Disabled;
            if (!chuteAvailable)
                return BloodFXCreatureStreamRefusal.Unavailable;
            if (!sourceAlive)
                return BloodFXCreatureStreamRefusal.InvalidSource;
            return BloodFXCreatureStreamRefusal.None;
        }
    }

    /// <summary>
    /// The open creature streams on this machine (#1439): their keys, owners, caps, decal budget and
    /// beat state. Generic and Unity-free so <c>tests/BloodFXCreatureStreamRegression</c> can prove
    /// the policy with plain objects; the driver instantiates it with <c>Transform</c> and feeds it
    /// viewer distances, time, liveness and decal rolls.
    ///
    /// <para><b>Degradation order.</b> (1) A creature (one source) holds at most
    /// <see cref="BloodFXCreatureStreamSettings.PerCreature"/> open streams; the next is refused,
    /// never evicts. (2) Decals drop before particles, far before near: on each beat only the
    /// nearest <see cref="BloodFXCreatureStreamSettings.DecalStreams"/> open streams (by last viewer
    /// distance, ties to the lower key) may place a decal, and a stream beyond the viewer range
    /// places none; farther streams still emit particles. (3) Streams drop far before near: with
    /// <see cref="BloodFXCreatureStreamSettings.Max"/> streams open, a newcomer strictly nearer than
    /// the farthest evicts it, otherwise the newcomer is refused. (4) Nothing is shared with the
    /// finisher chute; world decals still share the round-long 'Max Wall And Floor Blood', so each stream is
    /// held to <see cref="BloodFXCreatureStreamLedger.DecalSpraysPerStream"/> sprays.</para>
    /// </summary>
    internal sealed class BloodFXCreatureStreamLedger<TSource> where TSource : class
    {
        private readonly List<Entry> _entries = new List<Entry>(BloodFXCreatureStreamSettings.MaxMax);

        internal int Count => _entries.Count;

        internal bool IsOpen(int key)
        {
            return IndexOf(key) >= 0;
        }

        /// <summary>Open streams owned by <paramref name="creatureId"/>.</summary>
        internal int CountFor(int creatureId)
        {
            int count = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].CreatureId == creatureId)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Open the stream owned by <paramref name="key"/>. Gates run in contract order. When the
        /// same key is already open, the caps are counted as if its slot were free (out of its own
        /// creature and the total), and the old stream is ended ("restarted") only once the new one
        /// is admitted; a refused restart leaves the old stream open and unchanged. A refusal never
        /// closes anything. Streams closed to make room are appended to <paramref name="ended"/>.
        /// </summary>
        internal bool TryBegin(
            int key,
            int creatureId,
            TSource source,
            bool sourceAlive,
            bool poseValid,
            float viewerDistance,
            double now,
            in BloodFXCreatureStreamSettings settings,
            bool chuteAvailable,
            List<BloodFXCreatureStreamEnded> ended,
            out BloodFXCreatureStreamRefusal refusal)
        {
            refusal = BloodFXCreatureStreamLedger.Precheck(in settings, chuteAvailable, sourceAlive && source != null);
            if (refusal != BloodFXCreatureStreamRefusal.None)
                return false;

            if (!poseValid)
            {
                refusal = BloodFXCreatureStreamRefusal.InvalidPose;
                return false;
            }

            int existing = IndexOf(key);
            int creatureCount = CountFor(creatureId);
            if (existing >= 0 && _entries[existing].CreatureId == creatureId)
                creatureCount--;

            if (creatureCount >= settings.PerCreature)
            {
                refusal = BloodFXCreatureStreamRefusal.CreatureCap;
                return false;
            }

            float distance = SanitizeDistance(viewerDistance);
            int total = _entries.Count - (existing >= 0 ? 1 : 0);
            int evictions = total >= settings.Max ? total - settings.Max + 1 : 0;

            // Eviction takes the farthest first and only streams strictly farther than the
            // newcomer, so it is admitted exactly when enough of them exist. Checked before any
            // removal so a refusal leaves every stream, the old one included, untouched.
            if (evictions > 0 && CountFartherThan(distance, existing) < evictions)
            {
                refusal = BloodFXCreatureStreamRefusal.GlobalCap;
                return false;
            }

            if (existing >= 0)
                RemoveAt(existing, BloodFXCreatureStreamLedger.ReasonRestarted, ended);

            for (int i = 0; i < evictions; i++)
                RemoveAt(FarthestIndex(), BloodFXCreatureStreamLedger.ReasonEvictedFar, ended);

            _entries.Add(new Entry
            {
                Key = key,
                CreatureId = creatureId,
                Source = source,
                Distance = distance,
                LastActivityAt = now,
                LastBeatAt = double.NegativeInfinity,
                LastBeatIntensity = 0f,
                NextDecalAt = double.NegativeInfinity,
                DecalSpraysUsed = 0
            });
            return true;
        }

        /// <summary>
        /// One beat of the stream owned by <paramref name="key"/>; false (and no beat) when no such
        /// stream is open. Also a keep-alive. <paramref name="decalRoll"/> is a uniform draw in [0,1);
        /// the beat places a decal when the stream ranks among the nearest decal streams, is inside
        /// the viewer range, has sprays left and is past its decal interval, and the roll is under
        /// the beat's decal chance.
        /// </summary>
        internal bool TryPulse(
            int key,
            float intensity,
            double now,
            double decalRoll,
            bool viewerInRange,
            in BloodFXCreatureStreamSettings settings,
            out BloodFXCreatureStreamBeat beat)
        {
            int index = IndexOf(key);
            if (index < 0)
            {
                beat = default;
                return false;
            }

            Entry entry = _entries[index];
            float clamped = BloodFXCreatureStreamLedger.ClampIntensity(intensity);
            entry.LastActivityAt = now;
            entry.LastBeatAt = now;
            entry.LastBeatIntensity = clamped;

            bool placeDecal = viewerInRange
                && entry.DecalSpraysUsed < BloodFXCreatureStreamLedger.DecalSpraysPerStream
                && now >= entry.NextDecalAt
                && DistanceRank(index) < settings.DecalStreams
                && decalRoll < BloodFXCreatureStreamLedger.DecalChance(clamped);
            if (placeDecal)
            {
                entry.DecalSpraysUsed++;
                entry.NextDecalAt = now + BloodFXCreatureStreamLedger.DecalMinIntervalSeconds;
            }

            beat = new BloodFXCreatureStreamBeat(
                BloodFXCreatureStreamLedger.BeatParticles(clamped, settings.EmissionMultiplier),
                placeDecal,
                BloodFXCreatureStreamLedger.Level(clamped, 0.0),
                clamped);
            return true;
        }

        /// <summary>The stream's emission level now; 0 when no such stream is open.</summary>
        internal float EmissionLevel(int key, double now)
        {
            int index = IndexOf(key);
            if (index < 0)
                return 0f;

            Entry entry = _entries[index];
            return double.IsNegativeInfinity(entry.LastBeatAt)
                ? BloodFXCreatureStreamLedger.IdleDripLevel
                : BloodFXCreatureStreamLedger.Level(entry.LastBeatIntensity, now - entry.LastBeatAt);
        }

        /// <summary>Record the stream's latest viewer distance, which ranks it for decals and eviction.</summary>
        internal void UpdateDistance(int key, float viewerDistance)
        {
            int index = IndexOf(key);
            if (index >= 0)
                _entries[index].Distance = SanitizeDistance(viewerDistance);
        }

        /// <summary>Close the stream owned by <paramref name="key"/>; false when none was open.</summary>
        internal bool End(int key)
        {
            int index = IndexOf(key);
            if (index < 0)
                return false;

            _entries.RemoveAt(index);
            return true;
        }

        /// <summary>Round clear: close every stream, reporting each with <paramref name="reason"/>.</summary>
        internal void ClearAll(string reason, List<BloodFXCreatureStreamEnded> ended)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
                ended?.Add(new BloodFXCreatureStreamEnded(_entries[i].Key, reason));

            _entries.Clear();
        }

        /// <summary>
        /// Close every stream whose source <paramref name="sourceAlive"/> reports dead ("source
        /// destroyed") or that has gone <see cref="BloodFXCreatureStreamLedger.IdleTimeoutSeconds"/>
        /// without a pulse since it opened or last pulsed ("idle timeout").
        /// </summary>
        internal void Tick(double now, Func<TSource, bool> sourceAlive, List<BloodFXCreatureStreamEnded> ended)
        {
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                Entry entry = _entries[i];
                if (sourceAlive != null && !sourceAlive(entry.Source))
                    RemoveAt(i, BloodFXCreatureStreamLedger.ReasonSourceDestroyed, ended);
                else if (now - entry.LastActivityAt >= BloodFXCreatureStreamLedger.IdleTimeoutSeconds)
                    RemoveAt(i, BloodFXCreatureStreamLedger.ReasonIdleTimeout, ended);
            }
        }

        private int IndexOf(int key)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Key == key)
                    return i;
            }

            return -1;
        }

        /// <summary>How many open streams rank nearer than the one at <paramref name="index"/>.</summary>
        private int DistanceRank(int index)
        {
            Entry self = _entries[index];
            int rank = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (i == index)
                    continue;

                Entry other = _entries[i];
                if (other.Distance < self.Distance || (other.Distance == self.Distance && other.Key < self.Key))
                    rank++;
            }

            return rank;
        }

        /// <summary>Open streams strictly farther than <paramref name="distance"/>, skipping <paramref name="skipIndex"/>.</summary>
        private int CountFartherThan(float distance, int skipIndex)
        {
            int count = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (i != skipIndex && _entries[i].Distance > distance)
                    count++;
            }

            return count;
        }

        /// <summary>The open stream ranked last: the farthest, ties to the higher key.</summary>
        private int FarthestIndex()
        {
            int farthest = -1;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (farthest < 0)
                {
                    farthest = i;
                    continue;
                }

                Entry candidate = _entries[i];
                Entry current = _entries[farthest];
                if (candidate.Distance > current.Distance
                    || (candidate.Distance == current.Distance && candidate.Key > current.Key))
                {
                    farthest = i;
                }
            }

            return farthest;
        }

        private void RemoveAt(int index, string reason, List<BloodFXCreatureStreamEnded> ended)
        {
            ended?.Add(new BloodFXCreatureStreamEnded(_entries[index].Key, reason));
            _entries.RemoveAt(index);
        }

        /// <summary>An unknown or non-finite distance ranks as nearest, like the viewer gate failing open.</summary>
        private static float SanitizeDistance(float distance)
        {
            return distance > 0f && !float.IsInfinity(distance) ? distance : 0f;
        }

        private sealed class Entry
        {
            internal int Key;
            internal int CreatureId;
            internal TSource Source;
            internal float Distance;
            internal double LastActivityAt;
            internal double LastBeatAt;
            internal float LastBeatIntensity;
            internal double NextDecalAt;
            internal int DecalSpraysUsed;
        }
    }
}
