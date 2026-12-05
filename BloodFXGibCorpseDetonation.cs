using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// One host-certified post-death Full corpse detonation on a hard surface impact, wire kind
    /// <c>Y4NGZ.BloodFX.GibCorpse.v1</c>. Plain BCL.
    ///
    /// <para>Unlike <see cref="BloodFXGibOutcome"/> (pre-death Full gib where <c>spawnBody</c> was
    /// false), the corpse already exists on every peer when a flung dead ragdoll hits a wall or
    /// floor. This message names the slot so every capable peer safely deactivates its intact
    /// <c>DeadBodyInfo</c>, then bursts deterministic rebound-biased gib pieces, burst decals and
    /// wall decals at <see cref="ImpactPoint"/>. A <see cref="Replay"/> message is the host's
    /// late-join resend: it only deactivates the slot's corpse with no burst, pieces or sound
    /// (live resting pieces travel on <c>GibSnapshot.v1</c>).</para>
    ///
    /// <para>Layout: schema byte (1) | deathId uint (never 0) | slot ushort | seed uint | flags
    /// byte (bit 0 <see cref="InShipFlag"/>, bit 1 <see cref="ReplayFlag"/>; other bits rejected) |
    /// impactPoint 3 floats | impactNormal 3 floats (unit/non-zero on live) | launchVelocity 3
    /// floats | yaw float | suitId int | piece lifetime float seconds | survivorMax byte |
    /// chunkMax byte. Exactly <see cref="PayloadBytes"/> bytes; nothing may follow. When
    /// <see cref="InShip"/> is set, <see cref="ImpactPoint"/>, <see cref="ImpactNormal"/>,
    /// <see cref="LaunchVelocity"/> and <see cref="Yaw"/> are relative to
    /// <c>StartOfRound.elevatorTransform</c> on the wire, and world space locally.</para>
    /// </summary>
    internal readonly struct BloodFXGibCorpseDetonation
    {
        internal const int PayloadBytes = 62;
        internal const float MaxLifetimeSeconds = 300f;
        internal const float MinNormalSqrMagnitude = 0.0001f;

        internal const byte InShipFlag = 1;
        internal const byte ReplayFlag = 2;
        private const byte KnownFlags = InShipFlag | ReplayFlag;

        /// <summary>Monotonic within one host session, starting at 1; never 0.</summary>
        internal readonly uint DeathId;

        /// <summary>The dead player's slot (<c>allPlayerScripts</c> index), 0..65535 on the wire.</summary>
        internal readonly int Slot;

        /// <summary>Drives the deterministic piece layout and wall pass on every peer.</summary>
        internal readonly uint Seed;

        internal readonly bool InShip;

        /// <summary>Late-join hide replay: deactivate the slot's corpse only (no pieces, burst or sound).</summary>
        internal readonly bool Replay;

        internal readonly BloodFXGibVec3 ImpactPoint;
        internal readonly BloodFXGibVec3 ImpactNormal;
        internal readonly BloodFXGibVec3 LaunchVelocity;
        internal readonly float Yaw;
        internal readonly int SuitId;
        internal readonly float LifetimeSeconds;
        internal readonly int SurvivorMax;
        internal readonly int ChunkMax;

        internal BloodFXGibCorpseDetonation(
            uint deathId,
            int slot,
            uint seed,
            bool inShip,
            bool replay,
            BloodFXGibVec3 impactPoint,
            BloodFXGibVec3 impactNormal,
            BloodFXGibVec3 launchVelocity,
            float yaw,
            int suitId,
            float lifetimeSeconds,
            int survivorMax,
            int chunkMax)
        {
            DeathId = deathId;
            Slot = slot;
            Seed = seed;
            InShip = inShip;
            Replay = replay;
            ImpactPoint = impactPoint;
            ImpactNormal = impactNormal;
            LaunchVelocity = launchVelocity;
            Yaw = yaw;
            SuitId = suitId;
            LifetimeSeconds = lifetimeSeconds;
            SurvivorMax = BloodFXGibCounts.ClampSurvivors(survivorMax);
            ChunkMax = BloodFXGibCounts.ClampChunks(chunkMax);
        }

        internal BloodFXGibCorpseDetonation WithPose(
            BloodFXGibVec3 impactPoint,
            BloodFXGibVec3 impactNormal,
            BloodFXGibVec3 launchVelocity,
            float yaw,
            bool inShip)
        {
            return new BloodFXGibCorpseDetonation(
                DeathId, Slot, Seed, inShip, Replay, impactPoint, impactNormal, launchVelocity,
                yaw, SuitId, LifetimeSeconds, SurvivorMax, ChunkMax);
        }

        /// <summary>The same detonation marked as a late-join hide replay (zeroed pose, no burst).</summary>
        internal BloodFXGibCorpseDetonation WithReplay()
        {
            return new BloodFXGibCorpseDetonation(
                DeathId, Slot, 0u, false, true, default, default, default, 0f, SuitId, 0f, 0, 0);
        }

        internal void Write(BloodFXWireWriter writer)
        {
            byte flags = 0;
            if (InShip)
                flags |= InShipFlag;
            if (Replay)
                flags |= ReplayFlag;

            writer.Begin(BloodFXWire.GibCorpse.Schema);
            writer.WriteUInt32(DeathId);
            writer.WriteUInt16(unchecked((ushort)Slot));
            writer.WriteUInt32(Seed);
            writer.WriteByte(flags);
            ImpactPoint.Write(writer);
            ImpactNormal.Write(writer);
            LaunchVelocity.Write(writer);
            writer.WriteSingle(Yaw);
            writer.WriteInt32(SuitId);
            writer.WriteSingle(LifetimeSeconds);
            writer.WriteByte((byte)SurvivorMax);
            writer.WriteByte((byte)ChunkMax);
        }

        /// <summary>
        /// Decodes a reader opened on a <c>GibCorpse.v1</c> payload. Strict: rejects truncation,
        /// trailing bytes, deathId 0, unknown flags, non-finite floats, zero/near-zero normal on
        /// live messages, or lifetime outside its valid bounds.
        /// </summary>
        internal static bool TryRead(ref BloodFXWireReader reader, out BloodFXGibCorpseDetonation detonation)
        {
            detonation = default;
            if (!reader.TryReadUInt32(out uint deathId)
                || !reader.TryReadUInt16(out ushort slot)
                || !reader.TryReadUInt32(out uint seed)
                || !reader.TryReadByte(out byte flags)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 impactPoint)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 impactNormal)
                || !BloodFXGibVec3.TryRead(ref reader, out BloodFXGibVec3 launchVelocity)
                || !reader.TryReadSingle(out float yaw)
                || !reader.TryReadInt32(out int suitId)
                || !reader.TryReadSingle(out float lifetime)
                || !reader.TryReadByte(out byte survivorMax)
                || !reader.TryReadByte(out byte chunkMax)
                || !reader.IsAtEnd)
            {
                return false;
            }

            if (deathId == 0u
                || (flags & ~KnownFlags) != 0
                || !BloodFXGibVec3.IsFiniteValue(yaw)
                || !BloodFXGibVec3.IsFiniteValue(lifetime)
                || lifetime > MaxLifetimeSeconds)
            {
                return false;
            }

            bool inShip = (flags & InShipFlag) != 0;
            bool replay = (flags & ReplayFlag) != 0;
            if (replay)
            {
                if (inShip || lifetime < 0f)
                    return false;
            }
            else
            {
                if (lifetime <= 0f || !IsValidGeometry(impactPoint, impactNormal, launchVelocity))
                    return false;
            }

            detonation = new BloodFXGibCorpseDetonation(
                deathId,
                slot,
                seed,
                inShip,
                replay,
                impactPoint,
                impactNormal,
                launchVelocity,
                yaw,
                suitId,
                lifetime,
                survivorMax,
                chunkMax);
            return true;
        }

        internal static bool IsValidGeometry(
            in BloodFXGibVec3 impactPoint, in BloodFXGibVec3 impactNormal, in BloodFXGibVec3 impactVelocity)
        {
            if (!impactPoint.IsFinite || !impactNormal.IsFinite || !impactVelocity.IsFinite)
                return false;

            double sqr = (double)impactNormal.X * impactNormal.X
                + (double)impactNormal.Y * impactNormal.Y
                + (double)impactNormal.Z * impactNormal.Z;
            return sqr > MinNormalSqrMagnitude && sqr <= float.MaxValue;
        }
    }

    /// <summary>What a peer sees of a slot when draining pending corpse hides. Plain BCL.</summary>
    internal readonly struct BloodFXGibCorpseSlotView
    {
        internal readonly bool Dead;
        internal readonly int BodyId;

        internal BloodFXGibCorpseSlotView(bool dead, int bodyId)
        {
            Dead = dead;
            BodyId = bodyId;
        }
    }

    /// <summary>
    /// Host-side late-join records of post-death Full corpse detonations. Plain BCL.
    ///
    /// <para>At most one record per slot: a newer death of the slot replaces any older one. On a
    /// capable joiner's <c>ClientReady</c> the host replays each live record marked
    /// <see cref="BloodFXGibCorpseDetonation.Replay"/> so the joiner silently deactivates any copy
    /// of that corpse. Cleared on round clear, session reset, disconnect, slot reassignment and
    /// individual revive.</para>
    /// </summary>
    internal sealed class BloodFXGibCorpseRecords
    {
        private readonly List<BloodFXGibCorpseDetonation> _records = new List<BloodFXGibCorpseDetonation>(4);

        internal int Count => _records.Count;

        internal void Put(in BloodFXGibCorpseDetonation detonation)
        {
            int index = IndexOfSlot(detonation.Slot);
            if (index >= 0)
                _records[index] = detonation;
            else
                _records.Add(detonation);
        }

        internal bool TryGet(int slot, out BloodFXGibCorpseDetonation detonation)
        {
            int index = IndexOfSlot(slot);
            detonation = index >= 0 ? _records[index] : default;
            return index >= 0;
        }

        internal bool RemoveSlot(int slot)
        {
            int index = IndexOfSlot(slot);
            if (index < 0)
                return false;

            _records.RemoveAt(index);
            return true;
        }

        internal int SlotAt(int index)
        {
            return _records[index].Slot;
        }

        internal void CollectForJoin(List<BloodFXGibCorpseDetonation> into)
        {
            if (into == null)
                throw new ArgumentNullException(nameof(into));

            for (int i = 0; i < _records.Count; i++)
                into.Add(_records[i].WithReplay());
        }

        internal void Clear()
        {
            _records.Clear();
        }

        private int IndexOfSlot(int slot)
        {
            for (int i = 0; i < _records.Count; i++)
            {
                if (_records[i].Slot == slot)
                    return i;
            }

            return -1;
        }
    }

    /// <summary>
    /// A peer's pending post-death corpse hides waiting for <c>DeadBodyInfo</c> to exist on that
    /// peer, plus a bounded dedupe ring independent of <see cref="BloodFXGibDedupe"/> (so a late
    /// joiner receiving <c>GibSnapshot.v1</c> before a <c>GibCorpse.v1</c> replay under the same
    /// <c>DeathId</c> still deactivates the corpse). Plain BCL.
    /// </summary>
    internal sealed class BloodFXGibCorpseQueue
    {
        internal const double MaxWaitSeconds = 5.0;
        private const int SeenCapacity = 64;

        private readonly List<Pending> _pending = new List<Pending>(4);
        private readonly uint[] _seen = new uint[SeenCapacity];
        private int _seenCount;
        private int _seenNext;

        internal int Count => _pending.Count;

        /// <summary>
        /// Marks <paramref name="deathId"/> seen for corpse-hiding if it has not been processed yet.
        /// False for duplicates or deathId 0.
        /// </summary>
        internal bool TryMarkSeen(uint deathId)
        {
            if (deathId == 0u || WasSeen(deathId))
                return false;

            MarkSeen(deathId);
            return true;
        }

        /// <summary>
        /// Queues a corpse hide for <paramref name="slot"/> when <c>deadBody</c> was not yet
        /// available at message arrival. A newer deathId for the same slot supersedes an older one.
        /// <paramref name="initiallyDead"/> records whether the slot was already observed dead at
        /// arrival so an immediate revive voids the hide without waiting out the timeout, while a
        /// live message arriving before <c>KillPlayerClientRpc</c> waits for that death cleanly.
        /// </summary>
        internal void Enqueue(uint deathId, int slot, bool replay, double now, int deathCount, bool initiallyDead = false)
        {
            if (deathId == 0u || slot < 0)
                return;

            var entry = new Pending(deathId, slot, replay, now, deathCount, initiallyDead);
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Slot != slot)
                    continue;
                if (deathId < _pending[i].DeathId)
                    return;

                _pending[i] = entry;
                return;
            }

            _pending.Add(entry);
        }

        /// <summary>
        /// Drains pending hides: drops live entries whose slot died again or revived after being
        /// seen dead, latches live entries that arrived before <c>KillPlayerClientRpc</c> onto the
        /// arriving death, moves ready slots into <paramref name="ready"/>, and expires entries
        /// older than <see cref="MaxWaitSeconds"/>.
        /// </summary>
        internal void Drain(
            double now,
            Func<int, int> currentDeathOf,
            Func<int, BloodFXGibCorpseSlotView> viewOf,
            List<int> ready,
            List<uint> expired)
        {
            ready.Clear();
            expired.Clear();
            int kept = 0;
            for (int i = 0; i < _pending.Count; i++)
            {
                Pending entry = _pending[i];
                BloodFXGibCorpseSlotView view = viewOf(entry.Slot);

                if (!entry.Replay)
                {
                    int currentDeath = currentDeathOf(entry.Slot);
                    if (entry.SawDead)
                    {
                        if (!view.Dead || entry.DeathCount < currentDeath)
                            continue;
                    }
                    else
                    {
                        // Waiting for KillPlayerClientRpc to arrive on this peer.
                        if (currentDeath > entry.DeathCount + 1)
                            continue;

                        if (!view.Dead)
                        {
                            // A death occurred and already revived before Drain ran: void.
                            if (currentDeath > entry.DeathCount)
                                continue;

                            if (now - entry.Since >= MaxWaitSeconds)
                            {
                                expired.Add(entry.DeathId);
                                continue;
                            }

                            _pending[kept++] = entry;
                            continue;
                        }

                        entry = entry.WithSawDead(currentDeath);
                    }
                }
                else if (!view.Dead)
                {
                    if (entry.SawDead)
                        continue;

                    if (now - entry.Since >= MaxWaitSeconds)
                    {
                        expired.Add(entry.DeathId);
                        continue;
                    }

                    _pending[kept++] = entry;
                    continue;
                }

                if (view.BodyId != 0)
                {
                    ready.Add(entry.Slot);
                    continue;
                }

                if (now - entry.Since >= MaxWaitSeconds)
                {
                    expired.Add(entry.DeathId);
                    continue;
                }

                _pending[kept++] = entry.WithSawDead(entry.DeathCount);
            }

            _pending.RemoveRange(kept, _pending.Count - kept);
        }

        /// <summary>Drops any queued hide waiting on <paramref name="slot"/> (disconnect or reassign).</summary>
        internal int DropSlot(int slot)
        {
            int dropped = 0;
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Slot != slot)
                    continue;

                _pending.RemoveAt(i);
                dropped++;
            }

            return dropped;
        }

        internal void Clear()
        {
            _pending.Clear();
            _seenCount = 0;
            _seenNext = 0;
        }

        private bool WasSeen(uint deathId)
        {
            for (int i = 0; i < _seenCount; i++)
            {
                if (_seen[i] == deathId)
                    return true;
            }

            return false;
        }

        private void MarkSeen(uint deathId)
        {
            _seen[_seenNext] = deathId;
            _seenNext = (_seenNext + 1) % SeenCapacity;
            if (_seenCount < SeenCapacity)
                _seenCount++;
        }

        private readonly struct Pending
        {
            internal readonly uint DeathId;
            internal readonly int Slot;
            internal readonly bool Replay;
            internal readonly double Since;
            internal readonly int DeathCount;
            internal readonly bool SawDead;

            internal Pending(uint deathId, int slot, bool replay, double since, int deathCount, bool sawDead = false)
            {
                DeathId = deathId;
                Slot = slot;
                Replay = replay;
                Since = since;
                DeathCount = deathCount;
                SawDead = sawDead;
            }

            internal Pending WithSawDead(int deathCount)
            {
                return SawDead && DeathCount == deathCount
                    ? this
                    : new Pending(DeathId, Slot, Replay, Since, deathCount, true);
            }
        }
    }
}
