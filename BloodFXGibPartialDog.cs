using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The Eyeless Dog's Tear deaths on one peer (#1414 S2, D-d, D-j). Vanilla
    /// <c>MouthDogAI.KillPlayer</c> runs on every peer (MouthDogAI.cs:737-785): <c>:767</c>
    /// <c>TakeBodyInMouth</c> pins the body by <c>bodyParts[5]</c> to <c>mouthGrip</c>
    /// (<c>:841-847</c>), <c>:768-778</c> shakes it for 2 s, <c>:779-780</c> holds 3.01 s and drops
    /// it. <c>StopKillAnimation</c> (<c>:787-799</c>, also from <c>KillEnemy</c> <c>:861-867</c>)
    /// drops it early.
    ///
    /// <para>One <see cref="BloodFXGibPartialDogTimeline"/> per victim slot joins the pin (the
    /// <c>TakeBodyInMouth</c> postfix) and the host's Tear plan (<see cref="OnPlan"/>), whichever
    /// comes first. Each frame <see cref="Tick"/> says whether the body still hangs from that
    /// dog's jaw and tears the limbs the timeline fires, each piece leaving with the jaw's
    /// velocity over the last three frames. A dog that stops, dies or is destroyed cancels the
    /// tears still to come. The body is vanilla's to hold and drop; nothing here writes it.</para>
    ///
    /// <para>A pin that never saw a plan stays a little after its timeline ends, so a plan that
    /// arrives late hides the limbs silently instead of waiting for a pin that already happened.
    /// On the host, a timeline whose tears were cut short shrinks the late-join record to the
    /// tears that happened.</para>
    /// </summary>
    internal static class BloodFXGibPartialDog
    {
        private const int JawSamples = 4;

        // How long a finished timeline that never saw a plan waits for a late one.
        private const double LatePlanSeconds = BloodFXGibPartialQueue.MaxWaitSeconds;

        private static readonly List<Entry> Entries = new List<Entry>(4);
        private static readonly List<BloodFXGibDogTearEvent> Fired = new List<BloodFXGibDogTearEvent>(2);

        // Vanilla's kill coroutine runs on this clock (MouthDogAI.cs:758, :768-771).
        private static double Clock => Time.timeSinceLevelLoad;

        /// <summary><c>MouthDogAI.TakeBodyInMouth</c> postfix, every peer: the dog has the body in its jaw.</summary>
        internal static void OnPinned(MouthDogAI dog, DeadBodyInfo body)
        {
            if (dog == null || body == null)
                return;

            int slot = body.playerObjectId;
            Entry entry = Find(slot);
            if (entry != null && entry.Pinned && entry.Body != body)
            {
                // The slot's earlier death: its tears are over.
                Retire(entry);
                Entries.Remove(entry);
                entry = null;
            }

            if (entry == null)
            {
                entry = new Entry(slot);
                Entries.Add(entry);
            }

            if (entry.Pinned)
                return;

            entry.Pinned = true;
            entry.Dog = dog;
            entry.Body = body;
            entry.Timeline.OnPinned(Clock);
        }

        /// <summary>
        /// <c>MouthDogAI.StopKillAnimation</c> prefix (its ClientRpc, and <c>KillEnemy</c>): the
        /// dog lets go early, so its tears still to come are cancelled.
        /// </summary>
        internal static void OnStopped(MouthDogAI dog)
        {
            if ((object)dog == null)
                return;

            for (int i = 0; i < Entries.Count; i++)
            {
                Entry entry = Entries[i];
                if (entry.Pinned && ReferenceEquals(entry.Dog, dog))
                    entry.Timeline.Interrupt();
            }
        }

        /// <summary>
        /// A live Tear message: joins the slot's timeline. Timed: the timeline tears the limbs.
        /// HideNow: the kill animation already ended, hide them silently. Dropped: it was cut short,
        /// or it is a second plan of the death. <paramref name="interrupted"/>: Dropped because the
        /// kill animation was cut short before this, the death's first plan, arrived.
        /// </summary>
        internal static BloodFXGibDogPlanAdmission OnPlan(in BloodFXGibPartialMessage plan, out bool interrupted)
        {
            Entry entry = Find(plan.Slot);
            if (entry != null && IsStale(entry, plan))
            {
                Retire(entry);
                Entries.Remove(entry);
                entry = null;
            }

            if (entry == null)
            {
                entry = new Entry(plan.Slot);
                Entries.Add(entry);
            }

            bool duplicate = entry.HasPlan;
            BloodFXGibDogPlanAdmission admission = entry.Timeline.OnPlan(plan, Clock);
            interrupted = admission == BloodFXGibDogPlanAdmission.Dropped && !duplicate && entry.Timeline.Interrupted;
            if (admission == BloodFXGibDogPlanAdmission.Timed)
            {
                entry.HasPlan = true;
                entry.Plan = plan;
            }
            else if (entry.Timeline.IsFinished)
            {
                Entries.Remove(entry);
            }

            return admission;
        }

        /// <summary>Per frame. Free when no dog holds or awaits a body.</summary>
        internal static void Tick()
        {
            if (Entries.Count == 0)
                return;

            double now = Clock;
            float sampleTime = Time.timeSinceLevelLoad;
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = Entries[i];
                bool stillPinned = false;
                if (entry.Pinned && !entry.Timeline.IsFinished)
                {
                    MouthDogAI dog = entry.Dog;
                    if (dog == null || dog.isEnemyDead)
                    {
                        entry.Timeline.Interrupt();
                    }
                    else
                    {
                        Transform jaw = dog.mouthGrip;
                        DeadBodyInfo body = entry.Body;
                        stillPinned = jaw != null
                            && body != null
                            && body.attachedTo == jaw
                            && body.bodyParts != null
                            && body.bodyParts.Length > BloodFXGibPartialBody.PinBodyPart
                            && body.attachedLimb == body.bodyParts[BloodFXGibPartialBody.PinBodyPart];
                        if (jaw != null)
                            entry.SampleJaw(jaw.position, sampleTime);
                    }
                }

                Fired.Clear();
                entry.Timeline.Tick(now, stillPinned, Fired);
                for (int f = 0; f < Fired.Count; f++)
                    Tear(entry, Fired[f]);

                if (!entry.Timeline.IsFinished)
                    continue;

                if (entry.HasPlan)
                {
                    Retire(entry);
                    Entries.RemoveAt(i);
                }
                else if (entry.FinishedAt < 0.0)
                {
                    entry.FinishedAt = now;
                }
                else if (now - entry.FinishedAt >= LatePlanSeconds)
                {
                    Entries.RemoveAt(i);
                }
            }

            Fired.Clear();
        }

        /// <summary>Round clear and session reset: every timeline is dropped; nothing more tears.</summary>
        internal static void Clear()
        {
            Entries.Clear();
            Fired.Clear();
        }

        private static void Tear(Entry entry, BloodFXGibDogTearEvent tear)
        {
            if (!entry.HasPlan)
                return;

            DeadBodyInfo body = entry.Body;
            if (body == null)
                body = BodyOf(entry.Slot);

            BloodFXGibPartialBody.ApplyDogTear(body, entry.Plan, tear, entry.JawVelocity());
        }

        /// <summary>
        /// Cancels what the timeline has not fired yet. On the host the death's join record keeps
        /// only the tears that happened.
        /// </summary>
        private static void Retire(Entry entry)
        {
            entry.Timeline.Interrupt();
            if (entry.HasPlan && entry.Timeline.CancelledMask != BloodFXGibPartialLimb.None)
                BloodFXGibPartialNetwork.OnHostTearsCut(entry.Slot, entry.Plan.DeathId, entry.Timeline.TornMask);
        }

        /// <summary>The entry belongs to an earlier death of the slot than <paramref name="plan"/>.</summary>
        private static bool IsStale(Entry entry, in BloodFXGibPartialMessage plan)
        {
            if (entry.HasPlan && entry.Plan.DeathId != plan.DeathId)
                return true;

            return entry.Pinned && (entry.Body == null || entry.Body != BodyOf(plan.Slot));
        }

        private static Entry Find(int slot)
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].Slot == slot)
                    return Entries[i];
            }

            return null;
        }

        private static DeadBodyInfo BodyOf(int slot)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null || slot < 0 || slot >= round.allPlayerScripts.Length)
                return null;

            return round.allPlayerScripts[slot] != null ? round.allPlayerScripts[slot].deadBody : null;
        }

        private sealed class Entry
        {
            internal readonly int Slot;
            internal readonly BloodFXGibPartialDogTimeline Timeline = new BloodFXGibPartialDogTimeline();

            internal bool Pinned;
            internal MouthDogAI Dog;
            internal DeadBodyInfo Body;

            internal bool HasPlan;
            internal BloodFXGibPartialMessage Plan;

            /// <summary>When a timeline that never saw a plan ended; -1 before.</summary>
            internal double FinishedAt = -1.0;

            // The jaw's last positions and times, a ring of JawSamples.
            private readonly Vector3[] _jawPositions = new Vector3[JawSamples];
            private readonly float[] _jawTimes = new float[JawSamples];
            private int _jawCount;
            private int _jawNext;

            internal Entry(int slot)
            {
                Slot = slot;
            }

            internal void SampleJaw(Vector3 position, float time)
            {
                _jawPositions[_jawNext] = position;
                _jawTimes[_jawNext] = time;
                _jawNext = (_jawNext + 1) % JawSamples;
                if (_jawCount < JawSamples)
                    _jawCount++;
            }

            /// <summary>The jaw's velocity from the oldest to the newest sample (three frames once the ring is full); zero without two samples apart in time.</summary>
            internal Vector3 JawVelocity()
            {
                if (_jawCount < 2)
                    return Vector3.zero;

                int newest = (_jawNext + JawSamples - 1) % JawSamples;
                int oldest = _jawCount < JawSamples ? 0 : _jawNext;
                float dt = _jawTimes[newest] - _jawTimes[oldest];
                return dt > 0f ? (_jawPositions[newest] - _jawPositions[oldest]) / dt : Vector3.zero;
            }
        }
    }
}
