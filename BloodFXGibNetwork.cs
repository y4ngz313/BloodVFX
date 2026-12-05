using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Gib deaths over the BloodFX network core (#1301): the owner's claim, the host's validation
    /// and outcome broadcast, every peer's pieces, and the joiner's snapshot.
    ///
    /// <para><b>Authority.</b> Death stays owner-authoritative, as in vanilla: the dying owner's
    /// <c>KillPlayer</c> prefix resolves its death against the host's latest policy and its gib
    /// rules (<see cref="BloodFXGibResolver"/>, #1414: the killer's source rule when a killer
    /// tagged the death, otherwise the cause rules, each with a deterministic chance roll), lets
    /// the selected kind's handler edit the vanilla arguments (Full: spawnBody false, which
    /// travels through vanilla's own RPC arguments to every peer) and then claims the outcome.
    /// The host owns everything after that: it recomputes the kind under the policy of the
    /// claim's epoch, with the kinds the victim announced (#1414 S2), and refuses any other,
    /// accepts a claim once, only for a death it observed itself whose body fits the kind (Full:
    /// no body; Partial, Split, Tear: body kept; Spill: either), issues the deathId and the layout seed, and
    /// hands the outcome to the kind's handler, which broadcasts it to the capable clients.
    /// Clients only render; an outcome names no player, so it never changes player state.</para>
    ///
    /// <para><b>Mixed versions.</b> The owner removes a body only under a host policy that grants
    /// gibs and carries rules (Policy.v2), and a host on this build grants them only when it has
    /// the kit and every connected client announced protocol 1 with the Gib and GibRules
    /// capabilities. Under such a host, a vanilla peer, an older BloodVFX (no GibRules, #1414), a
    /// peer with BloodFX disabled or without the kit therefore keeps every body intact, as does a
    /// host without BloodVFX. A pre-#1414 (#1301) host does not know GibRules: it still grants
    /// gibs to this client (which announces protocol 1 and Gib), so its own and its old clients'
    /// gib deaths remove the body, and this client, which cannot decode GibOutcome.v1, sees the
    /// body vanish without pieces. This client's own deaths keep their body there (Policy.v1
    /// carries no rules). Only development builds meet that case: #1301 is unreleased and
    /// BloodVFX 1.0.0 sends no Hello. A joiner revokes the grant until its Hello; a death decided
    /// under the old grant is still honoured while its epoch is among the host's last issued
    /// policies, and the joiner receives its pieces in the join snapshot.</para>
    ///
    /// <para><b>Lifecycle.</b> <c>RoundCleared</c> (ship in orbit, revive, disconnect) returns
    /// every piece and clears the ledger, the dedupe, the pending killer tag, the once-per-round
    /// kind notice, the partial claim stash, the queued spills and the spill hooks' state.
    /// <c>SessionReset</c> clears the pending tag, the local death counter (a roll input), the
    /// partial claim stash, the queued spills and the spill hooks' state. <c>ClientLeft</c> and
    /// <c>OnPlayerDC</c> invalidate that client's or slot's records,
    /// a connect invalidates the slot it hands out, and the host tick drops records whose slot is
    /// alive again (a mod's individual revive).</para>
    /// </summary>
    internal static partial class BloodFXGibNetwork
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        // Trace already prefixes "[Y4NGZCompany.BloodFX] ".
        private const string TracePrefix = "Gib: ";

        // ButlerEnemyAI case 2 (ButlerEnemyAI.cs:297-303): the murder state, in which the butler's
        // owner reads targetPlayer.deadBody.bodyParts[5] with no null check once the target died.
        private const int ButlerMurderState = 2;

        private static readonly BloodFXGibLedger Ledger = new BloodFXGibLedger();
        private static readonly BloodFXGibDedupe Seen = new BloodFXGibDedupe();
        private static readonly BloodFXGibSnapshot OutgoingSnapshot = new BloodFXGibSnapshot();
        private static readonly BloodFXGibSnapshot IncomingSnapshot = new BloodFXGibSnapshot();
        private static readonly BloodFXWireWriter ClaimWriter = new BloodFXWireWriter(BloodFXGibClaim.MaxPayloadBytesWithKeyV3);
        private static readonly BloodFXWireWriter OutcomeWriter = new BloodFXWireWriter(BloodFXGibOutcome.MaxPayloadBytesWithKey);
        private static readonly BloodFXWireWriter SnapshotWriter = new BloodFXWireWriter(BloodFXGibSnapshot.MaxPayloadBytes);
        private static readonly List<int> ExpiredHolds = new List<int>(4);
        private static readonly System.Random Seeds = new System.Random();
        private static readonly bool[] RefusalLogged = new bool[Enum.GetValues(typeof(BloodFXGibClaimVerdict)).Length];

        private static bool _installed;
        private static bool _claimDropWarned;
        private static bool _outcomeDropWarned;
        private static bool _outcomeKindWarned;
        private static bool _snapshotDropWarned;

        // The local player's deaths this session: a roll input the claim carries, so the host
        // recomputes the same roll and a retried claim cannot re-roll.
        private static uint _deathCounter;

        private static double Now => Time.realtimeSinceStartupAsDouble;

        /// <summary>
        /// From the bootstrap, once, when BloodFX is enabled. Handlers, events, the Full kind and
        /// the tick go in first, so a patch failure still leaves this machine able to show other
        /// players' gib deaths; it then only keeps its own bodies intact. The killer source patches
        /// and the creature API follow (<see cref="BloodFXGibSources"/>).
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            BloodFXGibApi.BodyGibbedQuery = IsSlotBodyGibbed;
            BloodFXGibApi.CorpseImpactGibHandler = RequestCorpseImpactGibHost;
            if (_installed)
                return;

            _installed = true;
            BloodFXGibKindRegistry.Register(new BloodFXGibFullHandler());
            BloodFXGibPartialNetwork.Install(harmony);
            BloodFXGibImpactNetwork.Install(harmony);
            BloodFXGibKindRegistry.Register(SpillHandler);
            BloodFXNet.RegisterHandler(BloodFXWire.GibClaimName, OnClaimV2);
            BloodFXNet.RegisterHandler(BloodFXWire.GibClaimV3Name, OnClaimV3);
            BloodFXNet.RegisterHandler(BloodFXWire.GibOutcomeName, OnOutcome);
            BloodFXNet.RegisterHandler(BloodFXWire.GibSnapshotName, OnSnapshot);
            BloodFXNet.RegisterHandler(BloodFXWire.GibSpillName, OnSpill);
            BloodFXNet.RegisterHandler(BloodFXWire.GibCorpseName, OnCorpseDetonation);
            BloodFXNet.ClientReady += OnClientReady;
            BloodFXNet.ClientLeft += OnClientLeft;
            BloodFXNet.RoundCleared += OnRoundCleared;
            BloodFXNet.SessionReset += OnSessionReset;
            BloodFXRuntimeDriver.AddTick(Tick);

            try
            {
                harmony.PatchAll(typeof(BloodFXGibPatches));
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Gib death patches failed (" + e.GetType().Name + ": " + e.Message
                    + "); this player's own deaths keep their body, other players' gib deaths still show.");
            }

            BloodFXGibSources.Install(harmony);
            BloodFXGibSpillHooks.Install(harmony);
        }

        // ------------------------------------------------------------------ owner

        /// <summary>
        /// The owner's decision, from the KillPlayer prefix once vanilla's guard holds and the
        /// death either leaves a body or has a tagged source: BloodFX is enabled here with its gib
        /// kit, the host's latest policy and rules select a kind this machine can show
        /// (<see cref="BloodFXGibResolver.ResolveOwner"/>), and, for a kind that needs the body, no
        /// butler is waiting to read it. The velocity rules (#1571) judge the claim's own quantised
        /// velocity in the claim's frame (<see cref="BloodFXGibClaim.Motion"/>), the bits the host
        /// decodes. On true, <paramref name="handler"/> is the selected kind's and
        /// <paramref name="claim"/> carries the pose captured now, before vanilla hides the rig
        /// and moves the player out of the ship hierarchy; <paramref name="rollSeed"/>,
        /// <paramref name="partialLimbs"/> and <paramref name="limbAim"/> are the roll seed, the
        /// limbs (<see cref="BloodFXGibResolver.PartialLimbs"/>) and the Partial limb aim the
        /// decision used, which the host recomputes from the claim; <paramref name="crush"/> marks a
        /// head crush. A head crush this machine cannot show on its head-gone ragdoll
        /// (<see cref="BloodFXGibPartialVariants.TryCrushDeathAnimation"/>) stays vanilla with no claim.
        /// </summary>
        internal static bool TryBeginOwnerGib(
            PlayerControllerB player,
            Vector3 bodyVelocity,
            CauseOfDeath cause,
            bool spawnBody,
            int deathAnimation,
            in BloodFXGibPendingSource pending,
            out BloodFXGibClaim claim,
            out IBloodFXGibKindHandler handler,
            out uint rollSeed,
            out BloodFXGibLimbs partialLimbs,
            out BloodFXGibVec3 limbAim,
            out bool crush)
        {
            claim = default;
            handler = null;
            rollSeed = 0u;
            partialLimbs = BloodFXGibLimbs.None;
            limbAim = default;
            crush = false;
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.HasGibAssets)
                return false;

            ulong slot = player.playerClientId;
            if (slot > ushort.MaxValue)
                return false;

            int causeValue = (int)cause;
            BloodFXPolicy policy = BloodFXNet.Policy;
            uint counter = unchecked(++_deathCounter);
            uint seed = BloodFXGibRoll.Seed(policy.Epoch, (int)slot, counter, policy.Rules.RoundSalt);

            Transform body = player.thisPlayerBody != null ? player.thisPlayerBody : player.transform;
            Transform elevator = player.isInElevator ? ResolveElevator() : null;
            BloodFXGibClaim world = policy.Rules.HasVelocityRules
                ? new BloodFXGibClaim(
                    (int)slot, causeValue, policy.Epoch, ToGib(body.position), body.eulerAngles.y, ToGib(bodyVelocity),
                    player.currentSuitID, elevator != null, BloodFXGibKind.None, counter, string.Empty,
                    DeathFlagsFor(spawnBody, deathAnimation))
                : new BloodFXGibClaim(
                    (int)slot, causeValue, policy.Epoch, ToGib(body.position), body.eulerAngles.y, ToGib(bodyVelocity),
                    player.currentSuitID, elevator != null, BloodFXGibKind.None, counter, string.Empty);
            BloodFXGibClaim framed = elevator != null ? ToShipFrame(world, elevator) : world;
            BloodFXGibMotion motion = framed.Motion;

            BloodFXGibResolution resolution = BloodFXGibResolver.ResolveOwner(
                policy, pending.SourceKey, pending.RequestedKind, causeValue, spawnBody, motion, seed, BloodFXGibCauses.SupportedCauseMask);

            if (resolution.MissingKind != BloodFXGibKind.None && BloodFXGibKindNotice.ShouldLog(resolution.MissingKind))
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"The {BloodFXGibKinds.ConfigName(resolution.MissingKind)} outcome is not in this build; "
                    + $"{resolution.SourceKey} deaths follow the velocity and cause rules ('Burst Speed', "
                    + "'Limb Loss Speed', 'Deaths That Burst The Body', 'Limb Loss Deaths'). "
                    + "Further ones this round are logged only with Debug Logging.");
            }

            if (resolution.Kind == BloodFXGibKind.None)
            {
                LogVanilla(slot, causeValue, resolution);
                return false;
            }

            if (!BloodFXGibKindRegistry.TryGet(resolution.Kind, out IBloodFXGibKindHandler selected))
                return false;

            if (selected.RequiresBody && IsButlerWaitingForBody(player))
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Slot {slot} dies with a butler waiting to inspect the body (ButlerEnemyAI:303 needs it); "
                    + "keeping a normal body instead of a gib death.");
                return false;
            }

            BloodFXGibLimbs limbs = BloodFXGibResolver.PartialLimbs(resolution.Kind, resolution.SourceKey, policy, out bool crushes);
            if (crushes && !BloodFXGibPartialVariants.TryCrushDeathAnimation(deathAnimation, BloodFXGibPartialHandler.CurrentIndices, out _))
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Slot {slot}'s head crush has no head-gone ragdoll to show (deathAnimation {deathAnimation}); "
                    + "keeping a normal death.");
                return false;
            }

            BloodFXGibClaim decided = framed.WithDecision(resolution.Kind, resolution.SourceKey);
            if (!decided.IsEncodable)
                return false;

            claim = decided;
            handler = selected;
            rollSeed = seed;
            partialLimbs = limbs;
            limbAim = BloodFXGibResolver.PartialLimbAim(policy.Rules, motion);
            crush = crushes;
            return true;
        }

        /// <summary>From the KillPlayer postfix, once the death happened in that call.</summary>
        internal static void SendOwnerClaim(in BloodFXGibClaim claim)
        {
            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Gib death: slot {claim.Slot} ({Describe(claim.Cause, claim.SourceKey)}) took the "
                + $"{BloodFXGibKinds.ConfigName(claim.Kind)} outcome; claiming it from the host (policy epoch {claim.Epoch}).");

            claim.Write(ClaimWriter);
            if (!BloodFXNet.SendToServer(claim.WireName, ClaimWriter))
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + $"The gib claim for slot {claim.Slot} could not be sent; the death went ahead, but no outcome will show.");
            }
        }

        /// <summary>
        /// Why a death stays vanilla: Info once per kind per round when the cause path chose a
        /// kind this build cannot show (Partial), Debug Logging otherwise.
        /// </summary>
        private static void LogVanilla(ulong slot, int cause, in BloodFXGibResolution resolution)
        {
            if (resolution.Reason == BloodFXGibResolveReason.NoHandler && BloodFXGibKindNotice.ShouldLog(resolution.RuleKind))
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"The {BloodFXGibKinds.ConfigName(resolution.RuleKind)} outcome is not in this build; this "
                    + $"{Describe(cause, resolution.SourceKey)} death stays vanilla. Further ones this round are logged only "
                    + "with Debug Logging.");
                return;
            }

            BloodFXBootstrap.Trace(
                TracePrefix + $"Slot {slot} ({Describe(cause, resolution.SourceKey)}) dies without a gib: {resolution.Reason}"
                + (resolution.RuleKind != BloodFXGibKind.None ? $" (rule {BloodFXGibKinds.ConfigName(resolution.RuleKind)})." : "."));
        }

        private static bool IsButlerWaitingForBody(PlayerControllerB player)
        {
            RoundManager manager = RoundManager.Instance;
            if (manager == null || manager.SpawnedEnemies == null)
                return false;

            List<EnemyAI> enemies = manager.SpawnedEnemies;
            for (int i = 0; i < enemies.Count; i++)
            {
                if (enemies[i] is ButlerEnemyAI butler
                    && butler != null
                    && !butler.isEnemyDead
                    && butler.currentBehaviourStateIndex == ButlerMurderState
                    && butler.targetPlayer == player)
                {
                    return true;
                }
            }

            return false;
        }

        // ------------------------------------------------------------------ host

        private static bool IsSlotBodyGibbed(int slot)
        {
            if (!BloodFXNet.IsHost)
                return false;

            PlayerControllerB player = PlayerAt(slot);
            return player != null && player.isPlayerDead && Ledger.IsBodyGibbed(slot);
        }

        /// <summary>
        /// Host, from the KillPlayerClientRpc execute stage of every death: record it with whether
        /// it kept its body (#1414 S2: the partial kinds claim deaths that keep it), and resolve a
        /// claim that arrived first. Only a death without a body is traced; one with a body is the
        /// ordinary death and adds no line.
        /// </summary>
        internal static void OnHostObservedDeath(int slot, int causeOfDeath, bool bodyKept)
        {
            PlayerControllerB player = PlayerAt(slot);
            if (player == null)
                return;

            Ledger.RecordDeath(slot, causeOfDeath, player.actualClientId, Now, ToGib(player.placeOfDeath), bodyKept);
            if (!bodyKept)
                BloodFXBootstrap.Trace(TracePrefix + $"Host observed slot {slot} die without a body ({CauseName(causeOfDeath)}).");

            if (!Ledger.TryGetHeldSender(slot, out ulong sender))
                return;

            string sourceKey = Ledger.HeldSourceKey(slot);
            Report(Ledger.ResolveHeld(slot, CheckFor(sender, slot, player)), sender, slot, causeOfDeath, sourceKey);
        }

        /// <summary>Every peer, from the OnPlayerDC postfix: the slot's records are void.</summary>
        internal static void OnSlotDisconnected(int slot)
        {
            Ledger.InvalidateSlot(slot);
            BloodFXGibImpactNetwork.OnSlotGone(slot);
            OnCorpseSlotGone(slot);
        }

        /// <summary>Host, from the OnClientConnect postfix: the slot now belongs to someone else.</summary>
        internal static void OnSlotReassigned(int slot)
        {
            Ledger.InvalidateSlot(slot);
            BloodFXGibImpactNetwork.OnSlotGone(slot);
            OnCorpseSlotGone(slot);
        }

        /// <summary>
        /// Host: the deathId a corpse's first impact tear goes out under (#1571 Track B), from the
        /// same counter as the claimed deaths', so the two never collide.
        /// </summary>
        internal static uint IssueImpactDeathId()
        {
            return Ledger.IssueDeathId();
        }

        private static void OnClaimV2(ulong sender, ref BloodFXWireReader reader)
        {
            OnClaim(sender, ref reader, false);
        }

        private static void OnClaimV3(ulong sender, ref BloodFXWireReader reader)
        {
            OnClaim(sender, ref reader, true);
        }

        private static void OnClaim(ulong sender, ref BloodFXWireReader reader, bool v3)
        {
            if (!BloodFXNet.IsHost)
                return;

            BloodFXGibClaim wire;
            if (!(v3 ? BloodFXGibClaim.TryReadV3(ref reader, out wire) : BloodFXGibClaim.TryRead(ref reader, out wire)))
            {
                WarnDropOnce(ref _claimDropWarned, $"Dropped a malformed gib claim from client {sender}.");
                return;
            }

            PlayerControllerB player = PlayerAt(wire.Slot);
            if (player == null)
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Dropped a claim for unknown slot {wire.Slot} from client {sender}.");
                return;
            }

            // The host's rules under the claim's epoch, whatever the claimant was told: an older or
            // newer build must not gib a death this host would not (its vetted causes included).
            if (!BloodFXNet.TryGetIssuedPolicy(wire.Epoch, out BloodFXPolicy policyAtEpoch))
            {
                LogRefusal(BloodFXGibClaimVerdict.UnknownEpoch,
                    $"Refused a gib claim for slot {wire.Slot} ({Describe(wire.Cause, wire.SourceKey)}) from client {sender}: "
                    + $"{Explain(BloodFXGibClaimVerdict.UnknownEpoch)} (epoch {wire.Epoch}).");
                return;
            }

            BloodFXGibKind expected = BloodFXGibResolver.ExpectedKind(
                policyAtEpoch, wire, BloodFXGibCauses.SupportedCauseMask, BloodFXNet.VictimKindMask(sender), BloodFXNet.VictimFeatures(sender),
                out uint rollSeed);
            if (expected != wire.Kind)
            {
                LogRefusal(BloodFXGibClaimVerdict.KindMismatch,
                    $"Refused a gib claim for slot {wire.Slot} ({Describe(wire.Cause, wire.SourceKey)}) from client {sender}: "
                    + $"{Explain(BloodFXGibClaimVerdict.KindMismatch)} (claimed {BloodFXGibKinds.ConfigName(wire.Kind)}, "
                    + $"expected {BloodFXGibKinds.ConfigName(expected)}).");
                return;
            }

            BloodFXGibClaim claim = ToWorldFrame(wire);
            BloodFXGibClaimResult result = Ledger.Submit(sender, claim, CheckFor(sender, wire.Slot, player));

            // #1414 S2: the partial kinds' handlers plan the limbs from the victim's own roll and
            // the limbs it rolled under (a head crush: the head alone), once the claim is
            // certified; #1571: and from the limb aim the victim derived from the same quantised
            // velocity. Only a claim the ledger accepted or holds is noted (a refused one must not
            // replace a held claim's entry), and before Report, which certifies an accepted claim.
            if ((result.Verdict == BloodFXGibClaimVerdict.Accepted || result.Verdict == BloodFXGibClaimVerdict.Held)
                && (wire.Kind == BloodFXGibKind.Partial || wire.Kind == BloodFXGibKind.Split || wire.Kind == BloodFXGibKind.Tear))
            {
                BloodFXGibLimbs limbs = BloodFXGibResolver.PartialLimbs(wire.Kind, wire.SourceKey, policyAtEpoch, out bool crush);
                BloodFXGibPartialClaimStash.Note(
                    wire.Slot, wire.Kind, rollSeed, limbs, BloodFXGibResolver.PartialLimbAim(policyAtEpoch.Rules, wire.Motion), crush);
            }

            Report(result, sender, wire.Slot, wire.Cause, wire.SourceKey);
        }

        private static BloodFXGibClaimCheck CheckFor(ulong sender, int slot, PlayerControllerB player)
        {
            BloodFXPolicy policy = BloodFXNet.Policy;
            float lifetime = Mathf.Clamp(
                policy.GibPieceLifetimeSeconds, BloodFXGibOutcome.MinLifetimeSeconds, BloodFXGibOutcome.MaxLifetimeSeconds);

            // The host's piece counts at certification travel in the outcome, so every peer draws
            // the same layout whatever its own config says.
            return new BloodFXGibClaimCheck(
                BloodFXNet.SenderOwnsSlot(sender, slot),
                player.isPlayerDead,
                Now,
                NextSeed(),
                policy.Epoch,
                lifetime,
                BloodFXBootstrap.GibSurvivorPieces?.Value ?? BloodFXGibCounts.DefaultMaxSurvivors,
                BloodFXBootstrap.GibChunkPieces?.Value ?? BloodFXGibCounts.DefaultMaxChunks);
        }

        private static void Report(in BloodFXGibClaimResult result, ulong sender, int slot, int cause, string sourceKey)
        {
            switch (result.Verdict)
            {
                case BloodFXGibClaimVerdict.Accepted:
                    BloodFXBootstrap.Log?.LogInfo(
                        LogPrefix + $"Gib death #{result.Outcome.DeathId}: slot {slot} ({Describe(cause, result.Outcome.SourceKey)}, "
                        + $"{BloodFXGibKinds.ConfigName(result.Outcome.Kind)}) from client {sender} accepted"
                        + (result.StaleEpoch
                            ? "; it was decided under an older policy epoch and is honoured, because the death already went ahead on every machine."
                            : "."));
                    Certify(result.Outcome, slot);
                    return;

                case BloodFXGibClaimVerdict.Held:
                    BloodFXBootstrap.Trace(
                        TracePrefix + $"Claim for slot {slot} from client {sender} waits up to {BloodFXGibLedger.HoldSeconds:0.#}s for its death.");
                    return;

                default:
                    LogRefusal(
                        result.Verdict,
                        $"Refused a gib claim for slot {slot} ({Describe(cause, sourceKey)}) from client {sender}: {Explain(result.Verdict)}.");
                    return;
            }
        }

        /// <summary>The certified outcome goes to its kind's handler, which shows it here and broadcasts it.</summary>
        private static void Certify(in BloodFXGibOutcome outcome, int slot)
        {
            if (BloodFXGibKindRegistry.TryGet(outcome.Kind, out IBloodFXGibKindHandler handler))
            {
                handler.OnHostCertified(slot, outcome);
                return;
            }

            BloodFXBootstrap.Log?.LogWarning(
                LogPrefix + $"Gib death #{outcome.DeathId} was certified as {BloodFXGibKinds.ConfigName(outcome.Kind)}, which this "
                + "build has no handler for; nothing is shown.");
        }

        /// <summary>
        /// Host, from a kind handler's <see cref="IBloodFXGibKindHandler.OnHostCertified"/>: marks
        /// the death shown here and sends the outcome (ship-relative when in the ship) to every
        /// client that announced the gib kit and the v2 gib messages.
        /// </summary>
        internal static void BroadcastOutcome(in BloodFXGibOutcome outcome)
        {
            Seen.TryAdd(outcome.DeathId);

            BloodFXGibOutcome wire = ToShipFrame(outcome);
            wire.Write(OutcomeWriter);
            BloodFXNet.SendToClients(
                BloodFXWire.GibOutcomeName, OutcomeWriter, BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules);
        }

        private static void OnClientReady(ulong clientId, BloodFXCapabilities capabilities)
        {
            if ((capabilities & BloodFXCapabilities.Gib) == 0 || !BloodFXNet.IsHost)
                return;

            SendCorpseReplaysTo(clientId, capabilities);

            // #1414 S2: only the kinds the joiner announced. A kit without GibRules is an older
            // build that still reads GibSnapshot.v1 and only knows Full, so it keeps Full.
            byte kinds = BloodFXKindCapabilities.KindMaskOf(capabilities);
            if (kinds == 0)
                kinds = BloodFXGibKinds.Bit(BloodFXGibKind.Full);

            OutgoingSnapshot.Clear();
            Ledger.CollectLive(Now, OutgoingSnapshot, kinds);
            BloodFXGibPieces.CapturePoses(OutgoingSnapshot);
            OutgoingSnapshot.RemoveEmpty();
            if (OutgoingSnapshot.Count == 0)
                return;

            OutgoingSnapshot.Write(SnapshotWriter);
            if (BloodFXNet.SendToClient(clientId, BloodFXWire.GibSnapshotName, SnapshotWriter))
            {
                BloodFXBootstrap.Trace(
                    TracePrefix + $"Sent client {clientId} {OutgoingSnapshot.Count} gib death(s) in progress ({SnapshotWriter.Length} bytes).");
            }
        }

        private static void OnClientLeft(ulong clientId)
        {
            Ledger.InvalidateOwner(clientId);
        }

        // ------------------------------------------------------------------ clients

        private static void OnOutcome(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXGibOutcome.TryRead(ref reader, out BloodFXGibOutcome wire))
            {
                WarnDropOnce(ref _outcomeDropWarned, "Dropped a malformed gib outcome from the host.");
                return;
            }

            if (!Seen.TryAdd(wire.DeathId))
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Gib death #{wire.DeathId} already shown; duplicate ignored.");
                return;
            }

            if (!BloodFXGibKindRegistry.TryGet(wire.Kind, out IBloodFXGibKindHandler handler))
            {
                WarnDropOnce(
                    ref _outcomeKindWarned,
                    $"Dropped gib death #{wire.DeathId}: its {BloodFXGibKinds.ConfigName(wire.Kind)} outcome is not in this build.");
                return;
            }

            handler.ShowOutcome(ToWorldFrame(wire));
        }

        private static void OnSnapshot(ulong sender, ref BloodFXWireReader reader)
        {
            if (!IncomingSnapshot.TryRead(ref reader))
            {
                WarnDropOnce(ref _snapshotDropWarned, "Dropped a malformed gib snapshot from the host.");
                return;
            }

            int deaths = 0;
            int pieces = 0;
            for (int i = 0; i < IncomingSnapshot.Count; i++)
            {
                BloodFXGibSnapshot.Entry entry = IncomingSnapshot[i];
                if (!Seen.TryAdd(entry.DeathId))
                    continue;

                deaths++;
                pieces += BloodFXGibPieces.SpawnAtRest(entry);
            }

            BloodFXBootstrap.Trace(TracePrefix + $"Join snapshot: {deaths} gib death(s) in progress, {pieces} piece(s) placed.");
        }

        // ------------------------------------------------------------------ lifecycle

        private static void OnRoundCleared()
        {
            BloodFXGibPieces.ReturnAll();
            Ledger.Clear();
            Seen.Clear();
            BloodFXGibPending.Clear();
            BloodFXGibKindNotice.Reset();
            SpillHandler.Clear();
            BloodFXGibSpillHooks.Clear();
            BloodFXGibPartialClaimStash.Clear();
            ClearCorpseDetonations();
        }

        private static void OnSessionReset()
        {
            BloodFXGibPending.Clear();
            _deathCounter = 0u;
            SpillHandler.Clear();
            BloodFXGibSpillHooks.Clear();
            BloodFXGibPartialClaimStash.Clear();
            ClearCorpseDetonations();
        }

        private static void Tick()
        {
            BloodFXGibPieces.Tick();
            TickCorpseDetonations();

            if (SpillHandler.PendingCount > 0 && BloodFXNet.IsHost)
                SpillHandler.Tick(Now);

            if (!Ledger.HasSlotWork || !BloodFXNet.IsHost)
                return;

            double now = Now;
            ExpiredHolds.Clear();
            if (Ledger.ExpireHeld(now, ExpiredHolds) > 0)
            {
                for (int i = 0; i < ExpiredHolds.Count; i++)
                {
                    BloodFXBootstrap.Log?.LogInfo(
                        LogPrefix + $"A gib claim for slot {ExpiredHolds[i]} saw no matching death on the host within "
                        + $"{BloodFXGibLedger.HoldSeconds:0.#}s; no pieces shown.");
                }
            }

            Ledger.ExpireRecords(now);

            // Revives by other mods do not go through ReviveDeadPlayers: a slot alive again voids
            // its record, so a later death of that slot starts clean.
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null)
                return;

            PlayerControllerB[] players = round.allPlayerScripts;
            int slots = Math.Min(players.Length, Ledger.SlotCapacity);
            for (int slot = 0; slot < slots; slot++)
            {
                PlayerControllerB player = players[slot];
                if (Ledger.HasRecord(slot) && player != null && !player.isPlayerDead)
                {
                    // An ordinary death that kept its body (#1414 S2) is voided as quietly as it was recorded.
                    bool ordinary = Ledger.HasUnclaimedKeptBodyRecord(slot);
                    Ledger.InvalidateSlot(slot);
                    if (!ordinary)
                        BloodFXBootstrap.Trace(TracePrefix + $"Slot {slot} is alive again; its gib record is void.");
                }
            }
        }

        // ------------------------------------------------------------------ frames

        private static BloodFXGibClaim ToShipFrame(in BloodFXGibClaim world, Transform elevator)
        {
            WorldToShip(elevator, world.Position, world.Yaw, world.Velocity, out BloodFXGibVec3 position, out float yaw, out BloodFXGibVec3 velocity);
            return world.WithPose(position, yaw, velocity, true);
        }

        private static BloodFXGibClaim ToWorldFrame(in BloodFXGibClaim wire)
        {
            if (!wire.InShip)
                return wire;

            Transform elevator = ResolveElevator();
            if (elevator == null)
                return wire.WithPose(wire.Position, wire.Yaw, wire.Velocity, false);

            ShipToWorld(elevator, wire.Position, wire.Yaw, wire.Velocity, out BloodFXGibVec3 position, out float yaw, out BloodFXGibVec3 velocity);
            return wire.WithPose(position, yaw, velocity, true);
        }

        private static BloodFXGibOutcome ToShipFrame(in BloodFXGibOutcome world)
        {
            if (!world.InShip)
                return world;

            Transform elevator = ResolveElevator();
            if (elevator == null)
                return world.WithPose(world.Position, world.Yaw, world.Velocity, false);

            WorldToShip(elevator, world.Position, world.Yaw, world.Velocity, out BloodFXGibVec3 position, out float yaw, out BloodFXGibVec3 velocity);
            return world.WithPose(position, yaw, velocity, true);
        }

        private static BloodFXGibOutcome ToWorldFrame(in BloodFXGibOutcome wire)
        {
            if (!wire.InShip)
                return wire;

            Transform elevator = ResolveElevator();
            if (elevator == null)
                return wire.WithPose(wire.Position, wire.Yaw, wire.Velocity, false);

            ShipToWorld(elevator, wire.Position, wire.Yaw, wire.Velocity, out BloodFXGibVec3 position, out float yaw, out BloodFXGibVec3 velocity);
            return wire.WithPose(position, yaw, velocity, true);
        }

        private static void WorldToShip(
            Transform elevator,
            in BloodFXGibVec3 position,
            float yaw,
            in BloodFXGibVec3 velocity,
            out BloodFXGibVec3 localPosition,
            out float localYaw,
            out BloodFXGibVec3 localVelocity)
        {
            localPosition = ToGib(elevator.InverseTransformPoint(ToVector(position)));
            localYaw = yaw - elevator.eulerAngles.y;
            localVelocity = ToGib(elevator.InverseTransformDirection(ToVector(velocity)));
        }

        private static void ShipToWorld(
            Transform elevator,
            in BloodFXGibVec3 localPosition,
            float localYaw,
            in BloodFXGibVec3 localVelocity,
            out BloodFXGibVec3 position,
            out float yaw,
            out BloodFXGibVec3 velocity)
        {
            position = ToGib(elevator.TransformPoint(ToVector(localPosition)));
            yaw = localYaw + elevator.eulerAngles.y;
            velocity = ToGib(elevator.TransformDirection(ToVector(localVelocity)));
        }

        // ------------------------------------------------------------------ helpers

        private static PlayerControllerB PlayerAt(int slot)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null || slot < 0 || slot >= round.allPlayerScripts.Length)
                return null;

            return round.allPlayerScripts[slot];
        }

        private static Transform ResolveElevator()
        {
            StartOfRound round = StartOfRound.Instance;
            return round != null ? round.elevatorTransform : null;
        }

        // What KillPlayer was told beyond the cause (#1571): whether the death keeps its body, and
        // whether it draws the sliced ragdoll, resolved by prefab name like the Partial variants
        // (vanilla's index 7, the Barber's), so a Partial-speed death splits instead.
        private static BloodFXGibDeathFlags DeathFlagsFor(bool spawnBody, int deathAnimation)
        {
            if (!spawnBody)
                return BloodFXGibDeathFlags.None;

            BloodFXGibRagdollIndices indices = BloodFXGibPartialHandler.CurrentIndices;
            return indices.Sliced >= 0 && deathAnimation == indices.Sliced
                ? BloodFXGibDeathFlags.BodyKept | BloodFXGibDeathFlags.Sliced
                : BloodFXGibDeathFlags.BodyKept;
        }

        private static uint NextSeed()
        {
            return unchecked(((uint)Seeds.Next() << 1) ^ (uint)Seeds.Next());
        }

        private static string CauseName(int cause)
        {
            return Enum.IsDefined(typeof(CauseOfDeath), cause) ? ((CauseOfDeath)cause).ToString() : cause.ToString();
        }

        /// <summary>"Blast", or "Mauling, source Jester" for a death with a source.</summary>
        private static string Describe(int cause, string sourceKey)
        {
            return string.IsNullOrEmpty(sourceKey) ? CauseName(cause) : CauseName(cause) + ", source " + sourceKey;
        }

        private static string Explain(BloodFXGibClaimVerdict verdict)
        {
            switch (verdict)
            {
                case BloodFXGibClaimVerdict.NotSlotOwner:
                    return "that client does not control the slot, or did not when it died";
                case BloodFXGibClaimVerdict.AlreadyClaimed:
                    return "that death already has its pieces";
                case BloodFXGibClaimVerdict.HoldOccupied:
                    return "another claim for the slot is already waiting for its death";
                case BloodFXGibClaimVerdict.HoldExpired:
                    return $"it waited more than {BloodFXGibLedger.HoldSeconds:0.#}s for its death";
                case BloodFXGibClaimVerdict.WindowExpired:
                    return $"the death is more than {BloodFXGibLedger.ClaimWindowSeconds:0.#}s old";
                case BloodFXGibClaimVerdict.SlotAlive:
                    return "the slot is alive again";
                case BloodFXGibClaimVerdict.CauseMismatch:
                    return "the host saw that slot die of another cause";
                case BloodFXGibClaimVerdict.UnknownEpoch:
                    return $"its policy epoch is not one of the host's last {BloodFXPolicyAuthority.IssuedHistory} policies";
                case BloodFXGibClaimVerdict.KindMismatch:
                    return "under that epoch's rules the host gives that death another outcome";
                case BloodFXGibClaimVerdict.BodyMismatch:
                    return "the host saw that death keep its body where that outcome needs it gone, or the other way round";
                default:
                    return "nothing was waiting for it";
            }
        }

        /// <summary>The first refusal of each kind is logged; repeats only with Debug Logging.</summary>
        private static void LogRefusal(BloodFXGibClaimVerdict verdict, string message)
        {
            int index = (int)verdict;
            if (index >= 0 && index < RefusalLogged.Length && !RefusalLogged[index])
            {
                RefusalLogged[index] = true;
                BloodFXBootstrap.Log?.LogInfo(LogPrefix + message + " Further refusals of this kind are logged only with Debug Logging.");
                return;
            }

            BloodFXBootstrap.Trace(TracePrefix + message);
        }

        private static void WarnDropOnce(ref bool warned, string message)
        {
            if (warned)
            {
                BloodFXBootstrap.Trace(TracePrefix + message);
                return;
            }

            warned = true;
            BloodFXBootstrap.Log?.LogWarning(LogPrefix + message + " Further drops are logged only with Debug Logging.");
        }

        private static BloodFXGibVec3 ToGib(Vector3 value)
        {
            return new BloodFXGibVec3(value.x, value.y, value.z);
        }

        private static Vector3 ToVector(in BloodFXGibVec3 value)
        {
            return new Vector3(value.X, value.Y, value.Z);
        }
    }
}
