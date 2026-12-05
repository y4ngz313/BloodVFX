using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Impact tears (#1571 Track B): a limb that hits something hard while the corpse is fresh
    /// tears off, whatever killed the player. The host decides, every peer shows it.
    ///
    /// <para><b>Authority.</b> Only the host listens: at <c>DeadBodyInfo.Start</c> it adds a
    /// <see cref="BloodFXGibImpactSentinel"/> to every limb part of the corpse when its issued
    /// policy carries impact tear rules that are on (Policy.v4; the decision turns them off unless
    /// every connected client announced <see cref="BloodFXFeatures.GibImpactTear"/>). Each
    /// contact goes through <see cref="BloodFXGibImpactDecision"/>; a tear is recorded in the
    /// host's <see cref="BloodFXGibImpactLedger"/> (one per limb per corpse, at most the rules'
    /// max limbs) and goes out on <c>GibTear.v1</c> to every capable client. Every peer, the host
    /// included, queues it until its own copy of the slot's corpse is ready and hides the limb
    /// through <see cref="BloodFXGibPartialBody.ApplyImpactTear"/>, launching the piece with the
    /// message's velocity. Nothing here changes player state or any networked object.</para>
    ///
    /// <para><b>Late join.</b> The ledger's torn limbs ride the GibPartial.v1 replays a joiner
    /// gets (<see cref="MergeForJoin"/>), so it hides them with no piece and no blood.</para>
    ///
    /// <para><b>Lifecycle.</b> A corpse is disarmed when its window ends, it lost max limbs, it is
    /// pinned or held, it despawns, its slot is alive again or leaves, the rules turn off, or the
    /// round clears. Round clear and session reset also drop the ledger and the queue; a slot that
    /// is alive again, disconnects or is handed to a joiner drops its ledger entry. A queued tear
    /// tears only this peer's corpse of the death it arrived for (<see cref="BloodFXGibTearQueue"/>):
    /// it is void once the slot holds another corpse or is alive again, and a slot that leaves or
    /// goes to a joiner drops its queued tears.</para>
    /// </summary>
    internal static class BloodFXGibImpactNetwork
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        // Trace already prefixes "[Y4NGZCompany.BloodFX] ".
        private const string TracePrefix = "GibTear: ";

        // Vanilla's pin limb (MouthDogAI.cs:845, RagdollGrabbableObject.cs:157-159), never torn by an impact.
        private const int PinBodyPart = 5;

        // bodyParts indices past this have no bit in a chain mask.
        private const int MaxMaskedParts = 31;

        private const uint SeedSalt = 0x5BD1E995u;

        private static readonly BloodFXGibImpactLedger Ledger = new BloodFXGibImpactLedger();
        private static readonly BloodFXGibTearQueue Queue = new BloodFXGibTearQueue();
        private static readonly BloodFXWireWriter Writer = new BloodFXWireWriter(BloodFXWire.GibTear.MaxPayloadBytes);
        private static readonly List<BloodFXGibImpactCorpse> Armed = new List<BloodFXGibImpactCorpse>(4);
        private static readonly List<BloodFXGibTear> Ready = new List<BloodFXGibTear>(4);
        private static readonly List<BloodFXGibTear> Expired = new List<BloodFXGibTear>(4);
        private static readonly List<BloodFXGibTear> Voided = new List<BloodFXGibTear>(4);
        private static readonly List<string> NamesUpward = new List<string>(8);
        private static readonly HashSet<int> DisarmedBodies = new HashSet<int>();
        private static readonly Func<int, BloodFXGibTearSlotView> SlotView = ViewOf;

        private static bool _installed;
        private static bool _dropWarned;

        // Window time is game time: the corpse's physics runs on it.
        private static double Now => Time.timeAsDouble;

        // Queue waits are real time, like the partial gib queue's.
        private static double RealNow => Time.realtimeSinceStartupAsDouble;

        /// <summary>
        /// From <see cref="BloodFXGibNetwork.Install"/>, after the partial kinds: the GibTear handler
        /// registers before the first Hello reads <see cref="BloodFXNet.LocalFeatures"/>, so a
        /// machine whose patch failed still shows the host's tears; it only never arms its own corpses.
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            BloodFXNet.RegisterHandler(BloodFXWire.GibTearName, OnMessage);
            BloodFXNet.RoundCleared += Clear;
            BloodFXNet.SessionReset += Clear;
            BloodFXRuntimeDriver.AddTick(Tick);

            try
            {
                harmony.PatchAll(typeof(BloodFXGibImpactPatches));
            }
            catch (Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    LogPrefix + "Impact tear patch failed (" + e.GetType().Name + ": " + e.Message
                    + "); as host this machine never tears limbs on impact, other hosts' tears still show.");
            }
        }

        // ------------------------------------------------------------------ host

        /// <summary>
        /// Host, from the <c>DeadBodyInfo.Start</c> postfix: arms the corpse when the issued policy's
        /// impact tear rules are on. A head variant's missing head gets no sentinel.
        /// </summary>
        internal static void OnCorpseStarted(DeadBodyInfo body)
        {
            if (body == null
                || !BloodFXNet.IsHost
                || body.deactivated
                || !body.gameObject.activeInHierarchy
                || DisarmedBodies.Contains(body.GetInstanceID()))
            {
                return;
            }

            BloodFXPolicy policy = BloodFXNet.Policy;
            if (!policy.GibAllowed || !policy.HasImpactRules || !policy.Impact.IsOn)
                return;

            int slot = body.playerObjectId;
            PlayerControllerB player = PlayerAt(slot);
            Rigidbody[] parts = body.bodyParts;
            if (player == null || body.playerScript == null || parts == null)
                return;

            BloodFXGibRagdollVariant variant = BloodFXGibPartialVariants.Classify(body.gameObject.name);
            bool headMissing = variant == BloodFXGibRagdollVariant.HeadGone || variant == BloodFXGibRagdollVariant.HeadBurst;
            int count = Math.Min(parts.Length, MaxMaskedParts);
            var limbs = new BloodFXGibPartialLimb[count];
            for (int i = 0; i < count; i++)
            {
                if (i == PinBodyPart || parts[i] == null)
                    continue;

                BloodFXGibPartialLimb limb = LimbOfPart(parts[i].transform, body.transform);
                if (limb == BloodFXGibPartialLimb.None || (headMissing && limb == BloodFXGibPartialLimb.Head))
                    continue;

                limbs[i] = limb;
            }

            var corpse = new BloodFXGibImpactCorpse(body, slot, Now);
            for (int i = 0; i < count; i++)
            {
                BloodFXGibPartialLimb limb = limbs[i];
                if (limb == BloodFXGibPartialLimb.None)
                    continue;

                int chainMask = ChainMaskOf(limbs, limb);
                BloodFXGibImpactSentinel sentinel = parts[i].gameObject.AddComponent<BloodFXGibImpactSentinel>();
                sentinel.Init(corpse, parts[i], limb, chainMask);
                corpse.Sentinels.Add(sentinel);
            }

            if (corpse.Sentinels.Count == 0)
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Slot {slot}'s corpse '{body.gameObject.name}' has no limb part to arm.");
                return;
            }

            corpse.Armed = true;
            Armed.Add(corpse);
            BloodFXBootstrap.Trace(
                TracePrefix + $"Armed slot {slot}'s corpse '{body.gameObject.name}' ({corpse.Sentinels.Count} part(s)), "
                + $"impact tears {policy.Impact.Describe()}.");
        }

        /// <summary>
        /// Host, from a sentinel's <c>OnCollisionEnter</c>: decides the contact and, on a tear,
        /// records, sends and shows it. Allocation-free unless a limb tears.
        /// </summary>
        internal static void OnHostContact(BloodFXGibImpactSentinel sentinel, Collision collision)
        {
            BloodFXGibImpactCorpse corpse = sentinel.Corpse;
            DeadBodyInfo body = corpse.Body;
            if (body == null || sentinel.Part == null || !BloodFXNet.IsHost)
                return;

            BloodFXPolicy policy = BloodFXNet.Policy;
            BloodFXGibImpactRules rules = policy.GibAllowed && policy.HasImpactRules ? policy.Impact : BloodFXGibImpactRules.Off;

            Collider other = collision.collider;
            bool otherIgnored = other != null
                                && (other.gameObject.layer == BloodFXGibPieces.GibLayer || other.transform.IsChildOf(corpse.Root));
            bool held = IsPinnedOrHeld(body);
            int attached = IndexOfPart(body.bodyParts, body.attachedLimb);
            bool chainHoldsPin = attached >= 0 && attached < MaxMaskedParts && (sentinel.ChainMask & (1 << attached)) != 0;

            BloodFXGibVec3 normal = default;
            Vector3 point = sentinel.Part.position;
            if (collision.contactCount > 0)
            {
                ContactPoint contactPoint = collision.GetContact(0);
                normal = ToGib(contactPoint.normal);
                point = contactPoint.point;
            }

            BloodFXGibPartialLimb torn = BloodFXGibPartialBody.TornLimbsOf(body) | Ledger.TornLimbs(corpse.Slot, corpse.BodyId);
            var contact = new BloodFXGibImpactContact(
                sentinel.Limb,
                (float)(Now - corpse.SpawnedAt),
                torn,
                Ledger.TearCount(corpse.Slot, corpse.BodyId),
                held,
                chainHoldsPin,
                sentinel.Part.isKinematic,
                otherIgnored,
                ToGib(collision.relativeVelocity),
                normal);

            BloodFXGibImpactVerdict verdict = BloodFXGibImpactDecision.Decide(rules, contact);
            if (verdict != BloodFXGibImpactVerdict.Tear)
                return;

            Tear(corpse, sentinel, rules, policy, contact, point);
        }

        private static void Tear(
            BloodFXGibImpactCorpse corpse,
            BloodFXGibImpactSentinel sentinel,
            in BloodFXGibImpactRules rules,
            in BloodFXPolicy policy,
            in BloodFXGibImpactContact contact,
            Vector3 point)
        {
            uint deathId = Ledger.DeathIdOf(corpse.Slot, corpse.BodyId);
            if (deathId == 0u)
                deathId = BloodFXGibNetwork.IssueImpactDeathId();

            if (!Ledger.TryTear(corpse.Slot, corpse.BodyId, deathId, sentinel.Limb, rules.MaxLimbs, out byte sequence))
                return;

            PlayerControllerB player = PlayerAt(corpse.Slot);
            var tear = new BloodFXGibTear(
                deathId,
                corpse.Slot,
                sentinel.Limb,
                sequence,
                BloodFXGibRoll.Mix(deathId ^ unchecked((uint)sentinel.Limb * SeedSalt) ^ sequence),
                ToGib(point),
                BloodFXGibClaim.QuantizeVelocity(ToGib(sentinel.Part.velocity)),
                player != null ? player.currentSuitID : 0,
                policy.GibPieceLifetimeSeconds);

            tear.Write(Writer);
            bool sent = BloodFXNet.SendToClients(
                BloodFXWire.GibTearName, Writer, BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules, BloodFXFeatures.GibImpactTear);
            BloodFXBootstrap.Trace(
                TracePrefix + $"Slot {corpse.Slot}'s {tear.Limb} tore on impact "
                + $"({BloodFXGibImpactDecision.NormalSpeed(contact.RelativeVelocity, contact.Normal):0.#} m/s along the hit, "
                + $"{contact.SecondsSinceSpawn:0.##}s after spawn): death #{deathId}, tear {sequence}/{rules.MaxLimbs}, "
                + (sent ? "sent to the capable clients." : "shown on the host only."));
            Enqueue(tear, new BloodFXGibTearSlotView(true, corpse.BodyId, true));

            if (sequence >= rules.MaxLimbs)
                Disarm(corpse, "it lost its max limbs");
        }

        /// <summary>
        /// Host, from the partial gib join replay: folds the torn limbs into the replays
        /// <paramref name="clientId"/> gets (<see cref="BloodFXGibImpactLedger.MergeForJoin"/>).
        /// </summary>
        internal static void MergeForJoin(List<BloodFXGibPartialMessage> replays, byte peerKindMask, ulong clientId)
        {
            if (Ledger.Count == 0)
                return;

            bool readsMerged = (BloodFXNet.FeaturesOf(clientId) & BloodFXFeatures.GibImpactTear) != 0;
            Ledger.MergeForJoin(replays, peerKindMask, readsMerged);
        }

        /// <summary>Host: true while some corpse has impact-torn limbs a joiner must hide.</summary>
        internal static bool HasTornLimbs => Ledger.Count > 0;

        /// <summary>
        /// Host: the intact, unpinned limbs on <paramref name="body"/> that <paramref name="allowedByPolicy"/>
        /// allows and that have not yet torn off (nor hit the hard <see cref="BloodFXGibImpactRules.MaxLimbCount"/>
        /// cap). Used by post-death <c>Creature.ThrowImpact</c> Partial tears so a picked limb always tears cleanly.
        /// </summary>
        internal static BloodFXGibPartialLimb TearableLimbsOf(int slot, DeadBodyInfo body, BloodFXGibLimbs allowedByPolicy)
        {
            if (body == null || body.deactivated || body.bodyParts == null)
                return BloodFXGibPartialLimb.None;

            int bodyId = body.GetInstanceID();
            if (Ledger.TearCount(slot, bodyId) >= BloodFXGibImpactRules.MaxLimbCount)
                return BloodFXGibPartialLimb.None;

            BloodFXGibPartialLimb allowed = BloodFXGibPartialLimbs.Expand(allowedByPolicy);
            BloodFXGibPartialLimb torn = BloodFXGibPartialBody.TornLimbsOf(body) | Ledger.TornLimbs(slot, bodyId);
            BloodFXGibPartialLimb remaining = allowed & ~torn;
            if (remaining == BloodFXGibPartialLimb.None)
                return BloodFXGibPartialLimb.None;

            BloodFXGibRagdollVariant variant = BloodFXGibPartialVariants.Classify(body.gameObject.name);
            if (variant == BloodFXGibRagdollVariant.HeadGone || variant == BloodFXGibRagdollVariant.HeadBurst)
                remaining &= ~BloodFXGibPartialLimb.Head;
            if (remaining == BloodFXGibPartialLimb.None)
                return BloodFXGibPartialLimb.None;

            Rigidbody[] parts = body.bodyParts;
            int attached = IndexOfPart(parts, body.attachedLimb);
            int count = Math.Min(parts.Length, MaxMaskedParts);
            BloodFXGibPartialLimb present = BloodFXGibPartialLimb.None;
            BloodFXGibPartialLimb pinned = BloodFXGibPartialLimb.None;
            for (int i = 0; i < count; i++)
            {
                if (parts[i] == null)
                    continue;

                BloodFXGibPartialLimb limb = LimbOfPart(parts[i].transform, body.transform);
                if (limb == BloodFXGibPartialLimb.None)
                    continue;

                if (i == PinBodyPart || i == attached)
                    pinned |= limb;
                else
                    present |= limb;
            }

            return remaining & present & ~pinned;
        }

        /// <summary>Host: true when <paramref name="limb"/> can be recorded in the impact ledger for <paramref name="body"/>.</summary>
        internal static bool CanTearCorpse(int slot, DeadBodyInfo body, BloodFXGibPartialLimb limb)
        {
            if (body == null || !BloodFXGibPartialLimbs.IsSingle(limb))
                return false;

            int bodyId = body.GetInstanceID();
            return Ledger.TearCount(slot, bodyId) < BloodFXGibImpactRules.MaxLimbCount
                && ((Ledger.TornLimbs(slot, bodyId) | BloodFXGibPartialBody.TornLimbsOf(body)) & limb) == 0;
        }

        /// <summary>
        /// Host: triggers one synced limb tear over <c>GibTear.v1</c> for a post-death throw impact,
        /// reusing the corpse's existing impact deathId if one already exists and disarming passive
        /// impact sentinels for <paramref name="slot"/> so they cannot double-tear on the same impact.
        /// </summary>
        internal static bool TryPublishCorpseImpactTear(
            int slot,
            DeadBodyInfo body,
            uint fallbackDeathId,
            BloodFXGibPartialLimb limb,
            in BloodFXGibVec3 impactPoint,
            in BloodFXGibVec3 launchVelocity,
            int suitId,
            float lifetimeSeconds,
            out uint usedDeathId)
        {
            usedDeathId = 0u;
            if (body == null || !BloodFXNet.IsHost || !BloodFXGibPartialLimbs.IsSingle(limb) || fallbackDeathId == 0u)
                return false;

            int bodyId = body.GetInstanceID();
            uint deathId = Ledger.DeathIdOf(slot, bodyId);
            if (deathId == 0u)
                deathId = fallbackDeathId;

            if (!Ledger.TryTear(slot, bodyId, deathId, limb, BloodFXGibImpactRules.MaxLimbCount, out byte sequence))
                return false;

            usedDeathId = deathId;
            DisarmedBodies.Add(bodyId);
            DisarmSlot(slot, "consumed by throw-impact tear");

            var tear = new BloodFXGibTear(
                deathId,
                slot,
                limb,
                sequence,
                BloodFXGibRoll.Mix(deathId ^ unchecked((uint)limb * SeedSalt) ^ sequence),
                impactPoint,
                BloodFXGibClaim.QuantizeVelocity(launchVelocity),
                suitId,
                lifetimeSeconds);

            tear.Write(Writer);
            bool sent = BloodFXNet.SendToClients(
                BloodFXWire.GibTearName, Writer, BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules, BloodFXFeatures.GibImpactTear);
            BloodFXBootstrap.Trace(
                TracePrefix + $"Slot {slot}'s {tear.Limb} tore on throw impact: death #{deathId}, tear {sequence}, "
                + (sent ? "sent to the capable clients." : "shown on the host only."));
            Enqueue(tear, new BloodFXGibTearSlotView(true, bodyId, true));
            return true;
        }

        /// <summary>
        /// Host: a post-death Full corpse detonation consumed <paramref name="slot"/>'s corpse;
        /// disarm passive sentinels, drop impact tear records and drop queued tears for that slot.
        /// </summary>
        internal static void OnCorpseConsumed(int slot)
        {
            Ledger.RemoveSlot(slot);
            DisarmSlot(slot, "corpse detonated");
            Queue.DropSlot(slot);
        }

        /// <summary>Host: disarms any armed impact-tear corpse for <paramref name="slot"/>.</summary>
        internal static void DisarmSlot(int slot, string reason)
        {
            for (int i = Armed.Count - 1; i >= 0; i--)
            {
                if (Armed[i].Slot == slot)
                    Disarm(Armed[i], reason);
            }
        }

        /// <summary>
        /// Every peer, from the gib network's disconnect and reassign hooks: the slot's corpse,
        /// record and queued tears are void.
        /// </summary>
        internal static void OnSlotGone(int slot)
        {
            Ledger.RemoveSlot(slot);
            for (int i = Armed.Count - 1; i >= 0; i--)
            {
                if (Armed[i].Slot == slot)
                    Disarm(Armed[i], "its player left");
            }

            int dropped = Queue.DropSlot(slot);
            if (dropped > 0)
                BloodFXBootstrap.Trace(TracePrefix + $"Slot {slot} left or went to a joiner; dropped {dropped} queued tear(s).");
        }

        // ------------------------------------------------------------------ every peer

        private static void OnMessage(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXGibTear.TryRead(ref reader, out BloodFXGibTear tear))
            {
                WarnDropOnce("Dropped a malformed impact tear message from the host.");
                return;
            }

            Enqueue(tear, ViewOf(tear.Slot));
        }

        private static void Enqueue(in BloodFXGibTear tear, in BloodFXGibTearSlotView view)
        {
            if (!Queue.Enqueue(tear, RealNow, view))
                BloodFXBootstrap.Trace(TracePrefix + $"Death #{tear.DeathId}'s {tear.Limb} is already shown or superseded; ignored.");
        }

        private static void Tick()
        {
            if (Queue.Count > 0)
            {
                Queue.Drain(RealNow, SlotView, Ready, Expired, Voided);
                for (int i = 0; i < Ready.Count; i++)
                {
                    PlayerControllerB player = PlayerAt(Ready[i].Slot);
                    if (player != null)
                        BloodFXGibPartialBody.ApplyImpactTear(player.deadBody, Ready[i]);
                }

                for (int i = 0; i < Expired.Count; i++)
                {
                    BloodFXBootstrap.Trace(
                        TracePrefix + $"Death #{Expired[i].DeathId}: slot {Expired[i].Slot} showed no ready ragdoll within "
                        + $"{BloodFXGibTearQueue.MaxWaitSeconds:0.#}s; its {Expired[i].Limb} stays on.");
                }

                for (int i = 0; i < Voided.Count; i++)
                {
                    BloodFXBootstrap.Trace(
                        TracePrefix + $"Death #{Voided[i].DeathId}: slot {Voided[i].Slot} holds another corpse or is alive again; "
                        + $"its {Voided[i].Limb} tear is void.");
                }

                Ready.Clear();
                Expired.Clear();
                Voided.Clear();
            }

            if (Armed.Count > 0)
                SweepArmed();

            if (Ledger.Count > 0 && BloodFXNet.IsHost)
                DropRevivedEntries();
        }

        /// <summary>
        /// What this peer sees of the slot: dead or not, its <c>deadBody</c> (0 when it has none or
        /// it was destroyed), and whether that ragdoll ran <c>DeadBodyInfo.Start</c> for the slot.
        /// </summary>
        private static BloodFXGibTearSlotView ViewOf(int slot)
        {
            PlayerControllerB player = PlayerAt(slot);
            if (player == null)
                return default;

            DeadBodyInfo body = player.deadBody;
            if (body == null)
                return new BloodFXGibTearSlotView(player.isPlayerDead, 0, false);

            return new BloodFXGibTearSlotView(
                player.isPlayerDead, body.GetInstanceID(), body.playerObjectId == slot && body.playerScript != null);
        }

        // Host: disarms every corpse that can no longer tear (window over, rules off, pinned or held,
        // despawned, slot alive again or holding another corpse, or no longer the host).
        private static void SweepArmed()
        {
            BloodFXPolicy policy = BloodFXNet.Policy;
            bool on = BloodFXNet.IsHost && policy.GibAllowed && policy.HasImpactRules && policy.Impact.IsOn;
            double now = Now;
            for (int i = Armed.Count - 1; i >= 0; i--)
            {
                BloodFXGibImpactCorpse corpse = Armed[i];
                string reason = DisarmReason(corpse, on, policy.Impact.WindowSeconds, now);
                if (reason != null)
                    Disarm(corpse, reason);
            }
        }

        private static string DisarmReason(BloodFXGibImpactCorpse corpse, bool rulesOn, float windowSeconds, double now)
        {
            if (!rulesOn)
                return "impact tears are off";

            DeadBodyInfo body = corpse.Body;
            if (body == null || body.deactivated || !body.gameObject.activeInHierarchy)
                return "it despawned";
            if (now - corpse.SpawnedAt > windowSeconds)
                return "its window ended";
            if (IsPinnedOrHeld(body))
                return "it is pinned or held";

            PlayerControllerB player = PlayerAt(corpse.Slot);
            if (player == null || !player.isPlayerDead || player.deadBody != body)
                return "its player is alive again";

            return null;
        }

        private static void Disarm(BloodFXGibImpactCorpse corpse, string reason)
        {
            corpse.Disarm();
            Armed.Remove(corpse);
            BloodFXBootstrap.Trace(TracePrefix + $"Disarmed slot {corpse.Slot}'s corpse: {reason}.");
        }

        // Revives by other mods do not go through ReviveDeadPlayers: a slot alive again voids its entry.
        private static void DropRevivedEntries()
        {
            for (int i = Ledger.Count - 1; i >= 0; i--)
            {
                int slot = Ledger.SlotAt(i);
                PlayerControllerB player = PlayerAt(slot);
                if (player != null && !player.isPlayerDead && Ledger.RemoveSlot(slot))
                    BloodFXBootstrap.Trace(TracePrefix + $"Slot {slot} is alive again; its impact tear record is void.");
            }
        }

        private static void Clear()
        {
            for (int i = Armed.Count - 1; i >= 0; i--)
                Armed[i].Disarm();

            Armed.Clear();
            DisarmedBodies.Clear();
            Ledger.Clear();
            Queue.Clear();
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>The limb the part belongs to, by its own and its parents' names up to the corpse root.</summary>
        private static BloodFXGibPartialLimb LimbOfPart(Transform part, Transform root)
        {
            NamesUpward.Clear();
            for (Transform current = part; current != null && current != root; current = current.parent)
                NamesUpward.Add(current.name);

            BloodFXGibPartialLimb limb = BloodFXGibImpactDecision.LimbOf(NamesUpward);
            NamesUpward.Clear();
            return limb;
        }

        private static int ChainMaskOf(BloodFXGibPartialLimb[] limbs, BloodFXGibPartialLimb limb)
        {
            int mask = 0;
            for (int i = 0; i < limbs.Length; i++)
            {
                if (limbs[i] == limb)
                    mask |= 1 << i;
            }

            return mask;
        }

        // Pinned (dog, jester, a trap), carried by a player, or held by an enemy (the hoarding bug).
        private static bool IsPinnedOrHeld(DeadBodyInfo body)
        {
            if (body.attachedTo != null)
                return true;

            GrabbableObject grab = body.grabBodyObject;
            return grab != null && (grab.isHeld || grab.isHeldByEnemy);
        }

        private static int IndexOfPart(Rigidbody[] parts, Rigidbody part)
        {
            if (parts == null || part == null)
                return -1;

            for (int i = 0; i < parts.Length; i++)
            {
                if (parts[i] == part)
                    return i;
            }

            return -1;
        }

        private static BloodFXGibVec3 ToGib(Vector3 value)
        {
            return new BloodFXGibVec3(value.x, value.y, value.z);
        }

        private static PlayerControllerB PlayerAt(int slot)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null || slot < 0 || slot >= round.allPlayerScripts.Length)
                return null;

            return round.allPlayerScripts[slot];
        }

        private static void WarnDropOnce(string message)
        {
            if (_dropWarned)
            {
                BloodFXBootstrap.Trace(TracePrefix + message);
                return;
            }

            _dropWarned = true;
            BloodFXBootstrap.Log?.LogWarning(LogPrefix + message + " Further drops are logged only with Debug Logging.");
        }
    }
}
