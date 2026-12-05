using System;
using System.Globalization;
using System.Text;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Gib-frame cost telemetry (#1301, #1863 D5): where the milliseconds of a gib death's frame
    /// go, and the frames around it. Two halves, both allocation free per frame:
    ///
    /// <para><b>Stage accumulators.</b> <see cref="Begin"/> and <see cref="End"/> bracket one stage's
    /// work at its call site and add the elapsed ticks to the current frame's accumulator
    /// (<c>Time.frameCount</c>). Two fixed arrays hold the current and the previous frame: a stage
    /// that runs in the next frame rolls them on its first touch, a gap of a frame or more drops
    /// what was held. Stages are reported as measured, never subtracted: <see cref="Stage.Claim"/>
    /// contains <see cref="Stage.Pieces"/> and <see cref="Stage.Head"/> when the owner is the host
    /// (Full certifies inside it), and <see cref="Stage.Fade"/> nests inside any stage that evicts a
    /// decal. The other stages do not nest.</para>
    ///
    /// <para><b>Frame sampler.</b> One sampler per gib death on the machine that does its gib work
    /// (<see cref="OpenSampler"/>: Full in <see cref="BloodFXGibPieces.Spawn"/>, Split and Partial when
    /// the partial network queues the message), writing one Info line, not gated by Debug Logging,
    /// on frame launch+7. The ring of <see cref="NoteFrame"/>
    /// samples gives the three frames before the gib frame.</para>
    /// </summary>
    internal static class BloodFXGibFrameCost
    {
        /// <summary>
        /// What a bracket covers. <see cref="Prefix"/>: the owner's KillPlayer prefix from
        /// <c>TryBeginOwnerGib</c> on. <see cref="Claim"/>: the owner's KillPlayer postfix (claim
        /// send; on the host it certifies synchronously, so the handler's work nests here) and the
        /// host's observed-death step. <see cref="Pieces"/>: <c>BloodFXGibPieces.Spawn</c> in
        /// full, burst decals, plume, walls and audio included. <see cref="Head"/>:
        /// <c>BloodFXHeadBodyHost.OnCertifiedDeath</c>. <see cref="DeathBurst"/>:
        /// <c>BloodFXDirector.OnPlayerKilled</c> (death burst, spray rays, puddle, death wound).
        /// <see cref="Corpse"/>: the SpawnDeadBody and <c>DeadBodyInfo.Start</c> postfix hooks.
        /// <see cref="PartialApply"/>: <c>BloodFXGibPartialBody.Perform</c> (rig flatten, limb
        /// spurt, loose chunks). <see cref="Fade"/>: <c>BloodFXDecalFade.Begin</c>, the clone and
        /// material swap of a decal the cap evicted; it nests inside whichever stage evicted it.
        /// </summary>
        internal enum Stage
        {
            Prefix = 0,
            Claim = 1,
            Pieces = 2,
            Head = 3,
            DeathBurst = 4,
            Corpse = 5,
            PartialApply = 6,
            Fade = 7
        }

        internal const int StageCount = 8;

        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";
        private const int RingSize = 8;
        private const int MaxSamplers = 4;
        private const int StageFrames = 2;
        private const int BeforeFrames = 3;

        private static readonly string[] StageNames = { "prefix", "claim", "pieces", "head", "burst", "corpse", "partial", "fade" };

        private static long[] _current = new long[StageCount];
        private static long[] _previous = new long[StageCount];
        private static int _currentFrame = -1;
        private static int _previousFrame = -1;
        private static readonly long[] Scratch = new long[StageCount];

        private static readonly int[] RingFrames = CreateRingFrames();
        private static readonly float[] RingMs = new float[RingSize];

        private static readonly FrameSampler[] Samplers = CreateSamplers();
        private static readonly StringBuilder SampleLine = new StringBuilder(384);
        private static int _pendingSamplers;

        /// <summary>True while a gib death's frames are still being timed.</summary>
        internal static bool HasPendingSamplers => _pendingSamplers > 0;

        // ------------------------------------------------------------------ stage accumulators

        /// <summary>The start timestamp of a stage; pass it to <see cref="End"/>.</summary>
        internal static long Begin()
        {
            return System.Diagnostics.Stopwatch.GetTimestamp();
        }

        /// <summary>Adds the ticks since <paramref name="start"/> to <paramref name="stage"/> in the current frame.</summary>
        internal static void End(Stage stage, long start)
        {
            long ticks = System.Diagnostics.Stopwatch.GetTimestamp() - start;
            CurrentFrame()[(int)stage] += ticks;
        }

        /// <summary>
        /// Copies the accumulators of <paramref name="frame"/> into <paramref name="into"/>
        /// (<see cref="StageCount"/> long, by <see cref="Stage"/>) when the current or previous
        /// frame is that frame. False when nothing was timed in it.
        /// </summary>
        internal static bool TryGetFrame(int frame, long[] into)
        {
            long[] source;
            if (_currentFrame == frame)
                source = _current;
            else if (_previousFrame == frame)
                source = _previous;
            else
                return false;

            Array.Copy(source, into, StageCount);
            return true;
        }

        private static long[] CurrentFrame()
        {
            int frame = Time.frameCount;
            if (_currentFrame == frame)
                return _current;

            if (_currentFrame == frame - 1)
            {
                // Consecutive frame: the finished one becomes previous, the old previous is reused.
                long[] recycled = _previous;
                _previous = _current;
                _previousFrame = _currentFrame;
                _current = recycled;
            }
            else
            {
                // A gap: previous holds no frame. The two arrays stay distinct.
                Array.Clear(_previous, 0, StageCount);
                _previousFrame = -1;
            }

            Array.Clear(_current, 0, StageCount);
            _currentFrame = frame;
            return _current;
        }

        // ------------------------------------------------------------------ frame ring

        /// <summary>
        /// Every frame, from <see cref="BloodFXRuntimeDriver"/>'s Update before any tick:
        /// <paramref name="unscaledDeltaTime"/> read on frame <paramref name="frame"/> is the length
        /// of frame <paramref name="frame"/> - 1.
        /// </summary>
        internal static void NoteFrame(int frame, float unscaledDeltaTime)
        {
            int slot = frame & (RingSize - 1);
            RingFrames[slot] = frame;
            RingMs[slot] = unscaledDeltaTime * 1000f;
        }

        /// <summary>The length of <paramref name="frame"/> in ms, when the sample read on the next frame is still in the ring.</summary>
        private static bool TryGetFrameLength(int frame, out float ms)
        {
            int read = frame + 1;
            int slot = read & (RingSize - 1);
            if (RingFrames[slot] == read)
            {
                ms = RingMs[slot];
                return true;
            }

            ms = -1f;
            return false;
        }

        private static int[] CreateRingFrames()
        {
            var frames = new int[RingSize];
            for (int i = 0; i < RingSize; i++)
                frames[i] = -1;

            return frames;
        }

        // ------------------------------------------------------------------ frame sampler

        private static FrameSampler[] CreateSamplers()
        {
            var samplers = new FrameSampler[MaxSamplers];
            for (int i = 0; i < MaxSamplers; i++)
                samplers[i] = new FrameSampler();

            return samplers;
        }

        /// <summary>
        /// Starts timing the frames after gib death <paramref name="deathId"/>'s gib work on this
        /// machine. A death already being timed is not opened twice; when every sampler waits, the
        /// oldest is written now.
        /// </summary>
        internal static void OpenSampler(uint deathId)
        {
            for (int i = 0; i < _pendingSamplers; i++)
            {
                if (Samplers[i].DeathId == deathId)
                    return;
            }

            if (_pendingSamplers == Samplers.Length)
                WriteSampler(0);

            FrameSampler sampler = Samplers[_pendingSamplers];
            sampler.Clear();
            sampler.DeathId = deathId;
            sampler.LaunchFrame = Time.frameCount;
            _pendingSamplers++;
        }

        /// <summary>
        /// Records this frame for every waiting death, then writes the ones past their last frame.
        /// Time.unscaledDeltaTime read on frame launch+k is the length of frame launch+k-1, so f1
        /// is the gib frame itself; the fixed steps are those this frame ran to catch up on it. On
        /// f1 the three frames before it are read from the ring, and f1 and f2 take the stage
        /// accumulators of the frame they measure.
        /// </summary>
        internal static void SampleFrames(int frame)
        {
            float ms = Time.unscaledDeltaTime * 1000f;
            int fixedSteps = BloodFXRuntimeDriver.LastFrameFixedSteps;
            int i = 0;
            while (i < _pendingSamplers)
            {
                FrameSampler sampler = Samplers[i];
                int k = frame - sampler.LaunchFrame;
                if (k > FrameSampler.FrameCount)
                {
                    WriteSampler(i);
                    continue;
                }

                if (k >= 1)
                {
                    sampler.Ms[k - 1] = ms;
                    sampler.FixedSteps[k - 1] = fixedSteps;

                    if (k == 1)
                    {
                        for (int b = 0; b < BeforeFrames; b++)
                            TryGetFrameLength(sampler.LaunchFrame - 1 - b, out sampler.Before[b]);
                    }

                    if (k <= StageFrames && TryGetFrame(frame - 1, Scratch))
                        Array.Copy(Scratch, 0, sampler.Stages, (k - 1) * StageCount, StageCount);
                }

                i++;
            }
        }

        /// <summary>
        /// The frames Info line for one gib death (a frame not sampled is <c>-</c>), then the sampler
        /// leaves the queue (later ones move up; the instance is kept for reuse).
        /// </summary>
        private static void WriteSampler(int index)
        {
            FrameSampler sampler = Samplers[index];
            StringBuilder line = SampleLine;
            line.Length = 0;
            line.Append(LogPrefix).Append("Gib death #").Append(sampler.DeathId).Append(" frames:");
            for (int b = BeforeFrames - 1; b >= 0; b--)
            {
                line.Append(" b").Append(b + 1).Append('=');
                if (sampler.Before[b] < 0f)
                    line.Append('-');
                else
                    AppendMs(line, sampler.Before[b]).Append("ms");
            }

            line.Append(" |");
            for (int f = 0; f < FrameSampler.FrameCount; f++)
            {
                line.Append(" f").Append(f + 1).Append('=');
                if (sampler.FixedSteps[f] < 0)
                {
                    line.Append('-');
                    continue;
                }

                AppendMs(line, sampler.Ms[f]).Append("ms(fixed=").Append(sampler.FixedSteps[f]).Append(')');
                if (f < StageFrames)
                    AppendStages(line, sampler.Stages, f * StageCount);
            }

            BloodFXBootstrap.Log?.LogInfo(line.ToString());

            for (int i = index; i < _pendingSamplers - 1; i++)
                Samplers[i] = Samplers[i + 1];

            Samplers[_pendingSamplers - 1] = sampler;
            _pendingSamplers--;
        }

        /// <summary><c>[prefix=.. claim=..]</c> of the stages that ran in the frame; nothing when none did.</summary>
        private static void AppendStages(StringBuilder line, long[] stages, int offset)
        {
            bool any = false;
            for (int s = 0; s < StageCount; s++)
            {
                long ticks = stages[offset + s];
                if (ticks <= 0L)
                    continue;

                line.Append(any ? ' ' : '[').Append(StageNames[s]).Append('=');
                AppendMs(line, ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                any = true;
            }

            if (any)
                line.Append(']');
        }

        private static StringBuilder AppendMs(StringBuilder line, double ms)
        {
            return line.Append(ms.ToString("0.00", CultureInfo.InvariantCulture));
        }

        /// <summary>
        /// The frames around one gib death. A fixed-step count of -1 marks a frame not yet sampled,
        /// a negative before-frame one the ring no longer held.
        /// </summary>
        private sealed class FrameSampler
        {
            internal const int FrameCount = 6;

            internal readonly float[] Ms = new float[FrameCount];
            internal readonly int[] FixedSteps = new int[FrameCount];
            internal readonly float[] Before = new float[BeforeFrames];
            internal readonly long[] Stages = new long[StageFrames * StageCount];
            internal uint DeathId;
            internal int LaunchFrame;

            internal void Clear()
            {
                DeathId = 0u;
                LaunchFrame = 0;
                for (int i = 0; i < FrameCount; i++)
                {
                    Ms[i] = 0f;
                    FixedSteps[i] = -1;
                }

                for (int i = 0; i < BeforeFrames; i++)
                    Before[i] = -1f;

                Array.Clear(Stages, 0, Stages.Length);
            }
        }
    }
}
