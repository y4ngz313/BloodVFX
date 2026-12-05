using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Per-player timing decisions for ordinary player hits (#1301). Unity-free so
    /// <c>tests/BloodFXBodyBloodRegression</c> can drive it with explicit clocks.
    ///
    /// <b>Two gates, deliberately separate.</b> A wound is persistent body state and a cosmetic
    /// event (burst, spray, world splatter) is momentary presentation, so the "Max Blood Bursts
    /// Per Second" limit must never drop a distinct hit's body wound:
    ///
    ///   - <see cref="TryAcceptWound"/> rejects only a true duplicate: a second canonical wound for
    ///     the same player inside the duplicate window. Every distinct hit becomes a wound.
    ///   - <see cref="TryAcceptCosmetic"/> is the configured rate limit, and it never feeds back into
    ///     the wound decision.
    ///
    /// Both windows run from the last ACCEPTED event, so a rejected event never extends them.
    ///
    /// The direction stash carries the only direction vanilla replicates for player-vs-player hits
    /// (<c>DamagePlayerFromOtherClientClientRpc</c>) to the canonical wound that follows it on this
    /// machine, which on observers arrives one round trip later through <c>DamageOnOtherClients</c>.
    ///
    /// <see cref="BodyProjectorsLive"/> is the one decision here that is not about timing: whether
    /// the decals on a player's live rig may draw (#1843).
    /// </summary>
    internal sealed class BloodFXWoundGate
    {
        private readonly Dictionary<int, double> _lastWound = new Dictionary<int, double>(8);
        private readonly Dictionary<int, double> _lastCosmetic = new Dictionary<int, double>(8);
        private readonly Dictionary<int, StashedDirection> _directions = new Dictionary<int, StashedDirection>(8);
        private readonly Dictionary<int, double> _lastHeal = new Dictionary<int, double>(8);
        private readonly double _duplicateSeconds;
        private readonly double _directionSeconds;

        internal BloodFXWoundGate(double duplicateSeconds, double directionSeconds)
        {
            _duplicateSeconds = Math.Max(0.0, duplicateSeconds);
            _directionSeconds = Math.Max(0.0, directionSeconds);
        }

        /// <summary>
        /// Smallest gap between two cosmetic events on one player: the configured events-per-second
        /// limit, never narrower than the duplicate floor. A limit of zero or less means "no limit",
        /// which still leaves the floor so one event arriving through two vanilla paths stays one burst.
        /// </summary>
        internal static double CosmeticInterval(double eventsPerSecond, double duplicateSeconds)
        {
            if (eventsPerSecond <= 0.0)
                return duplicateSeconds;

            return Math.Max(duplicateSeconds, 1.0 / eventsPerSecond);
        }

        /// <summary>
        /// Whether a body decal on a player's live rig may draw (#1843). A projector paints every
        /// decal receiver inside its box, not only the body it rides. The local living player's head
        /// camera selects their LOD0 body, which vanilla keeps shadows-only (and Bundy's finisher or a
        /// station focus may disable outright), so in the owner's own view those projectors have no
        /// body to paint and land on the first-person arms (a deliberate receiver) and the floor
        /// instead. They draw only while that body is drawn in colour; the first-person mirrors carry
        /// arm wounds meanwhile. Remote players and corpses are never gated: other machines see the
        /// body. <paramref name="bodyEnabled"/> is LOD0 enabled and not force-rendered off;
        /// <paramref name="bodyShadowsOnly"/> is LOD0 casting shadows only.
        /// </summary>
        internal static bool BodyProjectorsLive(bool localLivingOwner, bool bodyEnabled, bool bodyShadowsOnly)
        {
            return !localLivingOwner || (bodyEnabled && !bodyShadowsOnly);
        }

        /// <summary>
        /// Record a canonical wound for <paramref name="playerKey"/> at <paramref name="now"/> unless
        /// it is a duplicate of the last accepted one. Returns whether it was accepted.
        /// </summary>
        internal bool TryAcceptWound(int playerKey, double now)
        {
            if (_lastWound.TryGetValue(playerKey, out double last) && now - last < _duplicateSeconds)
                return false;

            _lastWound[playerKey] = now;
            return true;
        }

        /// <summary>
        /// Spend one cosmetic event for <paramref name="playerKey"/> unless the last accepted one is
        /// closer than <paramref name="minimumInterval"/>. Returns whether it was accepted.
        /// </summary>
        internal bool TryAcceptCosmetic(int playerKey, double now, double minimumInterval)
        {
            if (_lastCosmetic.TryGetValue(playerKey, out double last) && now - last < minimumInterval)
                return false;

            _lastCosmetic[playerKey] = now;
            return true;
        }

        /// <summary>
        /// Count an event that presented its own heavier effect (a death) against the cosmetic limit,
        /// so the hits arriving right behind it do not stack a second burst on top.
        /// </summary>
        internal void MarkCosmetic(int playerKey, double now)
        {
            _lastCosmetic[playerKey] = now;
        }

        /// <summary>
        /// Remember the direction a hit on <paramref name="playerKey"/> travelled. A newer stash replaces
        /// an older one; a zero vector is no direction and is not stored.
        /// </summary>
        internal void StashDirection(int playerKey, float x, float y, float z, double now)
        {
            if (x * x + y * y + z * z <= 0.0001f)
                return;

            _directions[playerKey] = new StashedDirection(x, y, z, now);
        }

        /// <summary>
        /// Consume the stashed direction for <paramref name="playerKey"/> if it is younger than the
        /// stash window. The stash is gone afterwards whether or not it was still fresh, so one hit's
        /// direction can never be applied to two wounds.
        /// </summary>
        internal bool TryTakeDirection(int playerKey, double now, out float x, out float y, out float z)
        {
            x = 0f;
            y = 0f;
            z = 0f;

            if (!_directions.TryGetValue(playerKey, out StashedDirection stashed))
                return false;

            _directions.Remove(playerKey);
            if (now - stashed.Time > _directionSeconds)
                return false;

            x = stashed.X;
            y = stashed.Y;
            z = stashed.Z;
            return true;
        }

        /// <summary>
        /// How long after a heal a critically-injured false-to-true edge counts as a re-assert of the
        /// pre-heal state (another mod restoring vanilla critical injury) rather than a hit.
        /// </summary>
        internal const double HealReassertSeconds = 0.5;

        /// <summary>Remember that <paramref name="playerKey"/> was healed at <paramref name="now"/>.</summary>
        internal void MarkHeal(int playerKey, double now)
        {
            _lastHeal[playerKey] = now;
        }

        /// <summary>
        /// Whether a critical-injury edge for <paramref name="playerKey"/> at <paramref name="now"/>
        /// follows a heal closely enough to be a re-assert, not a wound.
        /// </summary>
        internal bool IsHealReassert(int playerKey, double now)
        {
            return _lastHeal.TryGetValue(playerKey, out double last) && now - last < HealReassertSeconds;
        }

        /// <summary>Round end / disconnect: forget every timestamp and stash.</summary>
        internal void Clear()
        {
            _lastWound.Clear();
            _lastCosmetic.Clear();
            _directions.Clear();
            _lastHeal.Clear();
        }

        private readonly struct StashedDirection
        {
            internal readonly float X;
            internal readonly float Y;
            internal readonly float Z;
            internal readonly double Time;

            internal StashedDirection(float x, float y, float z, double time)
            {
                X = x;
                Y = y;
                Z = z;
                Time = time;
            }
        }
    }
}
