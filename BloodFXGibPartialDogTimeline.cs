using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>One dog tear a <see cref="BloodFXGibPartialDogTimeline"/> fired.</summary>
    internal readonly struct BloodFXGibDogTearEvent
    {
        internal readonly BloodFXGibPartialLimb Limb;

        /// <summary>True for a tear whose moment passed before the plan arrived: hide only, no piece, no blood.</summary>
        internal readonly bool Silent;

        internal BloodFXGibDogTearEvent(BloodFXGibPartialLimb limb, bool silent)
        {
            Limb = limb;
            Silent = silent;
        }
    }

    /// <summary>What a <see cref="BloodFXGibPartialDogTimeline"/> did with a tear plan.</summary>
    internal enum BloodFXGibDogPlanAdmission
    {
        /// <summary>Taken: its tears fire from <see cref="BloodFXGibPartialDogTimeline.Tick"/>.</summary>
        Timed = 0,

        /// <summary>The kill animation already ended undisturbed: hide the limbs now, as a Replay.</summary>
        HideNow = 1,

        /// <summary>Not a Tear plan, a second plan, or the kill animation was interrupted: show nothing.</summary>
        Dropped = 2
    }

    /// <summary>
    /// When a dog's tears happen on one peer (#1414 D-d, D-j). Plain BCL; one instance per slot
    /// for one death, fed by the Unity side from <c>MouthDogAI</c> and the GibPartial message.
    ///
    /// <para>Vanilla <c>MouthDogAI.KillPlayer</c> runs on every peer: <c>MouthDogAI.cs:767</c>
    /// <c>TakeBodyInMouth</c> pins the body (<see cref="OnPinned"/>), <c>:768-778</c> rotates for
    /// 2 s (the tear window), <c>:779</c> holds <c>WaitForSeconds(3.01f)</c>, <c>:780</c>
    /// <c>DropCarriedBody</c>. <c>StopKillAnimation</c> (<c>:787-799</c>, also reached from
    /// <c>KillEnemy</c> <c>:861-867</c>) drops the body early (<see cref="Interrupt"/>). The
    /// timeline only ever fires tears: the body is vanilla's to hold and drop.</para>
    ///
    /// <para>Rules: a planned tear fires (not silent) at the first tick at or after
    /// pin + its offset when the plan arrived by the end of the window and nothing interrupted.
    /// A plan arriving after pin + 2 s (or a Replay) fires every tear Silent on the next tick.
    /// <see cref="Interrupt"/>, or the body no longer pinned before pin + 2 s, cancels every tear
    /// not fired yet and drops a plan that comes later. A plan with no pin cancels after
    /// <see cref="PlanWithoutPinSeconds"/>; a pin with no plan finishes at pin + 2 + 3.01 s.
    /// Nothing fires once <see cref="IsFinished"/>.</para>
    /// </summary>
    internal sealed class BloodFXGibPartialDogTimeline
    {
        /// <summary>The rotate window after the pin, <c>MouthDogAI.cs:768-778</c>.</summary>
        internal const double WindowSeconds = 2.0;

        /// <summary>The hold after the window, <c>MouthDogAI.cs:779</c>.</summary>
        internal const double HoldSeconds = 3.01;

        /// <summary>How long a plan waits for its pin before it is cancelled (D-j).</summary>
        internal const double PlanWithoutPinSeconds = 2.5;

        private readonly BloodFXGibPartialLimb[] _limbs = new BloodFXGibPartialLimb[BloodFXGibPartialLimbs.LimbCount];
        private readonly int[] _offsetMs = new int[BloodFXGibPartialLimbs.LimbCount];
        private readonly bool[] _silent = new bool[BloodFXGibPartialLimbs.LimbCount];
        private int _tearCount;

        private bool _pinned;
        private double _pinTime;
        private bool _hasPlan;
        private double _planTime;
        private bool _interrupted;
        private bool _finished;
        private BloodFXGibPartialLimb _pending;
        private BloodFXGibPartialLimb _torn;
        private BloodFXGibPartialLimb _cancelled;

        /// <summary>No tear will fire any more.</summary>
        internal bool IsFinished => _finished;

        /// <summary>The kill animation was cut short (<see cref="Interrupt"/> or an early unpin).</summary>
        internal bool Interrupted => _interrupted;

        /// <summary>Every limb fired so far, silent or not; the host shrinks its join record to it.</summary>
        internal BloodFXGibPartialLimb TornMask => _torn;

        /// <summary>Every planned limb that will never fire.</summary>
        internal BloodFXGibPartialLimb CancelledMask => _cancelled;

        /// <summary><c>MouthDogAI.cs:767</c>: the dog took the body in its mouth. A second pin is ignored.</summary>
        internal void OnPinned(double now)
        {
            if (_finished || _pinned)
                return;

            _pinned = true;
            _pinTime = now;
        }

        /// <summary>
        /// The host's Tear plan for this death: the tears are the seeded plan of
        /// <see cref="BloodFXGibPartialMessage.Seed"/> restricted to the message's limbs (a limb
        /// outside the seeded plan fires Silent on the next tick).
        /// </summary>
        internal BloodFXGibDogPlanAdmission OnPlan(in BloodFXGibPartialMessage tear, double now)
        {
            if (tear.Kind != BloodFXGibKind.Tear || _hasPlan)
                return BloodFXGibDogPlanAdmission.Dropped;
            if (_interrupted)
                return BloodFXGibDogPlanAdmission.Dropped;
            if (_finished)
                return BloodFXGibDogPlanAdmission.HideNow;

            _hasPlan = true;
            _planTime = now;
            bool late = tear.Replay || (_pinned && now > _pinTime + WindowSeconds);
            BloodFXGibDogTearPlan plan = BloodFXGibPartialPlan.DogTears(tear.Seed);

            for (int i = 0; i < plan.Count; i++)
            {
                BloodFXGibPartialLimb limb = plan.Limb(i);
                if ((tear.Limbs & limb) != 0)
                    AddTear(limb, plan.OffsetMilliseconds(i), late);
            }

            for (int bit = 0; bit < BloodFXGibPartialLimbs.LimbCount; bit++)
            {
                var limb = (BloodFXGibPartialLimb)(1 << bit);
                if ((tear.Limbs & limb) != 0 && (plan.Mask & limb) == 0)
                    AddTear(limb, -1, true);
            }

            if (_tearCount == 0)
                _finished = true;
            return BloodFXGibDogPlanAdmission.Timed;
        }

        /// <summary>
        /// <c>MouthDogAI.cs:787-799</c> <c>StopKillAnimation</c> (also <c>KillEnemy</c>,
        /// <c>:861-867</c>), the dog gone, a round clear or a session reset: every tear not fired
        /// yet is cancelled and a later plan is dropped. A Silent tear already due still fires.
        /// </summary>
        internal void Interrupt()
        {
            if (_finished)
                return;

            _interrupted = true;
            CancelTimed();
            FinishWhenIdle();
        }

        /// <summary>
        /// Advances to <paramref name="now"/> and appends every tear that fires to
        /// <paramref name="fired"/> (not cleared). <paramref name="stillPinned"/>: the body is
        /// still in this dog's <c>mouthGrip</c>.
        /// </summary>
        internal void Tick(double now, bool stillPinned, List<BloodFXGibDogTearEvent> fired)
        {
            if (_finished)
                return;

            if (_pinned && !stillPinned && now < _pinTime + WindowSeconds)
            {
                _interrupted = true;
                CancelTimed();
            }

            for (int i = 0; i < _tearCount; i++)
            {
                BloodFXGibPartialLimb limb = _limbs[i];
                if ((_pending & limb) == 0)
                    continue;

                if (_silent[i] || (!_interrupted && _pinned && now >= _pinTime + _offsetMs[i] / 1000.0))
                {
                    _pending &= ~limb;
                    _torn |= limb;
                    fired.Add(new BloodFXGibDogTearEvent(limb, _silent[i]));
                }
            }

            if (_hasPlan && !_pinned && now >= _planTime + PlanWithoutPinSeconds)
                CancelTimed();

            if (!_hasPlan && _pinned && now >= _pinTime + WindowSeconds + HoldSeconds)
                _finished = true;

            FinishWhenIdle();
        }

        private void AddTear(BloodFXGibPartialLimb limb, int offsetMs, bool silent)
        {
            if ((_pending & limb) != 0)
                return;

            _limbs[_tearCount] = limb;
            _offsetMs[_tearCount] = offsetMs;
            _silent[_tearCount] = silent;
            _tearCount++;
            _pending |= limb;
        }

        // Cancels every pending tear that waits for its moment; Silent tears are already due.
        private void CancelTimed()
        {
            for (int i = 0; i < _tearCount; i++)
            {
                BloodFXGibPartialLimb limb = _limbs[i];
                if ((_pending & limb) == 0 || _silent[i])
                    continue;

                _pending &= ~limb;
                _cancelled |= limb;
            }
        }

        private void FinishWhenIdle()
        {
            if (_pending != BloodFXGibPartialLimb.None)
                return;
            if (_hasPlan || _interrupted)
                _finished = true;
        }
    }
}
