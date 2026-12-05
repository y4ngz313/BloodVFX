using System;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// What the host's Spill handler needs from the game (#1414 S3): the clock, the creature a
    /// death launches from, and the way out to every peer. The Unity side implements it; the
    /// regression suite fakes it.
    /// </summary>
    internal interface IBloodFXGibSpillScene
    {
        /// <summary>Host clock, seconds (the gib network's clock).</summary>
        double Now { get; }

        /// <summary>
        /// The creature that killed <paramref name="slot"/> as the death's source
        /// (<paramref name="source"/>, its <see cref="BloodFXGibSourceTable"/> rule index) kills:
        /// its NGO id, the launch point in its own space and its recent velocity.
        /// <paramref name="deathPlace"/> is the certified place of death (the outcome's position) in
        /// world space, before any ship-frame conversion. False while it cannot be found.
        /// </summary>
        bool TryResolveAnchor(int source, int slot, in BloodFXGibVec3 deathPlace, out BloodFXGibSpillAnchor anchor);

        /// <summary>Sends <paramref name="spill"/> (world space) to the clients and shows it on the host.</summary>
        void Publish(in BloodFXGibSpill spill);
    }

    /// <summary>
    /// The Spill gib kind (#1414 S3): chunks and blood thrown from the creature for a death that
    /// vanilla already leaves without a body (a Forest Giant eating its victim, a Cadaver Bloom
    /// bursting out of one, an Earth Leviathan swallowing one). Registered in
    /// <see cref="BloodFXGibKindRegistry"/> beside Full.
    ///
    /// <para>The victim's death stays exactly vanilla: no head, no body, no item or animation
    /// change. Once the host certifies the death, the handler publishes one GibSpill.v1 for it,
    /// anchored on the creature when the scene can resolve it. A death whose anchor does not
    /// resolve yet waits in a queue and is retried every <see cref="Tick"/>; after
    /// <see cref="AnchorWaitSeconds"/> it is published without an anchor, from the place of
    /// death. The queue holds <see cref="QueueCapacity"/> deaths; a death that arrives at a full
    /// queue publishes the oldest waiting one first. Every certified death publishes exactly once,
    /// unless a round clear drops it first. Host only; main thread only.</para>
    /// </summary>
    internal sealed class BloodFXGibSpillHandler : IBloodFXGibKindHandler
    {
        /// <summary>How long a certified death waits for its anchor before it publishes without one, seconds.</summary>
        internal const double AnchorWaitSeconds = 1.0;

        /// <summary>Deaths waiting for their anchor: as many as the ledger keeps live outcomes.</summary>
        internal const int QueueCapacity = BloodFXGibLedger.MaxActiveOutcomes;

        private readonly IBloodFXGibSpillScene _scene;
        private readonly PendingSpill[] _pending = new PendingSpill[QueueCapacity];
        private int _pendingCount;

        /// <summary>One certified death waiting for its anchor, oldest first in the queue.</summary>
        private struct PendingSpill
        {
            internal uint DeathId;
            internal uint Seed;
            internal int Slot;
            internal int Source;
            internal BloodFXGibSpillStyle Style;
            internal BloodFXGibVec3 Fallback;
            internal bool InShip;
            internal int ChunkCount;
            internal float LifetimeSeconds;
            internal double CertifiedAt;
        }

        /// <exception cref="ArgumentNullException"><paramref name="scene"/> is null.</exception>
        internal BloodFXGibSpillHandler(IBloodFXGibSpillScene scene)
        {
            _scene = scene ?? throw new ArgumentNullException(nameof(scene));
        }

        public BloodFXGibKind Kind => BloodFXGibKind.Spill;

        /// <summary>A Spill death never had a body: vanilla calls KillPlayer with spawnBody false.</summary>
        public bool RequiresBody => false;

        /// <summary>Certified deaths still waiting for their anchor.</summary>
        internal int PendingCount => _pendingCount;

        /// <summary>
        /// Changes nothing. The vanilla calls already pass spawnBody false (ForestGiantAI.cs:908,
        /// CadaverBloomAI.cs:279, SandWormAI.cs:389), vanilla's own KillPlayer sets deathAnimation
        /// to -1 for a no-body death (PlayerControllerB.cs:6764-6767), and held items drop as
        /// vanilla decides.
        /// </summary>
        public void ApplyOwner(ref BloodFXGibKillArgs args)
        {
        }

        public void OnHostCertified(int slot, in BloodFXGibOutcome outcome)
        {
            int source = BloodFXGibSourceTable.RuleIndexFor(outcome.SourceKey);
            var entry = new PendingSpill
            {
                DeathId = outcome.DeathId,
                Seed = outcome.Seed,
                Slot = slot,
                Source = source,
                Style = StyleFor(source),
                Fallback = outcome.Position,
                InShip = outcome.InShip,
                ChunkCount = BloodFXGibSpillLayout.ChunkCount(outcome.ChunkMax),
                LifetimeSeconds = outcome.LifetimeSeconds,
                CertifiedAt = _scene.Now
            };

            if (TryPublishAnchored(entry))
                return;

            if (_pendingCount == QueueCapacity)
            {
                PendingSpill oldest = _pending[0];
                Array.Copy(_pending, 1, _pending, 0, QueueCapacity - 1);
                _pendingCount--;
                Publish(oldest, default);
            }

            _pending[_pendingCount++] = entry;
        }

        /// <summary>Spill never travels as a GibOutcome: the host sends GibSpill.v1 instead, so there is nothing to show here.</summary>
        public void ShowOutcome(in BloodFXGibOutcome outcome)
        {
        }

        /// <summary>
        /// Host, every frame: publishes each waiting death whose anchor now resolves, and each one
        /// that has waited <see cref="AnchorWaitSeconds"/> without an anchor.
        /// </summary>
        internal void Tick(double now)
        {
            if (_pendingCount == 0)
                return;

            int kept = 0;
            for (int i = 0; i < _pendingCount; i++)
            {
                PendingSpill entry = _pending[i];
                if (TryPublishAnchored(entry))
                    continue;

                if (now - entry.CertifiedAt >= AnchorWaitSeconds)
                {
                    Publish(entry, default);
                    continue;
                }

                _pending[kept++] = entry;
            }

            _pendingCount = kept;
        }

        /// <summary>Drops every waiting death: round clear, revive, disconnect or session reset.</summary>
        internal void Clear()
        {
            _pendingCount = 0;
        }

        /// <summary>Mouth for a Forest Giant's and an Earth Leviathan's death; Burst for a Cadaver Bloom's and any other source's.</summary>
        internal static BloodFXGibSpillStyle StyleFor(int source)
        {
            return source == BloodFXGibSourceTable.ForestGiantIndex || source == BloodFXGibSourceTable.EarthLeviathanIndex
                ? BloodFXGibSpillStyle.Mouth
                : BloodFXGibSpillStyle.Burst;
        }

        private bool TryPublishAnchored(in PendingSpill entry)
        {
            if (!_scene.TryResolveAnchor(entry.Source, entry.Slot, entry.Fallback, out BloodFXGibSpillAnchor anchor) || anchor.NetworkObjectId == 0UL)
                return false;

            Publish(entry, anchor);
            return true;
        }

        /// <summary>Publishes <paramref name="entry"/> from <paramref name="anchor"/>; the default anchor publishes from the place of death.</summary>
        private void Publish(in PendingSpill entry, in BloodFXGibSpillAnchor anchor)
        {
            _scene.Publish(new BloodFXGibSpill(
                entry.DeathId,
                entry.Seed,
                entry.Style,
                anchor.NetworkObjectId,
                anchor.Offset,
                entry.Fallback,
                entry.InShip,
                anchor.Velocity,
                entry.ChunkCount,
                entry.LifetimeSeconds));
        }
    }
}
