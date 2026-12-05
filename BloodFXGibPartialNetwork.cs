using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Partial, Split and Tear deaths over the BloodFX network core (#1414 S2, D-f..D-h): the
    /// three kind handlers, the GibPartial.v1 message (GibPartial.v2 for a live head crush), the
    /// late-join replays and every peer's wait for the victim's ragdoll.
    ///
    /// <para><b>Authority.</b> The host plans each certified death
    /// (<see cref="BloodFXGibPartialHandler.OnHostCertified"/>), keeps one record per slot for
    /// joiners and sends the message to every client that announced the gib kit, the v2 gib
    /// messages and that kind, and for a head crush <see cref="BloodFXFeatures.GibHeadCrush"/>
    /// (<see cref="BloodFXGibPartialMessage.LiveWireName"/>); it then shows the death itself
    /// exactly as a client would. Clients only render. The message names the slot, and every peer
    /// finds its own copy of the victim's ragdoll through <c>allPlayerScripts[slot].deadBody</c>;
    /// nothing here changes player state, the body's grab, pin or position, or any networked
    /// object.</para>
    ///
    /// <para><b>Waiting for the body.</b> A message waits (<see cref="BloodFXGibPartialQueue"/>) until
    /// the slot is dead and its ragdoll ran <c>DeadBodyInfo.Start</c> (DeadBodyInfo.cs:155-186 sets
    /// <c>playerScript</c> and copies the live pose), at most 10 s. The queue counts each slot's
    /// deaths (<see cref="NoteDeath"/>); a live message of an earlier death of its slot is dropped
    /// unapplied. A live Tear goes to the dog instead (<see cref="BloodFXGibPartialDog"/>), whose
    /// kill animation times the tears.</para>
    ///
    /// <para><b>Lifecycle.</b> <c>ClientReady</c> replays the host's records of the kinds the
    /// joiner announced, marked Replay: the joiner hides the limbs, with no piece and no blood.
    /// <c>RoundCleared</c> and <c>SessionReset</c> drop the records, the waiting messages, the dog
    /// timelines, the torn corpses and the death pools waiting for a head crush's blast; the host
    /// tick drops the record of a slot alive again.</para>
    ///
    /// <para><b>Head crush pools.</b> On a machine sent head crushes (<see cref="ReceivesHeadCrushes"/>)
    /// a crushed body's death pool waits for its blast (<see cref="BloodFXDirector.PlayHeadBurst"/>),
    /// which puts it where the blood lands. Queuing a live message of that death moves the pool's
    /// wait on to that message (<see cref="BloodFXDirector.NoteQueuedGibMessage"/>). Another message
    /// shown on that corpse, or that death's message expiring unshown, puts it at its kill-time
    /// spot; the tick does when no message came, or its message left without an outcome
    /// (<see cref="BloodFXDirector.TickDeferredPools"/>).</para>
    /// </summary>
    internal static class BloodFXGibPartialNetwork
    {
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        // Trace already prefixes "[Y4NGZCompany.BloodFX] ".
        private const string TracePrefix = "GibPartial: ";

        private static readonly BloodFXGibPartialRecords Records = new BloodFXGibPartialRecords();
        private static readonly BloodFXGibPartialQueue Queue = new BloodFXGibPartialQueue();
        private static readonly BloodFXWireWriter Writer = new BloodFXWireWriter(BloodFXWire.GibPartial.MaxPayloadBytes);
        private static readonly List<BloodFXGibPartialMessage> Ready = new List<BloodFXGibPartialMessage>(4);
        private static readonly List<BloodFXGibPartialPending> Expired = new List<BloodFXGibPartialPending>(4);
        private static readonly List<BloodFXGibPartialMessage> Replays = new List<BloodFXGibPartialMessage>(8);
        private static readonly List<string> RagdollNames = new List<string>(16);
        private static readonly Func<int, bool> BodyReady = IsBodyReady;

        private static bool _installed;
        private static bool _dropWarned;

        // The ragdoll indices, resolved once per StartOfRound and ragdoll count.
        private static StartOfRound _indicesRound;
        private static int _indicesCount = -1;
        private static BloodFXGibRagdollIndices _indices = BloodFXGibRagdollIndices.Unresolved;
        private static BloodFXGibRagdollMissing _missingLogged;

        private static double Now => Time.realtimeSinceStartupAsDouble;

        /// <summary>
        /// From <see cref="BloodFXGibNetwork.Install"/>, right after the Full handler: the three
        /// kinds register before the first policy names the host's kinds and before the first
        /// Hello reads <see cref="BloodFXNet.LocalCapabilities"/> (both on the runtime tick, after
        /// the bootstrap). The patches follow; a failed dog patch withdraws only the Tear kind.
        /// </summary>
        internal static void Install(Harmony harmony)
        {
            if (_installed)
                return;

            _installed = true;
            BloodFXGibPartialHandler.Indices = ResolveIndices;
            BloodFXGibPartialHandler.Sink = new HostSink();
            BloodFXGibKindRegistry.Register(new BloodFXGibPartialHandler(BloodFXGibKind.Partial));
            BloodFXGibKindRegistry.Register(new BloodFXGibPartialHandler(BloodFXGibKind.Split));
            BloodFXGibKindRegistry.Register(new BloodFXGibPartialHandler(BloodFXGibKind.Tear));
            BloodFXNet.RegisterHandler(BloodFXWire.GibPartialName, OnMessage);
            BloodFXNet.RegisterHandler(BloodFXWire.GibPartialV2Name, OnMessageV2);
            BloodFXNet.ClientReady += OnClientReady;
            BloodFXNet.RoundCleared += OnRoundCleared;
            BloodFXNet.SessionReset += OnSessionReset;
            BloodFXRuntimeDriver.AddTick(Tick);

            BloodFXGibPartialPatches.Install(harmony);
        }

        /// <summary>
        /// Host, from the dog: a Tear's timeline was cut short, so a joiner hides only the limbs
        /// torn here (D-g); a record left with none is dropped.
        /// </summary>
        internal static void OnHostTearsCut(int slot, uint deathId, BloodFXGibPartialLimb torn)
        {
            if (!BloodFXNet.IsHost || !Records.ShrinkLimbs(slot, deathId, torn))
                return;

            BloodFXBootstrap.Trace(
                TracePrefix + $"Gib death #{deathId}: the dog let go early; "
                + (torn == BloodFXGibPartialLimb.None ? "nothing tore, so joiners see none of it." : $"joiners hide only {torn}."));
        }

        /// <summary>Host: a post-death Full detonation consumed <paramref name="slot"/>'s corpse; drop any partial replay record.</summary>
        internal static void OnCorpseConsumed(int slot)
        {
            Records.RemoveSlot(slot);
        }

        // ------------------------------------------------------------------ host

        /// <summary>Host: record, send to the capable clients, and show it here like a received message.</summary>
        private static void Publish(in BloodFXGibPartialMessage message)
        {
            Records.Put(message);
            string wireName = message.LiveWireName(out BloodFXFeatures feature);
            if (message.Crush)
                message.WriteV2(Writer);
            else
                message.Write(Writer);
            bool sent = BloodFXNet.SendToClients(wireName, Writer, RequiredFor(message.Kind), feature);
            BloodFXBootstrap.Trace(
                TracePrefix + $"Gib death #{message.DeathId}: slot {message.Slot} {BloodFXGibKinds.ConfigName(message.Kind)} "
                + $"({message.Limbs}) {(sent ? "sent to the capable clients" : "shown on the host only")}.");
            Receive(message);
        }

        /// <summary>What a client announces to be sent a live message of <paramref name="kind"/>.</summary>
        private static BloodFXCapabilities RequiredFor(BloodFXGibKind kind)
        {
            return BloodFXCapabilities.Gib | BloodFXCapabilities.GibRules | BloodFXKindCapabilities.ForKindMask(BloodFXGibKinds.Bit(kind));
        }

        /// <summary>
        /// This machine is sent live head crushes: it announces what <see cref="Publish"/> requires of a
        /// Partial (<see cref="BloodFXNet.LocalCapabilities"/>) and <see cref="BloodFXFeatures.GibHeadCrush"/>
        /// (<see cref="BloodFXNet.LocalFeatures"/>). The host shows its own crushes under the same kit.
        /// </summary>
        internal static bool ReceivesHeadCrushes
        {
            get
            {
                BloodFXCapabilities required = RequiredFor(BloodFXGibKind.Partial);
                return (BloodFXNet.LocalCapabilities & required) == required
                       && (BloodFXNet.LocalFeatures & BloodFXFeatures.GibHeadCrush) != 0;
            }
        }

        private static void OnClientReady(ulong clientId, BloodFXCapabilities capabilities)
        {
            if ((Records.Count == 0 && !BloodFXGibImpactNetwork.HasTornLimbs) || !BloodFXNet.IsHost)
                return;

            Replays.Clear();
            byte kindMask = BloodFXKindCapabilities.KindMaskOf(capabilities);
            Records.CollectForJoin(kindMask, Replays);
            BloodFXGibImpactNetwork.MergeForJoin(Replays, kindMask, clientId);
            int sent = 0;
            for (int i = 0; i < Replays.Count; i++)
            {
                Replays[i].Write(Writer);
                if (BloodFXNet.SendToClient(clientId, BloodFXWire.GibPartialName, Writer))
                    sent++;
            }

            if (Replays.Count > 0)
                BloodFXBootstrap.Trace(TracePrefix + $"Sent client {clientId} {sent} of {Replays.Count} partial gib replay(s).");
            Replays.Clear();
        }

        // ------------------------------------------------------------------ every peer

        private static void OnMessage(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXGibPartialMessage.TryRead(ref reader, out BloodFXGibPartialMessage message))
            {
                WarnDropOnce("Dropped a malformed partial gib message from the host.");
                return;
            }

            Receive(message);
        }

        private static void OnMessageV2(ulong sender, ref BloodFXWireReader reader)
        {
            if (!BloodFXGibPartialMessage.TryReadV2(ref reader, out BloodFXGibPartialMessage message))
            {
                WarnDropOnce("Dropped a malformed head crush message from the host.");
                return;
            }

            Receive(message);
        }

        private static void Receive(in BloodFXGibPartialMessage message)
        {
            if (message.Kind == BloodFXGibKind.Tear && !message.Replay)
            {
                switch (BloodFXGibPartialDog.OnPlan(message, out bool interrupted))
                {
                    case BloodFXGibDogPlanAdmission.Timed:
                        // The timeline tears these limbs: a later Replay of the death must not hide them again.
                        Queue.MarkHandled(message.DeathId);
                        return;

                    case BloodFXGibDogPlanAdmission.HideNow:
                        Enqueue(message.WithReplay());
                        return;

                    default:
                        // A second plan of the death keeps the record its first plan's timeline shrinks.
                        if (!interrupted)
                        {
                            BloodFXBootstrap.Trace(TracePrefix + $"Gib death #{message.DeathId}: a second tear plan; ignored.");
                            return;
                        }

                        // The dog let go before the plan arrived: nothing tore here.
                        OnHostTearsCut(message.Slot, message.DeathId, BloodFXGibPartialLimb.None);
                        BloodFXBootstrap.Trace(TracePrefix + $"Gib death #{message.DeathId}: the dog let go before its tear plan arrived; nothing torn.");
                        return;
                }
            }

            Enqueue(message);
        }

        private static void Enqueue(in BloodFXGibPartialMessage message)
        {
            if (!Queue.Enqueue(message, Now))
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Gib death #{message.DeathId} is already shown or superseded; ignored.");
                return;
            }

            if (message.Replay)
                return;

            BloodFXDirector.NoteQueuedGibMessage(message.Slot, Queue.CurrentDeath(message.Slot));

            // The gib work of a Partial or Split death on this machine: the host's publish, a
            // client's receipt. A Tear's work is timed by the dog's timeline, a Replay is a join.
            if (message.Kind == BloodFXGibKind.Partial || message.Kind == BloodFXGibKind.Split)
                BloodFXGibFrameCost.OpenSampler(message.DeathId);
        }

        private static void Tick()
        {
            BloodFXGibPartialDog.Tick();

            if (Queue.Count > 0)
            {
                int dropped = Queue.Drain(Now, BodyReady, Ready, Expired);
                if (dropped > 0)
                    BloodFXBootstrap.Trace(TracePrefix + $"{dropped} live gib message(s) of an earlier death of their slot dropped unshown.");

                for (int i = 0; i < Ready.Count; i++)
                {
                    PlayerControllerB player = PlayerAt(Ready[i].Slot);
                    if (player != null)
                    {
                        BloodFXGibPartialBody.ApplyMessage(player.deadBody, Ready[i]);
                        BloodFXDirector.ReleaseDeferredPool(player.deadBody);
                    }
                }

                for (int i = 0; i < Expired.Count; i++)
                {
                    BloodFXGibPartialMessage gaveUp = Expired[i].Message;
                    BloodFXBootstrap.Trace(
                        TracePrefix + $"Gib death #{gaveUp.DeathId}: slot {gaveUp.Slot} showed no ready ragdoll within "
                        + $"{BloodFXGibPartialQueue.MaxWaitSeconds:0.#}s; nothing shown.");
                    if (!gaveUp.Replay)
                        BloodFXDirector.ReleaseUnshownPool(gaveUp.Slot, Expired[i].Death);
                }

                Ready.Clear();
                Expired.Clear();
            }

            BloodFXDirector.TickDeferredPools();

            if (Records.Count > 0 && BloodFXNet.IsHost)
                DropRevivedRecords();
        }

        /// <summary>The slot is dead and its own ragdoll ran <c>DeadBodyInfo.Start</c>.</summary>
        private static bool IsBodyReady(int slot)
        {
            PlayerControllerB player = PlayerAt(slot);
            if (player == null || !player.isPlayerDead)
                return false;

            DeadBodyInfo body = player.deadBody;
            return body != null && body.playerObjectId == slot && body.playerScript != null;
        }

        /// <summary>A live message of <paramref name="slot"/>'s current death waits here for its ragdoll.</summary>
        internal static bool HasQueuedLiveMessage(int slot)
        {
            return Queue.HasLivePending(slot);
        }

        /// <summary>
        /// The owner from <c>KillPlayer</c>'s prefix, every other machine from
        /// <c>KillPlayerClientRpc</c>'s execute stage: <paramref name="slot"/> died once more.
        /// </summary>
        internal static void NoteDeath(int slot)
        {
            Queue.NoteDeath(slot);
        }

        /// <summary><paramref name="slot"/>'s death count on this machine (<see cref="NoteDeath"/>).</summary>
        internal static int CurrentDeath(int slot)
        {
            return Queue.CurrentDeath(slot);
        }

        // Revives by other mods do not go through ReviveDeadPlayers: a slot alive again voids its record.
        private static void DropRevivedRecords()
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null)
                return;

            PlayerControllerB[] players = round.allPlayerScripts;
            for (int slot = 0; slot < players.Length; slot++)
            {
                PlayerControllerB player = players[slot];
                if (player != null && !player.isPlayerDead && Records.RemoveSlot(slot))
                    BloodFXBootstrap.Trace(TracePrefix + $"Slot {slot} is alive again; its partial gib record is void.");
            }
        }

        private static void OnRoundCleared()
        {
            Clear();
        }

        private static void OnSessionReset()
        {
            Clear();
        }

        private static void Clear()
        {
            Records.Clear();
            Queue.Clear();
            BloodFXGibPartialDog.Clear();
            BloodFXGibPartialBody.Clear();
            BloodFXDirector.ClearDeferredPools();
        }

        // ------------------------------------------------------------------ ragdoll variants

        /// <summary>
        /// Resolves the variant indices ahead of the first Partial or Split death (#1863 D5). Reads
        /// only <c>StartOfRound.playerRagdolls</c>, which every peer has once the ship scene is
        /// loaded; called from openingDoorsSequence, after other mods' ragdolls are in the list.
        /// </summary>
        internal static void PrewarmIndices()
        {
            ResolveIndices();
        }

        /// <summary>
        /// The variant indices of this machine's <c>StartOfRound.playerRagdolls</c>, by prefab name
        /// (D-e), resolved again only for a new StartOfRound or a changed ragdoll count. Each
        /// variant that does not resolve is logged once, with what it costs.
        /// </summary>
        private static BloodFXGibRagdollIndices ResolveIndices()
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.playerRagdolls == null)
                return BloodFXGibRagdollIndices.Unresolved;

            List<GameObject> ragdolls = round.playerRagdolls;
            if (round == _indicesRound && ragdolls.Count == _indicesCount)
                return _indices;

            RagdollNames.Clear();
            for (int i = 0; i < ragdolls.Count; i++)
                RagdollNames.Add(ragdolls[i] != null ? ragdolls[i].name : null);

            _indices = BloodFXGibRagdollIndices.Resolve(RagdollNames);
            _indicesRound = round;
            _indicesCount = ragdolls.Count;
            RagdollNames.Clear();
            LogMissing(_indices.Missing);
            return _indices;
        }

        private static void LogMissing(BloodFXGibRagdollMissing missing)
        {
            BloodFXGibRagdollMissing fresh = missing & ~_missingLogged;
            if (fresh == BloodFXGibRagdollMissing.None)
                return;

            _missingLogged |= fresh;
            if ((fresh & BloodFXGibRagdollMissing.Plain) != 0)
                LogMissingVariant("'" + BloodFXGibRagdollIndices.PlainName + "'", "a Partial that takes the head never swaps ragdolls; the head is torn off the victim's own");
            if ((fresh & BloodFXGibRagdollMissing.Sliced) != 0)
                LogMissingVariant(BloodFXGibRagdollIndices.SlicedPrefix + "*", "a Split death keeps the victim's own ragdoll; its waist blood and chunks still show");
            if ((fresh & BloodFXGibRagdollMissing.HeadGone) != 0)
                LogMissingVariant(BloodFXGibRagdollIndices.HeadGonePrefix + "*", "a Partial that takes the head never uses the head-gone ragdoll");
            if ((fresh & BloodFXGibRagdollMissing.HeadBurst) != 0)
                LogMissingVariant(BloodFXGibRagdollIndices.HeadBurstPrefix + "*", "a Partial that takes the head never uses the head-burst ragdoll");
        }

        private static void LogMissingVariant(string name, string effect)
        {
            BloodFXBootstrap.Log?.LogInfo(LogPrefix + $"No {name} among StartOfRound.playerRagdolls; {effect}.");
        }

        // ------------------------------------------------------------------ helpers

        internal static PlayerControllerB PlayerAt(int slot)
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

        /// <summary>The handlers' host side: certified deaths go out on GibPartial.v1; skips are Debug.</summary>
        private sealed class HostSink : IBloodFXGibPartialSink
        {
            public void Publish(int slot, in BloodFXGibPartialMessage message)
            {
                BloodFXGibPartialNetwork.Publish(message);
            }

            public void Skip(int slot, BloodFXGibKind kind, string reason)
            {
                BloodFXBootstrap.Trace(TracePrefix + $"Slot {slot}'s {BloodFXGibKinds.ConfigName(kind)} death shows nothing: {reason}.");
            }
        }
    }
}
