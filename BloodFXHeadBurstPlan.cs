using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The head crush's blood blast (<c>Creature.HeadCrush</c>): its tune, its heading, where its
    /// thrown blood lands and which deaths hold their pool for it. Plain BCL and
    /// <c>UnityEngine.Vector3</c>; <c>BloodFXDirector.PlayHeadBurst</c> plays what it decides.
    ///
    /// <para>The heading is the death velocity the crushing creature handed <c>KillPlayer</c>. The
    /// crush's GibPartial.v2 message carries it to every peer on the claim's velocity grid, so the
    /// blast leaves the same way on every machine.</para>
    /// </summary>
    internal static class BloodFXHeadBurstPlan
    {
        /// <summary>Size of the burst and spray against a neck spurt's: droplets, their spread and their travel grow by it.</summary>
        internal const float SizeScale = 2f;

        /// <summary>Multiplies the authored start speed of the burst and spray, so the blood flies that much faster than a spurt's.</summary>
        internal const float StartSpeedMultiplier = 2f;

        /// <summary>Multiplies the droplet count on top of the heavy tier and 'Blood Amount'.</summary>
        internal const float EmissionMultiplier = 2f;

        /// <summary>Half-angle of the cone the blast is thrown in, degrees: how wide it fans out around the heading.</summary>
        internal const float ConeHalfAngleDegrees = 30f;

        /// <summary>Radius of the cone where the blast leaves the neck, metres before <see cref="SizeScale"/>: how thick the jet starts.</summary>
        internal const float ConeRadiusMetres = 0.06f;

        /// <summary>Slowest death velocity, m/s, that aims the blast; a slower death throws it along the neck.</summary>
        internal const float MinHeadingSpeed = 0.1f;

        /// <summary>How far ahead of the neck along the heading the mist puff hangs, metres.</summary>
        internal const float MistLeadMetres = 0.35f;

        /// <summary>How far ahead of the neck, level along the heading, the thrown blood's pool lands, metres.</summary>
        internal const float LandingDistanceMetres = 1.5f;

        /// <summary>
        /// How long a held pool waits for its crush message to be queued here before it goes down at
        /// the kill spot, seconds. The victim sends its gib claim in the same <c>KillPlayer</c> call as
        /// its kill ServerRpc, so the host publishes the crush in the frame it sends the kill RPC
        /// (<c>BloodFXGibNetwork.OnHostObservedDeath</c> or <c>OnClaim</c>). The transport delivers
        /// every reliable send of one connection in order (Steam's one reliable ordered stream, Unity
        /// Transport's one reliable sequenced pipeline), so the message arrives with the kill or one
        /// resend later, and the corpse is ready one frame after the kill.
        /// </summary>
        internal const double MessageWaitSeconds = 1.0;

        /// <summary>
        /// Once its crush message is queued here, the longest a held pool waits for that message's
        /// outcome, seconds: the queue's own wait for the ragdoll. It also ends the wait of a pool
        /// whose message left the queue without one (dropped because the player died again, or
        /// replaced by the slot's newer death).
        /// </summary>
        internal const double PoolWaitSeconds = BloodFXGibPartialQueue.MaxWaitSeconds;

        /// <summary>Whether <paramref name="deathVelocity"/> is fast enough to aim the blast (<see cref="MinHeadingSpeed"/>).</summary>
        internal static bool HeadsAlongVelocity(Vector3 deathVelocity)
        {
            return deathVelocity.sqrMagnitude >= MinHeadingSpeed * MinHeadingSpeed;
        }

        /// <summary>
        /// The blast's direction: <paramref name="deathVelocity"/> normalised when it
        /// <see cref="HeadsAlongVelocity"/>, otherwise <paramref name="neckOutward"/> normalised
        /// (zero stays zero).
        /// </summary>
        internal static Vector3 Heading(Vector3 deathVelocity, Vector3 neckOutward)
        {
            return HeadsAlongVelocity(deathVelocity) ? deathVelocity.normalized : neckOutward.normalized;
        }

        /// <summary>
        /// Where the thrown blood comes down, at the neck's height: <see cref="LandingDistanceMetres"/>
        /// ahead of <paramref name="neck"/> along the level part of <paramref name="heading"/>; the
        /// neck itself when the heading is vertical or zero.
        /// </summary>
        internal static Vector3 LandingProbe(Vector3 neck, Vector3 heading)
        {
            var level = new Vector3(heading.x, 0f, heading.z);
            return level.sqrMagnitude < 0.0001f ? neck : neck + level.normalized * LandingDistanceMetres;
        }

        /// <summary>
        /// At the kill, whether the death's pool waits for a head crush's blast: a <c>Crushing</c>
        /// death (what the head crush caller kills with) on the head-gone ragdoll (what the crush
        /// always takes) on a machine sent head crushes. Vanilla's Crushing deaths with a body take
        /// the plain ragdoll and keep their pool at the kill. Not covered: a machine whose ragdoll
        /// list differs from the owner's, so the replicated crush index is not its head-gone
        /// ragdoll (the blast plays, the pool is already at the kill); a caller that kills with
        /// another cause; a crush message queued more than <see cref="MessageWaitSeconds"/> after
        /// its kill (the pool goes to the kill spot first).
        /// </summary>
        internal static bool HoldsPool(bool crushingCause, bool headGoneRagdoll, bool receivesHeadCrushes)
        {
            return crushingCause && headGoneRagdoll && receivesHeadCrushes;
        }

        /// <summary>
        /// Whether a pool that waited for a blast still belongs to its player's current death: the
        /// player is dead and lies as the corpse the pool waited under. A revive (alive again) or a
        /// newer death (another corpse) drops the pool unplaced.
        /// </summary>
        internal static bool IsCurrentDeath(bool playerDead, int currentCorpse, int waitedCorpse)
        {
            return playerDead && currentCorpse == waitedCorpse;
        }
    }

    /// <summary>One death pool to put down: its floor point and normal, whether it rides the ship, and its width.</summary>
    internal readonly struct BloodFXDeathPool
    {
        internal readonly Vector3 Point;
        internal readonly Vector3 Normal;

        /// <summary>The player died aboard: the pool rides the ship.</summary>
        internal readonly bool Aboard;

        internal readonly float Width;

        internal BloodFXDeathPool(Vector3 point, Vector3 normal, bool aboard, float width)
        {
            Point = point;
            Normal = normal;
            Aboard = aboard;
            Width = width;
        }

        /// <summary>The same pool on another floor spot.</summary>
        internal BloodFXDeathPool At(Vector3 point, Vector3 normal)
        {
            return new BloodFXDeathPool(point, normal, Aboard, Width);
        }
    }

    /// <summary>
    /// The death pools waiting for a head crush's blast, at most one per slot: a newer
    /// <see cref="Defer"/> of the slot replaces the older entry. Plain BCL. Each pool records the
    /// slot's death count it was held at (<see cref="BloodFXGibPartialQueue.NoteDeath"/>) and waits
    /// in two stages: up to <see cref="BloodFXHeadBurstPlan.MessageWaitSeconds"/> for a live message
    /// of that death to be queued here (<see cref="NoteQueued"/>), then up to
    /// <see cref="BloodFXHeadBurstPlan.PoolWaitSeconds"/> for that message's outcome. It is bound to
    /// the corpse it waits under, so only an outcome shown on that corpse takes it
    /// (<see cref="Take"/>): the blast, which puts it where its blood lands, or another message,
    /// which puts it at its kill-time spot. A queued message of its death that expires unshown
    /// hands it back (<see cref="Release"/>), and so does the end of either stage
    /// (<see cref="Expire"/>); round clear and session reset drop it (<see cref="Clear"/>).
    /// </summary>
    internal sealed class BloodFXHeadBurstPoolLedger
    {
        private readonly List<BloodFXWaitingPool> _entries = new List<BloodFXWaitingPool>(4);

        internal int Count => _entries.Count;

        /// <summary>
        /// Holds <paramref name="pool"/> of <paramref name="slot"/>'s death <paramref name="death"/>
        /// for the blast on <paramref name="corpse"/> (a corpse's instance id), from
        /// <paramref name="now"/> (seconds). <paramref name="messageQueued"/>: a live message of that
        /// death is already queued here (the host queues its own publish before the kill reaches
        /// this), so the pool starts in the second stage.
        /// </summary>
        internal void Defer(int slot, int death, int corpse, double now, bool messageQueued, in BloodFXDeathPool pool)
        {
            var entry = new BloodFXWaitingPool(slot, death, corpse, now, messageQueued, pool);
            int index = IndexOf(slot);
            if (index >= 0)
                _entries[index] = entry;
            else
                _entries.Add(entry);
        }

        /// <summary>
        /// A live message of <paramref name="slot"/>'s death <paramref name="death"/> was queued at
        /// <paramref name="now"/>: the pool of that death waits for its outcome. Another death's
        /// message leaves it as it is.
        /// </summary>
        internal void NoteQueued(int slot, int death, double now)
        {
            int index = IndexOf(slot);
            if (index >= 0 && _entries[index].Death == death)
            {
                BloodFXWaitingPool entry = _entries[index];
                _entries[index] = new BloodFXWaitingPool(entry.Slot, entry.Death, entry.Corpse, now, true, entry.Pool);
            }
        }

        /// <summary>
        /// An outcome shown on <paramref name="corpse"/> of <paramref name="slot"/> takes the slot's
        /// pool, once. An outcome on another corpse of the slot (an older or newer death) takes
        /// nothing and leaves the pool waiting.
        /// </summary>
        internal bool Take(int slot, int corpse, out BloodFXDeathPool pool)
        {
            int index = IndexOf(slot);
            if (index < 0 || _entries[index].Corpse != corpse)
            {
                pool = default;
                return false;
            }

            pool = _entries[index].Pool;
            _entries.RemoveAt(index);
            return true;
        }

        /// <summary>
        /// A live message of <paramref name="slot"/>'s death <paramref name="death"/> expired unshown:
        /// the pool of that death, if it waits, leaves into <paramref name="released"/>. Another
        /// death's pool stays.
        /// </summary>
        internal bool Release(int slot, int death, out BloodFXWaitingPool released)
        {
            int index = IndexOf(slot);
            if (index < 0 || _entries[index].Death != death)
            {
                released = default;
                return false;
            }

            released = _entries[index];
            _entries.RemoveAt(index);
            return true;
        }

        /// <summary>
        /// Clears <paramref name="into"/>, then moves every pool whose stage ran out into it, in
        /// arrival order: <see cref="BloodFXHeadBurstPlan.MessageWaitSeconds"/> with no message
        /// queued, <see cref="BloodFXHeadBurstPlan.PoolWaitSeconds"/> once one is.
        /// </summary>
        internal void Expire(double now, List<BloodFXWaitingPool> into)
        {
            into.Clear();
            int kept = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                BloodFXWaitingPool entry = _entries[i];
                double wait = entry.MessageQueued ? BloodFXHeadBurstPlan.PoolWaitSeconds : BloodFXHeadBurstPlan.MessageWaitSeconds;
                if (now - entry.Since >= wait)
                    into.Add(entry);
                else
                    _entries[kept++] = entry;
            }

            _entries.RemoveRange(kept, _entries.Count - kept);
        }

        internal void Clear()
        {
            _entries.Clear();
        }

        private int IndexOf(int slot)
        {
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Slot == slot)
                    return i;
            }

            return -1;
        }
    }

    /// <summary>
    /// One pool in <see cref="BloodFXHeadBurstPoolLedger"/>: its slot, the death count and the
    /// corpse it waits under, whether a live message of that death is queued, since when it waits
    /// in that stage, and the pool.
    /// </summary>
    internal readonly struct BloodFXWaitingPool
    {
        internal readonly int Slot;
        internal readonly int Death;
        internal readonly int Corpse;
        internal readonly double Since;
        internal readonly bool MessageQueued;
        internal readonly BloodFXDeathPool Pool;

        internal BloodFXWaitingPool(int slot, int death, int corpse, double since, bool messageQueued, in BloodFXDeathPool pool)
        {
            Slot = slot;
            Death = death;
            Corpse = corpse;
            Since = since;
            MessageQueued = messageQueued;
            Pool = pool;
        }
    }
}
