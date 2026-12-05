using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>What the host ledger made of one gib claim (#1301).</summary>
    internal enum BloodFXGibClaimVerdict : byte
    {
        /// <summary>A new outcome: broadcast it and show it.</summary>
        Accepted,

        /// <summary>No death record yet: the claim waits for it, at most <see cref="BloodFXGibLedger.HoldSeconds"/>.</summary>
        Held,

        /// <summary>The sender does not control the slot now, or did not when the slot died.</summary>
        NotSlotOwner,

        /// <summary>This death already produced its outcome.</summary>
        AlreadyClaimed,

        /// <summary>Another claim for the slot is already waiting for its death record.</summary>
        HoldOccupied,

        /// <summary>The held claim waited past <see cref="BloodFXGibLedger.HoldSeconds"/>.</summary>
        HoldExpired,

        /// <summary>Nothing was held for the slot.</summary>
        NothingHeld,

        /// <summary>The death record is older than <see cref="BloodFXGibLedger.ClaimWindowSeconds"/>.</summary>
        WindowExpired,

        /// <summary>The slot is alive again on the host.</summary>
        SlotAlive,

        /// <summary>The claim names another cause than the death the host observed.</summary>
        CauseMismatch,

        /// <summary>The claim's policy epoch is not one of the host's last issued policies (#1414).</summary>
        UnknownEpoch,

        /// <summary>Under the claim's epoch, the host's rules give the death another kind than the claim names (#1414).</summary>
        KindMismatch,

        /// <summary>
        /// The claim's kind needs the body gone and the host saw the death keep it, or the other
        /// way round (<see cref="BloodFXGibKinds.BodyRule"/>, #1414 S2).
        /// </summary>
        BodyMismatch
    }

    /// <summary>The host's view of the slot a claim names, taken when the claim is evaluated.</summary>
    internal readonly struct BloodFXGibClaimCheck
    {
        /// <summary><c>BloodFXNet.SenderOwnsSlot(sender, slot)</c>.</summary>
        internal readonly bool SenderOwnsSlot;

        /// <summary>The slot's <c>isPlayerDead</c> on the host.</summary>
        internal readonly bool SlotIsDead;

        /// <summary>Host clock, seconds.</summary>
        internal readonly double Now;

        /// <summary>Layout seed for the outcome, if one is produced.</summary>
        internal readonly uint Seed;

        /// <summary>Epoch of the policy the host has issued now.</summary>
        internal readonly uint CurrentEpoch;

        /// <summary>Piece lifetime from that policy, seconds.</summary>
        internal readonly float LifetimeSeconds;

        /// <summary>The host's "Big Pieces Left" now; the outcome carries it to every peer.</summary>
        internal readonly int SurvivorMax;

        /// <summary>The host's "Small Chunks Left" now; the outcome carries it to every peer.</summary>
        internal readonly int ChunkMax;

        internal BloodFXGibClaimCheck(
            bool senderOwnsSlot,
            bool slotIsDead,
            double now,
            uint seed,
            uint currentEpoch,
            float lifetimeSeconds,
            int survivorMax,
            int chunkMax)
        {
            SenderOwnsSlot = senderOwnsSlot;
            SlotIsDead = slotIsDead;
            Now = now;
            Seed = seed;
            CurrentEpoch = currentEpoch;
            LifetimeSeconds = lifetimeSeconds;
            SurvivorMax = survivorMax;
            ChunkMax = chunkMax;
        }
    }

    internal readonly struct BloodFXGibClaimResult
    {
        internal readonly BloodFXGibClaimVerdict Verdict;

        /// <summary>The new outcome, world space. Meaningful only when <see cref="Verdict"/> is Accepted.</summary>
        internal readonly BloodFXGibOutcome Outcome;

        /// <summary>Accepted although the owner decided under another policy epoch (logged, still honoured).</summary>
        internal readonly bool StaleEpoch;

        internal BloodFXGibClaimResult(BloodFXGibClaimVerdict verdict, BloodFXGibOutcome outcome, bool staleEpoch)
        {
            Verdict = verdict;
            Outcome = outcome;
            StaleEpoch = staleEpoch;
        }

        internal bool Accepted => Verdict == BloodFXGibClaimVerdict.Accepted;
    }

    /// <summary>
    /// The host's gib death ledger (#1301). Plain BCL, so <c>tests/BloodFXGibRegression</c> drives
    /// every rule with explicit clocks.
    ///
    /// <para><b>Records.</b> Per slot, the death the host observed in its own
    /// <c>KillPlayerClientRpc</c> execute stage: cause, whether it kept its body (#1414 S2), host
    /// time, the owning client id at that moment and the host's <c>placeOfDeath</c>. A record is
    /// pending until one claim turns it into an outcome, then claimed; it is forgotten when the
    /// slot is invalidated (revive, alive again, disconnect, slot reassignment) or the window
    /// runs out.</para>
    ///
    /// <para><b>Claims.</b> Accepted once, when the sender owns the slot now and owned it at
    /// death, a pending record for the same cause exists whose body matches the claim's kind
    /// (<see cref="BloodFXGibKinds.BodyRule"/>), it is at most
    /// <see cref="ClaimWindowSeconds"/> old, and the slot is still dead. A claim that arrives
    /// before any record waits at most <see cref="HoldSeconds"/>, one per slot, and is resolved by
    /// the next record. A claim made under a stale policy epoch is honoured: the owner has already
    /// removed the body on every peer, and refusing would only take the pieces away. (The network
    /// layer checks the claim's kind against the rules of its epoch before it reaches here.)</para>
    ///
    /// <para><b>Outcomes.</b> deathIds rise monotonically for the life of the ledger (a round
    /// clear does not restart them), so no two deaths of one host session share an id. The
    /// position is the claim's unless it lies more than <see cref="MaxClaimDriftMetres"/> from the
    /// host's place of death, then the host's; the kind and source key are the claim's. The newest
    /// <see cref="MaxActiveOutcomes"/> are kept for join snapshots; the oldest is dropped first.</para>
    /// </summary>
    internal sealed class BloodFXGibLedger
    {
        internal const double ClaimWindowSeconds = 10.0;
        internal const double HoldSeconds = 2.0;
        internal const float MaxClaimDriftMetres = 10f;
        internal const int MaxActiveOutcomes = 8;

        /// <summary>Highest slot count tracked (lobby-size mods raise the vanilla four).</summary>
        internal const int MaxSlots = 256;

        private const int InitialSlots = 8;

        private SlotState[] _slots = new SlotState[InitialSlots];
        private readonly ActiveOutcome[] _active = new ActiveOutcome[MaxActiveOutcomes];
        private int _activeCount;
        private uint _lastDeathId;

        private enum RecordState : byte
        {
            None,
            Pending,
            Claimed
        }

        private struct SlotState
        {
            internal RecordState State;
            internal BloodFXGibKind ClaimedKind;
            internal int Cause;
            internal bool BodyKept;
            internal double DiedAt;
            internal ulong Owner;
            internal BloodFXGibVec3 Place;

            internal bool Holding;
            internal ulong HoldSender;
            internal BloodFXGibClaim HoldClaim;
            internal double HeldSince;
        }

        private struct ActiveOutcome
        {
            internal uint DeathId;
            internal int SuitId;
            internal double StartedAt;
            internal float Lifetime;
            internal BloodFXGibKind Kind;
        }

        /// <summary>The newest deathId issued; 0 before the first.</summary>
        internal uint LastDeathId => _lastDeathId;

        /// <summary>
        /// Issues the next deathId outside any claim: a corpse's first impact tear (#1571 Track B)
        /// tears under it, so it never collides with a claimed death's.
        /// </summary>
        internal uint IssueDeathId()
        {
            return NextDeathId();
        }

        /// <summary>
        /// Host: certifies a post-death corpse impact gib (<see cref="BloodFXGibKind.Full"/> or
        /// <see cref="BloodFXGibKind.Partial"/>) for an already-dead <paramref name="slot"/>,
        /// issuing the next monotonic <paramref name="deathId"/> and marking
        /// <see cref="IsBodyGibbed"/> true so the corpse can never detonate or tear twice. When
        /// <paramref name="kind"/> is <see cref="BloodFXGibKind.Full"/>, the death is also tracked
        /// as an active outcome so join snapshots carry its resting pieces. False when the slot is
        /// out of range, the kind is neither Full nor Partial, or the slot is already gibbed.
        /// </summary>
        internal bool TryCertifyPostDeath(
            int slot,
            BloodFXGibKind kind,
            ulong ownerClientId,
            int suitId,
            double now,
            float lifetimeSeconds,
            out uint deathId)
        {
            deathId = 0u;
            if ((kind != BloodFXGibKind.Full && kind != BloodFXGibKind.Partial)
                || !EnsureSlot(slot)
                || IsBodyGibbed(slot))
            {
                return false;
            }

            ref SlotState state = ref _slots[slot];
            state.State = RecordState.Claimed;
            state.ClaimedKind = kind;
            state.BodyKept = kind != BloodFXGibKind.Full;
            state.DiedAt = now;
            state.Owner = ownerClientId;
            state.Holding = false;

            deathId = NextDeathId();
            if (kind == BloodFXGibKind.Full)
                AddActive(deathId, suitId, now, lifetimeSeconds, BloodFXGibKind.Full);

            return true;
        }

        /// <summary>Outcomes kept for join snapshots (expired ones leave on the next collect).</summary>
        internal int ActiveCount => _activeCount;

        /// <summary>Slots the ledger has room for; iterate 0..SlotCapacity for per-slot checks.</summary>
        internal int SlotCapacity => _slots.Length;

        /// <summary>True when some slot holds a record or a held claim (the host tick has work).</summary>
        internal bool HasSlotWork
        {
            get
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    if (_slots[i].State != RecordState.None || _slots[i].Holding)
                        return true;
                }

                return false;
            }
        }

        /// <summary>
        /// The host observed <paramref name="slot"/> die, keeping its body when
        /// <paramref name="bodyKept"/>. A record already claimed less than
        /// <see cref="ClaimWindowSeconds"/> ago is the same death seen twice (the RPC's send and
        /// execute stages when the stage cannot be read), so it stays claimed: reopening it would
        /// let a duplicate claim produce a second outcome.
        /// </summary>
        internal void RecordDeath(int slot, int cause, ulong ownerClientId, double now, in BloodFXGibVec3 placeOfDeath, bool bodyKept)
        {
            if (!EnsureSlot(slot))
                return;

            ref SlotState state = ref _slots[slot];
            if (state.State == RecordState.Claimed && now - state.DiedAt <= ClaimWindowSeconds)
                return;

            state.State = RecordState.Pending;
            state.ClaimedKind = BloodFXGibKind.None;
            state.Cause = cause;
            state.BodyKept = bodyKept;
            state.DiedAt = now;
            state.Owner = ownerClientId;
            state.Place = placeOfDeath;
        }

        /// <summary>
        /// Evaluates a claim from <paramref name="sender"/>. <paramref name="claim"/> is world space;
        /// <paramref name="check"/> is the host's view of its slot right now.
        /// </summary>
        internal BloodFXGibClaimResult Submit(ulong sender, in BloodFXGibClaim claim, in BloodFXGibClaimCheck check)
        {
            if (!check.SenderOwnsSlot || !EnsureSlot(claim.Slot))
                return Verdict(BloodFXGibClaimVerdict.NotSlotOwner);

            ref SlotState state = ref _slots[claim.Slot];
            switch (state.State)
            {
                case RecordState.Pending:
                    return Evaluate(ref state, sender, claim, check);

                case RecordState.Claimed:
                    return Verdict(BloodFXGibClaimVerdict.AlreadyClaimed);

                default:
                    if (state.Holding)
                        return Verdict(BloodFXGibClaimVerdict.HoldOccupied);

                    state.Holding = true;
                    state.HoldSender = sender;
                    state.HoldClaim = claim;
                    state.HeldSince = check.Now;
                    return Verdict(BloodFXGibClaimVerdict.Held);
            }
        }

        /// <summary>The sender of the claim waiting on <paramref name="slot"/>, if one is.</summary>
        internal bool TryGetHeldSender(int slot, out ulong sender)
        {
            sender = 0;
            if (slot < 0 || slot >= _slots.Length || !_slots[slot].Holding)
                return false;

            sender = _slots[slot].HoldSender;
            return true;
        }

        /// <summary>The source key of the claim waiting on <paramref name="slot"/>, or "" when none is.</summary>
        internal string HeldSourceKey(int slot)
        {
            if (slot < 0 || slot >= _slots.Length || !_slots[slot].Holding)
                return string.Empty;

            return _slots[slot].HoldClaim.SourceKey;
        }

        /// <summary>
        /// Resolves the claim held on <paramref name="slot"/> against the record that just arrived.
        /// <paramref name="check"/> is the host's view of the slot for the held claim's sender. The
        /// hold is released whatever the verdict.
        /// </summary>
        internal BloodFXGibClaimResult ResolveHeld(int slot, in BloodFXGibClaimCheck check)
        {
            if (slot < 0 || slot >= _slots.Length || !_slots[slot].Holding)
                return Verdict(BloodFXGibClaimVerdict.NothingHeld);

            ref SlotState state = ref _slots[slot];
            state.Holding = false;
            BloodFXGibClaim claim = state.HoldClaim;
            ulong sender = state.HoldSender;

            if (check.Now - state.HeldSince > HoldSeconds)
                return Verdict(BloodFXGibClaimVerdict.HoldExpired);
            if (!check.SenderOwnsSlot)
                return Verdict(BloodFXGibClaimVerdict.NotSlotOwner);

            switch (state.State)
            {
                case RecordState.Pending:
                    return Evaluate(ref state, sender, claim, check);
                case RecordState.Claimed:
                    return Verdict(BloodFXGibClaimVerdict.AlreadyClaimed);
                default:
                    return Verdict(BloodFXGibClaimVerdict.NothingHeld);
            }
        }

        /// <summary>
        /// Releases holds older than <see cref="HoldSeconds"/>; appends their slots to
        /// <paramref name="expiredSlots"/> when given. Returns how many expired.
        /// </summary>
        internal int ExpireHeld(double now, List<int> expiredSlots)
        {
            int expired = 0;
            for (int slot = 0; slot < _slots.Length; slot++)
            {
                ref SlotState state = ref _slots[slot];
                if (!state.Holding || now - state.HeldSince <= HoldSeconds)
                    continue;

                state.Holding = false;
                expired++;
                expiredSlots?.Add(slot);
            }

            return expired;
        }

        /// <summary>Forgets pending records past the claim window (no claim can use them any more).</summary>
        internal void ExpireRecords(double now)
        {
            for (int slot = 0; slot < _slots.Length; slot++)
            {
                ref SlotState state = ref _slots[slot];
                if (state.State == RecordState.Pending && now - state.DiedAt > ClaimWindowSeconds)
                    state.State = RecordState.None;
            }
        }

        /// <summary>True when <paramref name="slot"/> has a pending or claimed record.</summary>
        internal bool HasRecord(int slot)
        {
            return slot >= 0 && slot < _slots.Length && _slots[slot].State != RecordState.None;
        }

        /// <summary>True only for a certified body-changing gib of this slot's current death.</summary>
        internal bool IsBodyGibbed(int slot)
        {
            if (slot < 0 || slot >= _slots.Length)
                return false;

            ref SlotState state = ref _slots[slot];
            return state.State == RecordState.Claimed
                && (state.ClaimedKind == BloodFXGibKind.Full
                    || state.ClaimedKind == BloodFXGibKind.Partial
                    || state.ClaimedKind == BloodFXGibKind.Split
                    || state.ClaimedKind == BloodFXGibKind.Tear);
        }

        /// <summary>
        /// True when <paramref name="slot"/>'s record is a death that kept its body and no claim
        /// has claimed (#1414 S2): every ordinary death leaves one, so it is no news.
        /// </summary>
        internal bool HasUnclaimedKeptBodyRecord(int slot)
        {
            return slot >= 0 && slot < _slots.Length && _slots[slot].State == RecordState.Pending && _slots[slot].BodyKept;
        }

        /// <summary>
        /// Forgets <paramref name="slot"/>'s record and held claim: the slot was revived, came
        /// alive again, disconnected or was handed to another client.
        /// </summary>
        internal void InvalidateSlot(int slot)
        {
            if (slot >= 0 && slot < _slots.Length)
                _slots[slot] = default;
        }

        /// <summary>
        /// Forgets every record owned by, and every claim held for, <paramref name="clientId"/>:
        /// that client left, so nothing it was owed or sent may be honoured.
        /// </summary>
        internal void InvalidateOwner(ulong clientId)
        {
            for (int slot = 0; slot < _slots.Length; slot++)
            {
                ref SlotState state = ref _slots[slot];
                if (state.State != RecordState.None && state.Owner == clientId)
                {
                    state.State = RecordState.None;
                    state.ClaimedKind = BloodFXGibKind.None;
                }
                if (state.Holding && state.HoldSender == clientId)
                    state.Holding = false;
            }
        }

        /// <summary>
        /// Round clear: forgets every record, held claim and active outcome. deathIds keep rising.
        /// </summary>
        internal void Clear()
        {
            Array.Clear(_slots, 0, _slots.Length);
            _activeCount = 0;
        }

        /// <summary>
        /// Appends one entry (no pieces yet) per active outcome whose pieces still have time left
        /// at <paramref name="now"/>, oldest first, and forgets the ones that expired. Only kinds
        /// whose <see cref="BloodFXGibKinds.Bit"/> is in <paramref name="kindMask"/> are appended
        /// (a joiner gets only the kinds it announced, #1414 S2); expiry covers every kind.
        /// </summary>
        internal void CollectLive(double now, BloodFXGibSnapshot into, byte kindMask = byte.MaxValue)
        {
            int kept = 0;
            for (int i = 0; i < _activeCount; i++)
            {
                ActiveOutcome active = _active[i];
                double remaining = active.Lifetime - (now - active.StartedAt);
                if (remaining <= 0.0)
                    continue;

                _active[kept++] = active;
                if ((BloodFXGibKinds.Bit(active.Kind) & kindMask) != 0)
                    into?.TryAdd(active.DeathId, active.SuitId, (float)remaining);
            }

            _activeCount = kept;
        }

        private BloodFXGibClaimResult Evaluate(
            ref SlotState state, ulong sender, in BloodFXGibClaim claim, in BloodFXGibClaimCheck check)
        {
            if (check.Now - state.DiedAt > ClaimWindowSeconds)
            {
                state.State = RecordState.None;
                return Verdict(BloodFXGibClaimVerdict.WindowExpired);
            }

            if (state.Owner != sender)
                return Verdict(BloodFXGibClaimVerdict.NotSlotOwner);

            if (!check.SlotIsDead)
            {
                state.State = RecordState.None;
                return Verdict(BloodFXGibClaimVerdict.SlotAlive);
            }

            // A mismatch leaves the record pending: it may still be the right claim's.
            if (state.Cause != claim.Cause)
                return Verdict(BloodFXGibClaimVerdict.CauseMismatch);

            if (!BodyMatches(claim.Kind, state.BodyKept))
                return Verdict(BloodFXGibClaimVerdict.BodyMismatch);

            state.State = RecordState.Claimed;
            state.ClaimedKind = claim.Kind;

            BloodFXGibVec3 position = BloodFXGibVec3.Distance(claim.Position, state.Place) > MaxClaimDriftMetres
                ? state.Place
                : claim.Position;
            uint deathId = NextDeathId();
            var outcome = new BloodFXGibOutcome(
                deathId,
                check.Seed,
                position,
                claim.Yaw,
                claim.Velocity.ClampMagnitude(BloodFXGibClaim.MaxBodySpeed),
                claim.SuitId,
                claim.InShip,
                check.LifetimeSeconds,
                (float)check.Now,
                check.SurvivorMax,
                check.ChunkMax,
                claim.Kind,
                claim.SourceKey);
            AddActive(deathId, claim.SuitId, check.Now, check.LifetimeSeconds, claim.Kind);
            return new BloodFXGibClaimResult(BloodFXGibClaimVerdict.Accepted, outcome, claim.Epoch != check.CurrentEpoch);
        }

        private uint NextDeathId()
        {
            _lastDeathId++;
            if (_lastDeathId == 0u)
                _lastDeathId = 1u;
            return _lastDeathId;
        }

        private void AddActive(uint deathId, int suitId, double now, float lifetime, BloodFXGibKind kind)
        {
            if (_activeCount == MaxActiveOutcomes)
            {
                Array.Copy(_active, 1, _active, 0, MaxActiveOutcomes - 1);
                _activeCount--;
            }

            _active[_activeCount++] = new ActiveOutcome
            {
                DeathId = deathId,
                SuitId = suitId,
                StartedAt = now,
                Lifetime = lifetime,
                Kind = kind
            };
        }

        private bool EnsureSlot(int slot)
        {
            if (slot < 0 || slot >= MaxSlots)
                return false;

            if (slot >= _slots.Length)
            {
                int size = _slots.Length;
                while (size <= slot)
                    size *= 2;
                Array.Resize(ref _slots, Math.Min(size, MaxSlots));
            }

            return true;
        }

        private static bool BodyMatches(BloodFXGibKind kind, bool bodyKept)
        {
            switch (BloodFXGibKinds.BodyRule(kind))
            {
                case BloodFXGibBodyRule.Removed:
                    return !bodyKept;
                case BloodFXGibBodyRule.Kept:
                    return bodyKept;
                default:
                    return true;
            }
        }

        private static BloodFXGibClaimResult Verdict(BloodFXGibClaimVerdict verdict)
        {
            return new BloodFXGibClaimResult(verdict, default, false);
        }
    }
}
