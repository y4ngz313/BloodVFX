using System.Collections.Generic;
using System.Text;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Event-driven blood presentation. Every entry point is called from a Harmony patch or a
    /// gib message; the only per-frame work, <see cref="TickDeferredPools"/>, returns at once while
    /// no death pool waits for a head burst. The hit path allocates nothing beyond the decal
    /// instances themselves (the diagnostics StringBuilder is reused and only touched when
    /// the Debug Logging config entry is on).
    /// </summary>
    public static class BloodFXDirector
    {
        // Same event reaches a client through more than one vanilla path (the owner's
        // DamagePlayer, the broadcast DamagePlayerClientRpc, and the player-vs-player
        // DamagePlayerFromOtherClientClientRpc). Two canonical wounds for one player inside this
        // window are one hit arriving twice (#1301: the wound gate's only rejection).
        //
        // It is also the FLOOR on the cosmetic interval: the configurable "Max Blood Bursts Per
        // Second" rate limit widens that window for bursts and splatter only (see
        // ResolveMinimumHitInterval). Deduplication must keep working with the rate limit off.
        public const float DuplicateSuppressionSeconds = 0.12f;

        private const float SplatterMaxDistance = 2.5f;
        private const float SurfaceOffset = 0.01f;

        // Front margin of the gate-probe projector box (PlaceGateProbeDecal); the player torso
        // wound geometry it was shared with now lives in BloodFXBodyWounds.
        private const float BodyDecalFrontMargin = 0.04f;

        // World decals project into the surface they hit; only a hair of the box is allowed
        // to stand proud of it, so a decal on a wall cannot reach a player standing near it.
        private const float WorldDecalFrontMargin = 0.03f;

        // Most blood decals in one player's finisher channel, apart from ordinary hit blood.
        private const int FinisherBodyDecalCap = 6;

        // KillPlayerClientRpc's send stage on the host is skipped through BloodFXRpcStage; this
        // stays as the guard for the case where the stage cannot be read.
        private const float DuplicateDeathSeconds = 0.5f;

        // How long a player-vs-player hit direction waits for the canonical wound it belongs to. On
        // observers that wound arrives one round trip after the RPC, through DamageOnOtherClients.
        private const float DirectionStashSeconds = 1.5f;

        // #1301 gib impact mark, one per piece launch. A floor spot probes from this far above the
        // contact, this far down (floor: normal at least BloodFXGibWallPass.MinFloorContactUp up); a
        // wall smear probes the same distances along the contact normal and is GibSmearScale of the
        // spot's size. Both are smaller than a splatter spot.
        private const float GibSpotProbeLift = 0.25f;
        private const float GibSpotProbeDistance = 0.6f;
        private const float GibSpotMinSize = 0.35f;
        private const float GibSpotMaxSize = 0.7f;
        private const float GibSmearScale = 0.6f;

        // #1301 gib burst splatter: an even ring of rays around the body instead of the wound
        // hemisphere, which a blast heading straight up would spend on empty air. Alternate rays
        // go down at the floor (35-65 degrees below level from the 1.6 m burst height: 0.75-2.3 m
        // out) and out at the walls (12 degrees down to 8 up), all reaching 3 m.
        private const float GibSplatterMaxDistance = 3f;
        private const float GibRingFloorPitchMin = 35f;
        private const float GibRingFloorPitchMax = 65f;
        private const float GibRingWallPitchMin = -8f;
        private const float GibRingWallPitchMax = 12f;
        private const float GibRingAzimuthJitter = 0.3f;

        // A ray start that a wall separates from the body (the blast wall pass, the head burst's
        // landing probe) is pulled back this far (m) from that wall toward the body, so no ray
        // starts in or behind it.
        private const float WallStartPullback = 0.05f;

        // A death pool's floor probe: straight down from this far above the feet, this far.
        private const float DeathPoolProbeLift = 0.6f;
        private const float DeathPoolProbeReach = 4f;

        private const string LogPrefix = "[Y4NGZCompany.BloodFX] ";
        private const string GibLogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        /// <summary>
        /// Ordinary player hits (#1301): the wound gate (true duplicates only) and the cosmetic rate
        /// limit, kept apart so a rate-limited hit still leaves its body wound.
        /// </summary>
        private static readonly BloodFXWoundGate HitGate =
            new BloodFXWoundGate(DuplicateSuppressionSeconds, DirectionStashSeconds);

        private static readonly Dictionary<int, float> LastDeathTime = new Dictionary<int, float>(8);

        /// <summary>
        /// Creature bleed timestamps (#120), keyed on the creature. Separate from
        /// <see cref="HitGate"/> on purpose: these are two independent populations sharing a
        /// key space (both are <c>GetInstanceID()</c>), and one gate would let a player and a
        /// monster suppress each other's blood.
        /// </summary>
        private static readonly Dictionary<int, float> LastCreatureBurst = new Dictionary<int, float>(8);
        private static readonly Dictionary<int, float> LastCreatureSpray = new Dictionary<int, float>(8);
        private static readonly BloodFXImpactSplatterGate ImpactSplatterGate = new BloodFXImpactSplatterGate();
        private static readonly BloodFXGibVec3[] ImpactFanRays = new BloodFXGibVec3[BloodFXImpactSplatterPlan.FanRayCount];
        private static readonly StringBuilder Diagnostics = new StringBuilder(512);
        private static readonly BloodFXGibCloudPlan GibCloud = new BloodFXGibCloudPlan();
        private static readonly BloodFXGibDecalShare GibShares = new BloodFXGibDecalShare();
        private static readonly BloodFXGibWallRay[] WallRays = new BloodFXGibWallRay[BloodFXGibWallPass.RayCount];
        private static readonly SurfaceTally RingTally = new SurfaceTally();
        private static readonly SurfaceTally WallTally = new SurfaceTally();

        // Head crush pools waiting for their blast, each bound to its corpse. An aboard pool's point
        // is held ship-local, so it goes down where the ship has carried it by then.
        private static readonly BloodFXHeadBurstPoolLedger DeferredPools = new BloodFXHeadBurstPoolLedger();
        private static readonly List<BloodFXWaitingPool> ExpiredPools = new List<BloodFXWaitingPool>(4);

        // The wall pass Info line's lead, by weighting and by how many of its two heights started
        // short of a wall (see WallPassStart).
        private static readonly string[] WallPassLeads =
        {
            "weighting=even startClamped=0", "weighting=even startClamped=1", "weighting=even startClamped=2",
            "weighting=outward startClamped=0", "weighting=outward startClamped=1", "weighting=outward startClamped=2"
        };

        private static readonly StringBuilder TallyLine = new StringBuilder(512);
        private static RaycastHit _hit;
        private static bool _loggedWorldProjector;

        internal static void ResetTransientState()
        {
            HitGate.Clear();
            LastDeathTime.Clear();
            LastCreatureBurst.Clear();
            LastCreatureSpray.Clear();
            ImpactSplatterGate.Reset();
            _loggedWorldProjector = false;
            // #322 / #1439: finisher chutes, creature streams and creature wounds are the only things
            // here that outlive their own call, so they are the only things that can survive a round
            // boundary.
            BloodFXFinisherGore.StopAll("transient state reset");
            BloodFXCreatureStream.StopAll("transient state reset");
            BloodFXCreatureWound.StopAll("transient state reset");
            // #393: Bundy's finisher collision suppression is the other static registry with the
            // same round-boundary problem, and this used to reset it from here. It now runs its own
            // patches in Y4NGZCompany (BundyFinisherRoundLifecyclePatches): ignored collider pairs
            // are gameplay state, and blood is an optional plugin that must not own them.
            BloodFXDecalSurfaces.ResetPlayerState();
            BloodFXBodyWounds.ResetTransientState();
            BloodFXDecalSurfaces.ResetSurfaceCache();
            GibShares.Clear();
        }

        // ------------------------------------------------------------------- hits

        /// <summary>
        /// One canonical hit on <paramref name="player"/> (#1301). Exactly one source per machine calls
        /// this per hit: the owner's <c>DamagePlayer</c> postfix (with the actual health lost) and,
        /// everywhere else, the <c>DamageOnOtherClients</c> postfix, or the
        /// <c>MakeCriticallyInjuredClientRpc</c> postfix for the hit that sends no damage RPC. Every
        /// distinct hit leaves a body wound; only the burst and splatter answer to "Max Blood Bursts
        /// Per Second".
        /// </summary>
        internal static void OnPlayerDamaged(PlayerControllerB player, int damage, Vector3 hitDirection, string clientPath)
        {
            if (player == null || damage <= 0)
                return;
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return;

            // A lethal owner hit reaches DamagePlayer's postfix after KillPlayer has already run, spawned
            // the corpse and moved the wounds onto it. Its wound is the death stamp, which every machine
            // places on the corpse from KillPlayerClientRpc; marking the hidden live rig would not show.
            if (player.isPlayerDead)
            {
                BloodFXBootstrap.Trace(
                    $"hit SKIPPED (player dead; death stamp covers it) player='{BloodFXDecalSurfaces.SafeName(player)}' "
                    + $"dmg={damage} path={clientPath}.");
                return;
            }

            int key = player.GetInstanceID();
            float now = Time.realtimeSinceStartup;
            if (!HitGate.TryAcceptWound(key, now))
            {
                BloodFXBootstrap.Trace(
                    $"hit SUPPRESSED (duplicate inside {DuplicateSuppressionSeconds:0.00}s) "
                    + $"player='{BloodFXDecalSurfaces.SafeName(player)}' dmg={damage} path={clientPath}.");
                return;
            }

            // The stash is consumed by this wound whether or not the event carried its own direction,
            // so a stale PvP direction can never attach itself to a later, unrelated hit.
            bool stashed = HitGate.TryTakeDirection(key, now, out float stashX, out float stashY, out float stashZ);
            Vector3 direction = hitDirection;
            if (direction.sqrMagnitude <= 0.0001f && stashed)
                direction = new Vector3(stashX, stashY, stashZ);
            bool directional = direction.sqrMagnitude > 0.0001f;
            direction = directional ? direction.normalized : Vector3.zero;

            Tier tier = GetTier(damage);
            bool cosmetic = HitGate.TryAcceptCosmetic(key, now, ResolveMinimumHitInterval());

            BloodFXBootstrap.Trace(
                $"hit player='{BloodFXDecalSurfaces.SafeName(player)}' dmg={damage} tier={tier} "
                + $"dirKnown={(directional ? (stashed && hitDirection.sqrMagnitude <= 0.0001f ? "stash" : "y") : "n")} "
                + $"path={clientPath} burst={(cosmetic ? "y" : "rate limited")}.");

            if (cosmetic)
                PresentHit(player, tier, direction);

            // Body blood is deliberately NOT distance-gated. It rides a player who can walk into
            // view minutes later, so gating it would show a wounded teammate with a clean suit.
            // The per-player cap bounds it.
            BloodFXBodyWounds.AddHitWound(player, direction, tier == Tier.Heavy, clientPath);

            // #1301: the local owner's canonical wound is the one thing besides a wet pool that wets
            // its feet. Low health, bleeding and the prints themselves never add footprint steps.
            if (player.IsOwner)
                BloodFXFootprints.OnOwnerWound(player);
        }

        /// <summary>
        /// Burst and splatter only, for the player-vs-player RPC (#1301). It never adds a wound: the
        /// canonical source on this machine does that, and the rate limit keeps the two from stacking.
        /// </summary>
        internal static void OnPlayerHitCosmetic(PlayerControllerB player, int damage, Vector3 hitDirection, string clientPath)
        {
            if (player == null || damage <= 0 || player.isPlayerDead)
                return;
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return;

            int key = player.GetInstanceID();
            float now = Time.realtimeSinceStartup;
            if (!HitGate.TryAcceptCosmetic(key, now, ResolveMinimumHitInterval()))
            {
                BloodFXBootstrap.Trace(
                    $"hit burst SKIPPED (rate limited) player='{BloodFXDecalSurfaces.SafeName(player)}' "
                    + $"dmg={damage} path={clientPath}.");
                return;
            }

            Vector3 direction = hitDirection.sqrMagnitude > 0.0001f ? hitDirection.normalized : Vector3.zero;
            PresentHit(player, GetTier(damage), direction);
        }

        /// <summary>
        /// Hold the direction a player-vs-player hit travelled for the canonical wound that follows it
        /// on this machine (#1301): inline on the owner, one round trip later on observers.
        /// </summary>
        internal static void StashHitDirection(PlayerControllerB player, Vector3 hitDirection)
        {
            if (player == null)
                return;

            HitGate.StashDirection(
                player.GetInstanceID(),
                hitDirection.x,
                hitDirection.y,
                hitDirection.z,
                Time.realtimeSinceStartup);
        }

        /// <summary>
        /// <paramref name="player"/> was just healed on this machine (#1301): a critical-injury edge
        /// right behind it is a re-assert of the pre-heal state, not a hit.
        /// </summary>
        internal static void MarkHealed(PlayerControllerB player)
        {
            if (player == null)
                return;

            HitGate.MarkHeal(player.GetInstanceID(), Time.realtimeSinceStartup);
        }

        /// <summary>Whether a critical-injury edge on <paramref name="player"/> now follows a heal.</summary>
        internal static bool IsHealReassert(PlayerControllerB player)
        {
            return player != null && HitGate.IsHealReassert(player.GetInstanceID(), Time.realtimeSinceStartup);
        }

        /// <summary>
        /// The corpse for <paramref name="player"/> was just spawned on this machine (#1301): its live
        /// wounds move onto it before anything else can see the swap.
        /// </summary>
        internal static void OnCorpseSpawned(PlayerControllerB player, DeadBodyInfo body)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false))
                return;

            BloodFXBodyWounds.MoveToCorpse(player, body);
        }

        /// <summary>The momentary half of a hit: burst and environment splatter, viewer-gated.</summary>
        private static void PresentHit(PlayerControllerB player, Tier tier, Vector3 direction)
        {
            Transform anchor = ResolveTorsoAnchor(player);
            if (anchor == null)
                return;

            Vector3 origin = anchor.position;
            if (!IsWithinViewerRange(origin, out float viewerDistance))
            {
                BloodFXBootstrap.Trace(
                    $"hit burst SKIPPED (far {FormatDistance(viewerDistance)}) player='{BloodFXDecalSurfaces.SafeName(player)}'.");
                return;
            }

            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);

            // Color.clear: a player bleeds the colour the bundle authored. See BloodFXTint.
            // 1f: the authored size. Player blood is unchanged by #147.
            PlayBurst(origin, direction, tier, intensity, Color.clear, 1f);
            SprayEnvironment(player.transform, origin, direction, tier, intensity, Color.clear);
        }

        internal static void OnPlayerKilled(PlayerControllerB player, Vector3 bodyVelocity, bool spawnBody)
        {
            if (player == null)
                return;
            bool enabled = BloodFXBootstrap.Enabled?.Value ?? false;
            if (!enabled || !BloodFXAssets.IsAvailable)
            {
                if (!spawnBody)
                    LogBodilessDeath(player, $"no blood ({(enabled ? "assets missing" : "disabled")}).");

                return;
            }

            int key = player.GetInstanceID();
            float now = Time.realtimeSinceStartup;

            // KillPlayerClientRpc has already run SpawnDeadBody on this machine for a death with a
            // body (inline in KillPlayer on the owner, earlier in this RPC's execute stage everywhere
            // else). Only when BloodFXRpcStage cannot read the stage does the host's send stage of a
            // non-owner death reach here, before its corpse exists: that call leaves no mark and no
            // death stamp, so the execute stage that follows still stamps the corpse.
            DeadBodyInfo body = spawnBody ? player.deadBody : null;
            bool corpseReady = body != null && body.playerObjectId == (int)player.playerClientId;
            if (spawnBody && !corpseReady && !BloodFXRpcStage.IsBound)
            {
                BloodFXBootstrap.Trace(
                    $"death DEFERRED (corpse not spawned yet; RPC stage unreadable) player='{BloodFXDecalSurfaces.SafeName(player)}'.");
                return;
            }

            if (LastDeathTime.TryGetValue(key, out float lastDeath) && now - lastDeath < DuplicateDeathSeconds)
            {
                BloodFXBootstrap.Trace(
                    $"death SUPPRESSED (duplicate {now - lastDeath:0.000}s) player='{BloodFXDecalSurfaces.SafeName(player)}'.");
                return;
            }

            LastDeathTime[key] = now;
            HitGate.MarkCosmetic(key, now);

            // KillPlayerClientRpc has already run DisablePlayerModel and reparented the player
            // to playersContainer by the time our postfix fires, but SetParent preserves world
            // position and the rig transforms keep their death pose, so the spine bone is still
            // the right origin whether or not a body was spawned.
            Transform anchor = ResolveTorsoAnchor(player);
            bool anchored = anchor != null;
            Vector3 origin = anchored ? anchor.position : player.transform.position + Vector3.up;
            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
            Vector3 direction = bodyVelocity.sqrMagnitude > 0.0001f ? bodyVelocity.normalized : Vector3.zero;

            bool nearby = IsWithinViewerRange(origin, out float viewerDistance);

            int placed = 0;
            if (nearby)
            {
                // 1f: the authored size. Player blood is unchanged by #147.
                PlayBurst(origin, direction, Tier.Heavy, intensity, Color.clear, 1f);
                placed = SprayEnvironment(player.transform, origin, direction, Tier.Heavy, intensity, Color.clear);
            }

            // A corpse can re-enter view after the death event, just like a wounded living player.
            // Keep this persistent mark distance-independent and on the ordinary hit channel; the
            // finisher chute owns a separate budget. It goes on the corpse (#1301), which carries the
            // earlier wounds by now. A body-less death places NO body decal: the live rig stays
            // hidden until respawn.
            if (corpseReady)
                BloodFXBodyWounds.AddDeathWound(player, body, direction);
            else
                BloodFXBodyWounds.DropMirrors(player);

            // The puddle marks where a body is lying and players walk back to it to collect the
            // corpse, so it is placed no matter how far away the viewer was at the moment of
            // death. It is one pool per death; death pools live in their own registry, capped at
            // BloodFXPoolRegistry.Capacity, so splatter and prints never evict them. A head crush's
            // pool waits for its blast (PlayHeadBurst), which puts it where the thrown blood lands
            // (BloodFXHeadBurstPlan.HoldsPool). Only a Crushing death reads the ragdoll's name, so
            // an ordinary death allocates nothing here.
            bool crushing = player.causeOfDeath == CauseOfDeath.Crushing;
            bool awaitsBlast = corpseReady && crushing && BloodFXHeadBurstPlan.HoldsPool(
                crushing,
                BloodFXGibPartialVariants.Classify(body.gameObject.name) == BloodFXGibRagdollVariant.HeadGone,
                BloodFXGibPartialNetwork.ReceivesHeadCrushes);
            GameObject puddlePrefab = DeathPoolPrefab(out string puddleSkipped);
            Vector3 puddlePoint = player.transform.position;
            bool puddleFoundFloor = false;
            bool puddleSpawned = false;
            if (puddlePrefab != null)
            {
                puddleFoundFloor = FindDeathPoolFloor(player, out BloodFXDeathPool pool);
                puddlePoint = pool.Point;
                if (awaitsBlast)
                {
                    // This death is already counted: in KillPlayer's prefix on the owner, in this RPC's prefix elsewhere.
                    int slot = body.playerObjectId;
                    BloodFXDeathPool held = pool.At(BloodFXRigidFrame.ToLocal(ShipFrame(pool.Aboard), pool.Point), pool.Normal);
                    DeferredPools.Defer(
                        slot, BloodFXGibPartialNetwork.CurrentDeath(slot), body.GetInstanceID(), Time.realtimeSinceStartupAsDouble,
                        BloodFXGibPartialNetwork.HasQueuedLiveMessage(slot), held);
                }
                else
                    puddleSpawned = PlaceDeathPool(puddlePrefab, pool);
            }

            BloodFXBootstrap.Trace(
                $"death player='{BloodFXDecalSurfaces.SafeName(player)}' spawnBody={spawnBody} "
                + $"corpse={(body != null ? body.name : "none")} "
                + $"burst={(nearby ? "heavy" : "skipped(far)")} origin={Format(origin)} "
                + $"originSource={(anchored ? "spine:" + anchor.name : "transform+up")} "
                + $"viewerDist={FormatDistance(viewerDistance)} nearby={(nearby ? "y" : "n")} "
                + $"splatterDecals={placed} puddle={(puddleSpawned ? "spawned" : puddlePrefab != null && awaitsBlast ? "awaits head burst" : "none")} "
                + $"puddlePos={Format(puddlePoint)} puddleRaycastHitFloor={puddleFoundFloor}.");

            if (!spawnBody)
            {
                string puddle = !puddleSpawned
                    ? $"skipped ({puddleSkipped})"
                    : puddleFoundFloor
                        ? $"placed on floor at {Format(puddlePoint)}"
                        : $"projection failed: no floor hit, placed at feet {Format(puddlePoint)}";
                LogBodilessDeath(
                    player,
                    "burst "
                    + (nearby ? $"played {DescribeViewer(viewerDistance)} decals={placed}" : $"skipped ({DescribeFar(viewerDistance)})")
                    + $"; puddle {puddle}.");
            }
        }

        /// <summary>
        /// #1301: where a death without a body put its blood. Info, without Debug Logging, when its
        /// cause is one the current gib policy gibs, so a playtest log shows a gib death's blood;
        /// every other body-less death (vanilla's Abandoned at each departure among them) stays at
        /// Trace. <c>causeOfDeath</c> is set by KillPlayerClientRpc before this postfix runs.
        /// </summary>
        private static void LogBodilessDeath(PlayerControllerB player, string detail)
        {
            int cause = (int)player.causeOfDeath;
            bool gibCause = BloodFXNet.Policy.AllowsGibFor(cause) && BloodFXGibCauses.IsSupported(cause);
            if (!gibCause && !BloodFXBootstrap.Verbose)
                return;

            string line = $"Death without a body: player='{BloodFXDecalSurfaces.SafeName(player)}' cause={player.causeOfDeath} {detail}";
            if (gibCause)
                BloodFXBootstrap.Log?.LogInfo(LogPrefix + line);
            else
                BloodFXBootstrap.Trace(line);
        }

        // -------------------------------------------------------------- gib deaths

        /// <summary>
        /// Stopwatch ticks the last <see cref="PlayGibBurst"/> spent in its plume, and in the rest of
        /// the burst (the heavy spray with its surface decals, the ring decal spray, the cloud bursts
        /// and mist) (#1301 gib-frame telemetry), read by <see cref="BloodFXGibPieces"/> right after
        /// the call. 0 when the burst skipped (disabled, assets missing, too far).
        /// </summary>
        internal static long LastGibPlumeTicks;
        internal static long LastGibRingTicks;

        /// <summary>
        /// The extra heavy burst and splatter where a gibbed body burst (#1301), on every machine
        /// that shows the outcome, plus the bigger blood cloud (#1301 phase 2): two or three
        /// scaled-up bursts around the origin and one mist when the bundle has it, at most one
        /// cloud per <see cref="BloodFXGibCloudPlan.MinIntervalSeconds"/>. Viewer-gated like every
        /// burst; OnPlayerKilled has already placed the death's own burst and puddle. Its splatter
        /// is a ring around the body (<see cref="SprayPattern.GibRing"/>), so walls and floor take
        /// blood whichever way the body was thrown. One Info line says whether it played; a played
        /// burst adds the ring's line (<see cref="SprayGibRing"/>).
        /// </summary>
        internal static void PlayGibBurst(uint deathId, Vector3 origin, Vector3 direction)
        {
            LastGibPlumeTicks = 0L;
            LastGibRingTicks = 0L;
            bool enabled = BloodFXBootstrap.Enabled?.Value ?? false;
            if (!enabled || !BloodFXAssets.IsAvailable)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    GibLogPrefix + $"Gib death #{deathId} burst skipped ({(enabled ? "assets missing" : "disabled")}).");
                return;
            }

            bool nearby = IsWithinViewerRange(origin, out float viewerDistance);
            BloodFXGibCloud cloud = GibCloud.Next(Time.realtimeSinceStartup, nearby, BloodFXAssets.HasMist, Random.value);
            if (!nearby)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    GibLogPrefix + $"Gib death #{deathId} burst skipped ({DescribeFar(viewerDistance)}) origin={Format(origin)}.");
                return;
            }
            long plumeStart = System.Diagnostics.Stopwatch.GetTimestamp();
            BloodFXGibParticles.Play(origin, direction);
            long burstStart = System.Diagnostics.Stopwatch.GetTimestamp();
            LastGibPlumeTicks = burstStart - plumeStart;

            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
            Vector3 heading = direction.sqrMagnitude > 0.0001f ? direction.normalized : Vector3.zero;

            // 1f: the authored size.
            PlayBurst(origin, heading, Tier.Heavy, intensity, Color.clear, 1f, isGib: true);
            int placed = SprayGibRing(deathId, origin, heading, intensity);

            float multiplier = TierEmission(Tier.Heavy) * intensity;
            for (int i = 0; i < cloud.ExtraBursts; i++)
            {
                BloodFXAssets.PooledParticle burst = BloodFXAssets.TakeBurst();
                burst?.Play(
                    origin + Random.insideUnitSphere * BloodFXGibCloudPlan.MaxOffsetMetres,
                    Quaternion.identity,
                    multiplier,
                    Color.clear,
                    BloodFXGibCloudPlan.ScaleFor(Random.value));
            }

            if (cloud.Mist)
                BloodFXAssets.TakeMist()?.Play(origin, Quaternion.identity, intensity, Color.clear, 1f);
            LastGibRingTicks = System.Diagnostics.Stopwatch.GetTimestamp() - burstStart;

            BloodFXBootstrap.Log?.LogInfo(
                GibLogPrefix + $"Gib death #{deathId} burst played {DescribeViewer(viewerDistance)} decals={placed} "
                + $"origin={Format(origin)} cloudBursts={cloud.ExtraBursts} mist={(cloud.Mist ? "y" : "n")}.");
            LogSurfaceTally(deathId, "ring", RingTally, null);
        }

        /// <summary>
        /// Starts gib death <paramref name="deathId"/>'s decal share (#1301,
        /// <see cref="BloodFXGibDecalShare"/>) at the current 'Max Wall And Floor Blood', before its burst places
        /// anything. Called for every rendered outcome, near or far: its pieces mark where they land
        /// either way.
        /// </summary>
        internal static void OpenGibDecalShare(uint deathId)
        {
            GibShares.Open(deathId, Mathf.Max(0, BloodFXBootstrap.WorldDecalCap?.Value ?? 48));
        }

        /// <summary>
        /// The blood where a Partial, Split or Tear death takes a limb or cuts the body (#1414 S2),
        /// on every machine that shows it: one burst aimed along <paramref name="direction"/> and a
        /// small splatter around it, player-blood coloured. <paramref name="heavy"/> is the waist
        /// of a split body; a single limb is lighter, never the full gib burst. A head crush blasts
        /// through <see cref="PlayHeadBurst"/> instead. Viewer-gated like every burst.
        /// <paramref name="sourceRoot"/> (the corpse) never takes a decal.
        /// </summary>
        internal static void PlayLimbSpurt(Transform sourceRoot, Vector3 origin, Vector3 direction, bool heavy)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return;

            if (!IsWithinViewerRange(origin, out float viewerDistance))
            {
                BloodFXBootstrap.Trace($"limb spurt SKIPPED (far {FormatDistance(viewerDistance)}) origin={Format(origin)}.");
                return;
            }

            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
            Vector3 heading = direction.sqrMagnitude > 0.0001f ? direction.normalized : Vector3.zero;

            // Color.clear: a player bleeds the colour the bundle authored. See BloodFXTint.
            // 1f: the authored size.
            PlayBurst(origin, heading, heavy ? Tier.Heavy : Tier.Medium, intensity, Color.clear, 1f, isGib: true);
            SprayEnvironment(sourceRoot, origin, heading, heavy ? Tier.Medium : Tier.Small, intensity, Color.clear);
        }

        /// <summary>
        /// The head crush's blast (<c>Creature.HeadCrush</c>) at the neck of <paramref name="corpse"/>,
        /// on every machine that shows the crush. The heading is <see cref="BloodFXHeadBurstPlan.Heading"/>:
        /// the death velocity the crush's message carries, else <paramref name="neckOutward"/>. One
        /// burst and one spray thrown in a cone along it, larger, faster and denser than a spurt
        /// (<see cref="BloodFXHeadBurstPlan"/>), with one heavy gore signal for the burst; a mist
        /// ahead of the neck when the bundle has mist; and a heavy splatter along the heading.
        /// Those are viewer-gated like every burst. The death pool that waited under this corpse
        /// (<see cref="OnPlayerKilled"/>) goes down where the thrown blood lands, near or far
        /// (<see cref="PlaceBlastPool"/>). One Info line. The corpse never takes a decal.
        /// </summary>
        internal static void PlayHeadBurst(DeadBodyInfo corpse, Vector3 neck, Vector3 neckOutward, Vector3 deathVelocity)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return;

            Vector3 heading = BloodFXHeadBurstPlan.Heading(deathVelocity, neckOutward);
            string pool = PlaceBlastPool(corpse, neck, heading);

            bool nearby = IsWithinViewerRange(neck, out float viewerDistance);
            int placed = 0;
            if (nearby)
            {
                float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
                float multiplier = TierEmission(Tier.Heavy) * intensity * BloodFXHeadBurstPlan.EmissionMultiplier;

                // Color.clear: a player bleeds the colour the bundle authored. See BloodFXTint.
                BloodFXAssets.PooledParticle burst = BloodFXAssets.TakeBurst();
                if (burst != null)
                {
                    BloodFXGoreSignal.Raise(neck, heading, TierWeight(Tier.Heavy), true, Color.clear);
                    burst.PlayCone(
                        neck, heading, multiplier, Color.clear, BloodFXHeadBurstPlan.SizeScale, BloodFXHeadBurstPlan.StartSpeedMultiplier,
                        BloodFXHeadBurstPlan.ConeHalfAngleDegrees, BloodFXHeadBurstPlan.ConeRadiusMetres);
                }

                BloodFXAssets.TakeSpray()?.PlayCone(
                    neck, heading, multiplier, Color.clear, BloodFXHeadBurstPlan.SizeScale, BloodFXHeadBurstPlan.StartSpeedMultiplier,
                    BloodFXHeadBurstPlan.ConeHalfAngleDegrees, BloodFXHeadBurstPlan.ConeRadiusMetres);
                BloodFXAssets.TakeMist()?.Play(
                    neck + heading * BloodFXHeadBurstPlan.MistLeadMetres, Quaternion.identity, intensity, Color.clear, 1f);
                placed = SprayEnvironment(corpse.transform, neck, heading, Tier.Heavy, intensity, Color.clear);
            }

            BloodFXBootstrap.Log?.LogInfo(
                GibLogPrefix + $"Head burst of slot {corpse.playerObjectId} "
                + (nearby ? $"played {DescribeViewer(viewerDistance)} decals={placed}" : $"skipped ({DescribeFar(viewerDistance)})")
                + $" neck={Format(neck)} heading={Format(heading)} "
                + $"from={(BloodFXHeadBurstPlan.HeadsAlongVelocity(deathVelocity) ? "death velocity" : "neck")} "
                + $"speed={deathVelocity.magnitude:0.##} pool={pool}.");
        }

        /// <summary>
        /// Puts down the death pool that waited under <paramref name="corpse"/> for its blast, where
        /// the thrown blood lands: <see cref="BloodFXHeadBurstPlan.LandingProbe"/> ahead of the neck,
        /// pulled short of a wall between the two (<see cref="PullShortOfWall"/>), then the floor
        /// straight below with the death pool's mask and reach; the kill-time spot when that finds
        /// no floor. What it did, for the Info line.
        /// </summary>
        private static string PlaceBlastPool(DeadBodyInfo corpse, Vector3 neck, Vector3 heading)
        {
            int slot = corpse.playerObjectId;
            int id = corpse.GetInstanceID();
            if (!DeferredPools.Take(slot, id, out BloodFXDeathPool held))
                return "none waited";

            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : ~0;
            Vector3 probe = BloodFXHeadBurstPlan.LandingProbe(neck, heading);
            PullShortOfWall(neck, ref probe, mask);
            bool landed = Physics.Raycast(probe, Vector3.down, out _hit, DeathPoolProbeReach, mask, QueryTriggerInteraction.Ignore);
            if (landed)
                held = held.At(BloodFXRigidFrame.ToLocal(ShipFrame(held.Aboard), _hit.point), _hit.normal);

            if (!PlaceWaitedPool(slot, id, held, out string outcome))
                return outcome;

            return (landed ? "landed at " : "no floor ahead, at the kill spot ") + outcome;
        }

        /// <summary>
        /// After a GibPartial message was shown on <paramref name="corpse"/>: the pool that waited
        /// under that corpse, when no blast took it, goes down at its kill-time spot. Only messages
        /// of the slot's current death reach here: the queue's drain drops the others first, in the
        /// same tick. A message shown on another corpse of the slot takes nothing.
        /// </summary>
        internal static void ReleaseDeferredPool(DeadBodyInfo corpse)
        {
            if (DeferredPools.Count == 0 || corpse == null)
                return;

            int slot = corpse.playerObjectId;
            int id = corpse.GetInstanceID();
            if (!DeferredPools.Take(slot, id, out BloodFXDeathPool held))
                return;

            bool placed = PlaceWaitedPool(slot, id, held, out string outcome);
            BloodFXBootstrap.Trace(
                $"death pool of slot {slot} {(placed ? "placed at " : "")}{outcome}: a gib message was shown on its corpse without a head burst.");
        }

        /// <summary>
        /// A live GibPartial message of <paramref name="slot"/>'s death <paramref name="death"/> was
        /// queued here: that death's waiting pool now waits for its outcome.
        /// </summary>
        internal static void NoteQueuedGibMessage(int slot, int death)
        {
            if (DeferredPools.Count > 0)
                DeferredPools.NoteQueued(slot, death, Time.realtimeSinceStartupAsDouble);
        }

        /// <summary>
        /// A live GibPartial message of <paramref name="slot"/>'s death <paramref name="death"/> left
        /// the queue without a ready ragdoll: that death's waiting pool goes down at its kill-time spot.
        /// </summary>
        internal static void ReleaseUnshownPool(int slot, int death)
        {
            if (DeferredPools.Count == 0 || !DeferredPools.Release(slot, death, out BloodFXWaitingPool waited))
                return;

            bool placed = PlaceWaitedPool(waited.Slot, waited.Corpse, waited.Pool, out string outcome);
            BloodFXBootstrap.Trace(
                $"death pool of slot {slot} {(placed ? "placed at " : "")}{outcome}: its gib message found no ready ragdoll.");
        }

        /// <summary>
        /// Each frame from the Partial network's tick: a death pool whose wait ran out goes down at
        /// its kill-time spot, <see cref="BloodFXHeadBurstPlan.MessageWaitSeconds"/> with no message
        /// of its slot queued, <see cref="BloodFXHeadBurstPlan.PoolWaitSeconds"/> once one is.
        /// Returns at once while none waits.
        /// </summary>
        internal static void TickDeferredPools()
        {
            if (DeferredPools.Count == 0)
                return;

            DeferredPools.Expire(Time.realtimeSinceStartupAsDouble, ExpiredPools);
            for (int i = 0; i < ExpiredPools.Count; i++)
            {
                BloodFXWaitingPool waited = ExpiredPools[i];
                bool placed = PlaceWaitedPool(waited.Slot, waited.Corpse, waited.Pool, out string outcome);
                BloodFXBootstrap.Trace(
                    $"death pool of slot {waited.Slot} {(placed ? "placed at " : "")}{outcome}: "
                    + (waited.MessageQueued
                        ? $"its gib message showed nothing within {BloodFXHeadBurstPlan.PoolWaitSeconds:0.#}s."
                        : $"no head crush message within {BloodFXHeadBurstPlan.MessageWaitSeconds:0.#}s."));
            }

            ExpiredPools.Clear();
        }

        /// <summary>
        /// The one way a pool that waited for a head burst goes down: only while its death is still
        /// the player's current one (<see cref="BloodFXHeadBurstPlan.IsCurrentDeath"/>); a player alive
        /// again, or dead again as another corpse, drops it. <paramref name="held"/>'s point is
        /// ship-local when it rides the ship. True when placed, with <paramref name="outcome"/> the
        /// world point; otherwise why not.
        /// </summary>
        private static bool PlaceWaitedPool(int slot, int corpse, in BloodFXDeathPool held, out string outcome)
        {
            PlayerControllerB player = BloodFXGibPartialNetwork.PlayerAt(slot);
            DeadBodyInfo current = player != null ? player.deadBody : null;
            if (player == null || !BloodFXHeadBurstPlan.IsCurrentDeath(player.isPlayerDead, current != null ? current.GetInstanceID() : 0, corpse))
            {
                outcome = "dropped (the player is alive again or died again)";
                return false;
            }

            BloodFXDeathPool pool = held.At(BloodFXRigidFrame.ToWorld(ShipFrame(held.Aboard), held.Point), held.Normal);
            if (!PlaceDeathPool(DeathPoolPrefab(out string skipped), pool))
            {
                outcome = $"skipped ({skipped})";
                return false;
            }

            outcome = Format(pool.Point);
            return true;
        }

        /// <summary>Round clear and session reset: every death pool waiting for a head burst is dropped unplaced.</summary>
        internal static void ClearDeferredPools()
        {
            DeferredPools.Clear();
        }

        /// <summary>
        /// The gib burst's ring splatter (#1301), at most the tier budget and never past the death's
        /// decal share, with every ray counted into <see cref="RingTally"/> for the ring's Info line.
        /// </summary>
        private static int SprayGibRing(uint deathId, Vector3 origin, Vector3 heading, float intensity)
        {
            RingTally.Reset();
            int placed = SprayEnvironment(
                null, origin, heading, Tier.Heavy, intensity, Color.clear, SprayPattern.GibRing,
                GibShares.Available(deathId, BloodFXGibDecalKind.Burst), RingTally);
            for (int i = 0; i < placed; i++)
                GibShares.TryTake(deathId, BloodFXGibDecalKind.Burst);

            return placed;
        }

        /// <summary>
        /// A blast gib death's wall splatter (#1301), after its burst: the rays of
        /// <see cref="BloodFXGibWallPass.Plan"/> from the blast origin, weighted the way the gore flew,
        /// with wall decals only (floors are the ring's) up to <see cref="BloodFXGibWallPass.DecalBudget"/>
        /// and the death's decal share. The same gates as <see cref="PlayGibBurst"/>, which already
        /// logs a skipped burst; one Info line when it ran. Each height's rays start where
        /// <see cref="WallPassStart"/> says, never behind a wall next to the body.
        /// <paramref name="burstOrigin"/> is the burst's (for the viewer gate), the rest are world
        /// positions and the blast direction.
        /// </summary>
        internal static void PlayGibWallPass(
            uint deathId, uint seed, Vector3 burstOrigin, Vector3 feet, Vector3 blastOrigin, Vector3 heading)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return;
            if (!IsWithinViewerRange(burstOrigin, out _))
                return;

            bool outward = BloodFXGibWallPass.Plan(seed, ToGib(feet), ToGib(blastOrigin), ToGib(heading), WallRays);
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : ~0;
            int clamped = 0;
            Vector3 lowStart = WallPassStart(feet, BloodFXGibWallPass.LowHeight, mask, ref clamped);
            Vector3 highStart = WallPassStart(feet, BloodFXGibWallPass.HighHeight, mask, ref clamped);

            WallTally.Reset();
            WallTally.Budget = Mathf.Min(BloodFXGibWallPass.DecalBudget, GibShares.Available(deathId, BloodFXGibDecalKind.Burst));
            int placed = 0;
            for (int i = 0; i < WallRays.Length && placed < WallTally.Budget; i++)
            {
                Vector3 from = WallRays[i].Height == BloodFXGibWallPass.LowHeight ? lowStart : highStart;
                Vector3 direction = ToVector(WallRays[i].Direction);
                WallTally.Rays++;
                if (!Physics.Raycast(from, direction, out _hit, BloodFXGibWallPass.ReachMetres, mask, QueryTriggerInteraction.Ignore))
                {
                    CountMiss(WallTally, from, direction, BloodFXGibWallPass.ReachMetres);
                    continue;
                }

                bool floor = !BloodFXGibWallPass.IsWallNormal(_hit.normal.y);
                WallTally.CountHit(floor);
                if (floor)
                    continue;

                Collider hitCollider = _hit.collider;
                if (IsRejectedSurface(hitCollider, null, out string rejectReason))
                {
                    WallTally.CountRejected(false, hitCollider, rejectReason);
                    continue;
                }

                if (!SpawnSurfaceDecal(_hit.point, _hit.normal, Tier.Heavy, Color.clear))
                    continue;

                placed++;
                GibShares.TryTake(deathId, BloodFXGibDecalKind.Burst);
                BloodFXDecalSurfaces.SurfaceRepair repair =
                    BloodFXDecalSurfaces.EnsureSurfaceReceivesDecals(hitCollider, _hit.point, _hit.triangleIndex, null);
                WallTally.CountPlaced(false, hitCollider, repair);
            }

            LogSurfaceTally(deathId, "walls", WallTally, WallPassLeads[(outward ? 3 : 0) + clamped]);
        }

        /// <summary>
        /// Where the wall pass rays at <paramref name="height"/> above the feet start (#1301): their
        /// planned origin above the blast origin, which may lie up to a metre from the body, pulled
        /// short of a wall between it and the point that high above the feet
        /// (<see cref="PullShortOfWall"/>), so the rays cannot start inside or behind it and paint
        /// the next room. <paramref name="clamped"/> counts the heights moved.
        /// </summary>
        private static Vector3 WallPassStart(Vector3 feet, float height, int mask, ref int clamped)
        {
            var body = new Vector3(feet.x, feet.y + height, feet.z);
            Vector3 planned = body;
            for (int i = 0; i < WallRays.Length; i++)
            {
                if (WallRays[i].Height == height)
                {
                    planned = ToVector(WallRays[i].Origin);
                    break;
                }
            }

            if (PullShortOfWall(body, ref planned, mask))
                clamped++;
            return planned;
        }

        /// <summary>
        /// Leaves <paramref name="to"/> as it is unless a wall (<paramref name="mask"/>, triggers
        /// ignored) stands between <paramref name="from"/> and it; then moves it
        /// <see cref="WallStartPullback"/> short of that wall toward <paramref name="from"/> (to
        /// <paramref name="from"/> itself when the wall is closer). One Linecast; true when it moved.
        /// </summary>
        private static bool PullShortOfWall(Vector3 from, ref Vector3 to, int mask)
        {
            if (!Physics.Linecast(from, to, out RaycastHit wall, mask, QueryTriggerInteraction.Ignore))
                return false;

            Vector3 back = from - wall.point;
            float distance = back.magnitude;
            to = distance > WallStartPullback ? wall.point + back * (WallStartPullback / distance) : from;
            return true;
        }

        /// <summary>
        /// One blood mark where a gib piece of death <paramref name="deathId"/> first touched the
        /// world (#1301), in the world decal FIFO and the death's decal share. A floor-like or
        /// ceiling contact (<see cref="BloodFXGibWallPass.ClassifyContact"/>) probes straight down
        /// from just above <paramref name="contactPoint"/> for a floor spot; a wall contact leaves a
        /// smaller smear (<see cref="PlaceGibWallSmear"/>). Both use the splatter mask and refuse
        /// players, enemies and items; floor spots never take the share's wall reserve.
        /// </summary>
        internal static bool PlaceGibImpactSpot(uint deathId, Vector3 contactPoint, Vector3 contactNormal)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return false;

            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : ~0;
            if (BloodFXGibWallPass.ClassifyContact(contactNormal.y) == BloodFXGibContactSurface.Wall)
                return PlaceGibWallSmear(deathId, contactPoint, contactNormal, mask);

            Vector3 probe = contactPoint + Vector3.up * GibSpotProbeLift;
            if (!Physics.Raycast(probe, Vector3.down, out _hit, GibSpotProbeDistance, mask, QueryTriggerInteraction.Ignore))
                return false;
            if (BloodFXGibWallPass.ClassifyContact(_hit.normal.y) != BloodFXGibContactSurface.Floor
                || IsRejectedSurface(_hit.collider, null, out _))
                return false;

            GameObject prefab = BloodFXAssets.SpotsPrefab;
            if (prefab == null || !GibShares.TryTake(deathId, BloodFXGibDecalKind.FloorSpot))
                return false;

            Quaternion rotation = ProjectAlong(-_hit.normal) * Quaternion.AngleAxis(Random.Range(0f, 360f), Vector3.forward);
            Vector3 spot = _hit.point + _hit.normal * SurfaceOffset;
            GameObject instance = BloodFXDecalBank.Rent(prefab, spot, rotation, WorldDecalParent(_hit.point));
            float size = Random.Range(GibSpotMinSize, GibSpotMaxSize);
            ApplyProjectorScale(instance, size, size * 0.5f, WorldDecalFrontMargin);
            BloodFXDecalRegistry.RegisterWorldDecal(instance);
            BloodFXDecalSurfaces.EnsureSurfaceReceivesDecals(_hit.collider, _hit.point, _hit.triangleIndex, null);
            return true;
        }

        /// <summary>
        /// A gib piece's wall smear (#1301): probes from <see cref="GibSpotProbeLift"/> off the wall
        /// back along <paramref name="contactNormal"/> to find the wall with the splatter mask, then
        /// projects a spot <see cref="GibSmearScale"/> of the floor spot's size into it along the hit
        /// normal. The death's first smear writes one Info line naming the wall and its decal state.
        /// </summary>
        private static bool PlaceGibWallSmear(uint deathId, Vector3 contactPoint, Vector3 contactNormal, int mask)
        {
            Vector3 normal = contactNormal.normalized;
            Vector3 probe = contactPoint + normal * GibSpotProbeLift;
            if (!Physics.Raycast(probe, -normal, out _hit, GibSpotProbeDistance, mask, QueryTriggerInteraction.Ignore))
                return false;

            Collider hitCollider = _hit.collider;
            if (BloodFXGibWallPass.ClassifyContact(_hit.normal.y) != BloodFXGibContactSurface.Wall
                || IsRejectedSurface(hitCollider, null, out _))
                return false;

            GameObject prefab = BloodFXAssets.SpotsPrefab;
            if (prefab == null || !GibShares.TryTake(deathId, BloodFXGibDecalKind.WallSmear))
                return false;

            Vector3 point = _hit.point;
            Quaternion rotation = ProjectAlong(-_hit.normal) * Quaternion.AngleAxis(Random.Range(0f, 360f), Vector3.forward);
            GameObject instance = BloodFXDecalBank.Rent(prefab, point + _hit.normal * SurfaceOffset, rotation, WorldDecalParent(point));
            float size = Random.Range(GibSpotMinSize, GibSpotMaxSize) * GibSmearScale;
            ApplyProjectorScale(instance, size, size * 0.5f, WorldDecalFrontMargin);
            BloodFXDecalRegistry.RegisterWorldDecal(instance);
            BloodFXDecalSurfaces.SurfaceRepair repair =
                BloodFXDecalSurfaces.EnsureSurfaceReceivesDecals(hitCollider, point, _hit.triangleIndex, null);

            if (GibShares.Count(deathId, BloodFXGibDecalKind.WallSmear) == 1)
            {
                StringBuilder line = TallyLine;
                line.Length = 0;
                line.Append(GibLogPrefix).Append("Gib death #").Append(deathId).Append(" first wall smear: ");
                AppendWallHit(line, new WallHit(hitCollider, null, repair));
                line.Append(" at ").Append(Format(point)).Append(" size=").Append(size.ToString("0.##"))
                    .Append("m share=").Append(GibShares.Used(deathId)).Append('/').Append(GibShares.Share(deathId)).Append('.');
                BloodFXBootstrap.Log?.LogInfo(line.ToString());
            }

            return true;
        }

        /// <summary>
        /// A gib splatter ray that hit nothing under the splatter mask: counted as a miss, and as
        /// mask-blocked when the same ray against every layer but the gib pieces' own does hit
        /// something in reach (the first such collider is kept for the Info line).
        /// </summary>
        private static void CountMiss(SurfaceTally tally, Vector3 origin, Vector3 direction, float reach)
        {
            tally.Misses++;
            if (!Physics.Raycast(origin, direction, out RaycastHit blocked, reach, ~(1 << BloodFXGibPieces.GibLayer), QueryTriggerInteraction.Ignore))
                return;

            tally.MaskBlocked++;
            if (tally.FirstBlocked == null)
                tally.FirstBlocked = blocked.collider;
        }

        /// <summary>One Info line for a gib splatter pass (#1301): every counter of <paramref name="tally"/> and its first wall hits.</summary>
        private static void LogSurfaceTally(uint deathId, string pass, SurfaceTally tally, string lead)
        {
            StringBuilder line = TallyLine;
            line.Length = 0;
            line.Append(GibLogPrefix).Append("Gib death #").Append(deathId).Append(' ').Append(pass).Append(": ");
            if (lead != null)
                line.Append(lead).Append(' ');

            line.Append("rays=").Append(tally.Rays)
                .Append(" floorHits=").Append(tally.FloorHits)
                .Append(" wallHits=").Append(tally.WallHits)
                .Append(" miss=").Append(tally.Misses)
                .Append(" maskBlocked=").Append(tally.MaskBlocked)
                .Append(" rejected=").Append(tally.Rejected)
                .Append(" noReceive=").Append(tally.NoReceive)
                .Append(" placedFloor=").Append(tally.PlacedFloor)
                .Append(" placedWall=").Append(tally.PlacedWall)
                .Append(" budget=").Append(tally.Budget)
                .Append(" share=").Append(GibShares.Used(deathId)).Append('/').Append(GibShares.Share(deathId));

            if (tally.FirstBlocked != null)
            {
                line.Append(" firstBlocked='").Append(tally.FirstBlocked.name).Append("' ");
                AppendLayer(line, tally.FirstBlocked.gameObject.layer);
            }

            line.Append(" walls=[");
            for (int i = 0; i < tally.DetailCount; i++)
            {
                if (i > 0)
                    line.Append("; ");
                AppendWallHit(line, tally.Details[i]);
            }

            line.Append("].");
            BloodFXBootstrap.Log?.LogInfo(line.ToString());
        }

        private static void AppendWallHit(StringBuilder line, in WallHit hit)
        {
            Collider collider = hit.Collider;
            line.Append('\'').Append(collider != null ? collider.name : "<gone>").Append("' ");
            AppendLayer(line, collider != null ? collider.gameObject.layer : -1);
            if (hit.Rejected != null)
            {
                line.Append(" rejected=").Append(hit.Rejected);
                return;
            }

            BloodFXDecalSurfaces.SurfaceRepair repair = hit.Repair;
            line.Append(" renderer=").Append(BloodFXDecalSurfaces.Describe(repair.Source));
            if (repair.Material != null)
                line.Append(" mat='").Append(repair.Material.name).Append(repair.HitMaterial ? "'(hit)" : "'(best)");
            line.Append(" state=").Append(BloodFXDecalSurfaces.Describe(repair.State));
        }

        private static void AppendLayer(StringBuilder line, int layer)
        {
            line.Append("layer=").Append(layer);
            if (layer >= 0)
                line.Append('(').Append(LayerMask.LayerToName(layer)).Append(')');
        }

        private static BloodFXGibVec3 ToGib(Vector3 value)
        {
            return new BloodFXGibVec3(value.x, value.y, value.z);
        }

        private static Vector3 ToVector(in BloodFXGibVec3 value)
        {
            return new Vector3(value.X, value.Y, value.Z);
        }

        /// <summary>
        /// What one gib splatter pass met (#1301), for its Info line. Hits split into floor (normal
        /// up more than <see cref="BloodFXGibWallPass.MaxWallNormalUp"/>) and wall; misses count every
        /// ray the mask let through, maskBlocked those of them an all-layer ray would have hit;
        /// noReceive counts placed decals whose surface cannot show them
        /// (<see cref="BloodFXDecalSurfaces.SurfaceRepair.Receives"/>), terrain hits excluded. The first
        /// <see cref="MaxDetails"/> wall hits, placed or rejected, are kept. Made once and reused, so
        /// counting allocates nothing.
        /// </summary>
        private sealed class SurfaceTally
        {
            internal const int MaxDetails = 3;

            internal readonly WallHit[] Details = new WallHit[MaxDetails];
            internal int Rays;
            internal int FloorHits;
            internal int WallHits;
            internal int Misses;
            internal int MaskBlocked;
            internal int Rejected;
            internal int NoReceive;
            internal int PlacedFloor;
            internal int PlacedWall;
            internal int Budget;
            internal int DetailCount;
            internal Collider FirstBlocked;

            internal void Reset()
            {
                Rays = 0;
                FloorHits = 0;
                WallHits = 0;
                Misses = 0;
                MaskBlocked = 0;
                Rejected = 0;
                NoReceive = 0;
                PlacedFloor = 0;
                PlacedWall = 0;
                Budget = 0;
                DetailCount = 0;
                FirstBlocked = null;
                for (int i = 0; i < MaxDetails; i++)
                    Details[i] = default;
            }

            internal void CountHit(bool floor)
            {
                if (floor)
                    FloorHits++;
                else
                    WallHits++;
            }

            internal void CountRejected(bool floor, Collider collider, string reason)
            {
                Rejected++;
                if (!floor)
                    AddWall(new WallHit(collider, reason, default));
            }

            internal void CountPlaced(bool floor, Collider collider, in BloodFXDecalSurfaces.SurfaceRepair repair)
            {
                if (floor)
                    PlacedFloor++;
                else
                    PlacedWall++;

                if (!repair.Receives && repair.Source != BloodFXDecalSurfaces.SurfaceSource.Terrain)
                    NoReceive++;
                if (!floor)
                    AddWall(new WallHit(collider, null, repair));
            }

            private void AddWall(in WallHit hit)
            {
                if (DetailCount < MaxDetails)
                    Details[DetailCount++] = hit;
            }
        }

        /// <summary>One wall hit of a gib splatter pass: rejected (with the reason) or placed (with its surface).</summary>
        private readonly struct WallHit
        {
            internal readonly Collider Collider;
            internal readonly string Rejected;
            internal readonly BloodFXDecalSurfaces.SurfaceRepair Repair;

            internal WallHit(Collider collider, string rejected, in BloodFXDecalSurfaces.SurfaceRepair repair)
            {
                Collider = collider;
                Rejected = rejected;
                Repair = repair;
            }
        }

        // -------------------------------------------------------------- creatures

        /// <summary>
        /// A creature bled at a known point (#120). Called from Y4NGZUpgrades through
        /// <see cref="BloodFXCreatureBlood"/>; nothing in this plugin raises it.
        ///
        /// <b>Two gates, not one, and they are deliberately different widths.</b> The player path
        /// runs burst and splatter behind a single interval because a player is hit a few times a
        /// minute. A creature is hit twelve times a second by a rifle, and the two halves of the
        /// effect have nothing like the same cost: the particle burst is a round-robin pool that
        /// never allocates, while every splatter ray that lands mints a decal against a 48-decal
        /// round-long cap. So the burst runs at the duplicate-suppression floor — responsive, which
        /// is the entire point of the effect — and only the decals answer to the configured
        /// events-per-second limit. Tying them together would either make sustained fire
        /// unresponsive or let one magazine churn the whole world cap.
        ///
        /// <paramref name="contacts"/> is how many separate impacts this one event stands for: the
        /// caller coalesces a shotgun's pellets into a single bleed rather than eight, and a blast
        /// that put five pellets in should read heavier than one rifle round.
        /// </summary>
        internal static bool OnCreatureBled(
            int creatureKey, Vector3 origin, Vector3 direction, Color tint, int contacts, float scale)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return false;

            // Creature hits resolve on every client, exactly like damage RPCs, so the same reasoning
            // that gates player blood by distance applies unchanged: blood placed across the moon
            // spends slots in the cap and evicts the blood in the room you are standing in.
            if (!IsWithinViewerRange(origin, out float viewerDistance))
            {
                BloodFXBootstrap.Trace(
                    $"creature bleed SKIPPED (far {FormatDistance(viewerDistance)}) key={creatureKey}.");
                return false;
            }

            float now = Time.realtimeSinceStartup;
            bool burst = !LastCreatureBurst.TryGetValue(creatureKey, out float lastBurst)
                         || now - lastBurst >= DuplicateSuppressionSeconds;
            float sprayInterval = ResolveMinimumHitInterval();
            bool spray = !LastCreatureSpray.TryGetValue(creatureKey, out float lastSpray)
                         || now - lastSpray >= sprayInterval;

            if (!burst && !spray)
            {
                BloodFXBootstrap.Trace($"creature bleed SUPPRESSED (both gates) key={creatureKey}.");
                return false;
            }

            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
            Tier tier = contacts >= HeavyContactCount ? Tier.Heavy : Tier.Medium;
            Vector3 travel = direction.sqrMagnitude > 0.0001f ? direction.normalized : Vector3.zero;

            if (burst)
            {
                LastCreatureBurst[creatureKey] = now;
                PlayBurst(origin, travel, tier, intensity, tint, scale);
            }

            int placed = 0;
            if (spray)
            {
                LastCreatureSpray[creatureKey] = now;
                // No source root: IsRejectedSurface refuses every EnemyAI outright, so the creature
                // that is bleeding — and every other one nearby — is already excluded.
                placed = SprayEnvironment(null, origin, travel, tier, intensity, tint);
            }

            BloodFXBootstrap.Trace(
                $"creature bleed key={creatureKey} tier={tier} contacts={contacts} scale={scale:0.##} "
                + $"tint=({tint.r:0.##},{tint.g:0.##},{tint.b:0.##},{tint.a:0.##}) "
                + $"burst={(burst ? "y" : "gated")} spray={(spray ? "y" : "gated")} decals={placed} "
                + $"origin={Format(origin)} viewerDist={FormatDistance(viewerDistance)}.");

            return burst || placed > 0;
        }

        /// <summary>Coalesced impacts at or above this many read as a heavy wound — one shotgun
        /// blast rather than one rifle round.</summary>
        private const int HeavyContactCount = 3;

        /// <summary>
        /// Directional wall/floor blood splatter for a surface impact, called client-locally
        /// through <see cref="BloodFXCreatureBlood.PlayImpactSplatter"/>. Paints a primary HDRP
        /// decal on the struck surface plus a velocity-biased fan of satellite splatters (calling
        /// <see cref="BloodFXDecalSurfaces.EnsureSurfaceReceivesDecals"/> on every hit so interior
        /// walls receive decals), and plays an outward impact blood burst and directional spray.
        /// Respects master toggle, bundle availability, viewer distance, world decal cap, intensity
        /// multiplier and a bounded per-key rate gate. Sends nothing over the network.
        /// </summary>
        internal static bool OnImpactSplatter(
            int key, Vector3 point, Vector3 surfaceNormal, Vector3 impactVelocity, float scale)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false) || !BloodFXAssets.IsAvailable)
                return false;

            if (!BloodFXImpactSplatterPlan.TryPrepare(
                    ToGib(point), ToGib(surfaceNormal), ToGib(impactVelocity), scale, out BloodFXImpactSplatterInputs prepared))
            {
                BloodFXBootstrap.Trace(
                    $"impact splatter REFUSED (invalid inputs) key={key} point={Format(point)} normal={Format(surfaceNormal)} vel={Format(impactVelocity)}.");
                return false;
            }

            if (!IsWithinViewerRange(point, out float viewerDistance))
            {
                BloodFXBootstrap.Trace(
                    $"impact splatter SKIPPED (far {FormatDistance(viewerDistance)}) key={key} point={Format(point)}.");
                return false;
            }

            if (!ImpactSplatterGate.TryAccept(key, Time.realtimeSinceStartupAsDouble, ResolveMinimumHitInterval()))
            {
                BloodFXBootstrap.Trace($"impact splatter SUPPRESSED (rate limited) key={key}.");
                return false;
            }

            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
            Vector3 normal = ToVector(prepared.Normal);
            Vector3 sprayDirection = ToVector(prepared.SprayDirection);
            Vector3 particleOrigin = point + normal * BloodFXImpactSplatterPlan.ParticleStandOff;

            // Color.clear: authored human blood red; PlayBurst also raises BloodFXGoreSignal.
            PlayBurst(particleOrigin, sprayDirection, Tier.Heavy, intensity, Color.clear, prepared.Scale);

            int cap = Mathf.Max(0, BloodFXBootstrap.WorldDecalCap?.Value ?? 48);
            int budget = BloodFXImpactSplatterPlan.DecalBudget(intensity, cap);
            int placed = 0;
            bool verbose = BloodFXBootstrap.Verbose;
            if (verbose)
                Diagnostics.Length = 0;

            if (budget > 0)
            {
                int mask = StartOfRound.Instance != null
                    ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                    : ~0;

                // Primary impact mark straight back onto the struck wall or floor.
                Vector3 primaryStart = point + normal * BloodFXImpactSplatterPlan.ProbeStandOff;
                PullShortOfWall(point + normal * SurfaceOffset, ref primaryStart, mask);
                if (Physics.Raycast(primaryStart, -normal, out _hit, BloodFXImpactSplatterPlan.ProbeReach, mask, QueryTriggerInteraction.Ignore)
                    && Vector3.Dot(_hit.normal, normal) >= BloodFXImpactSplatterPlan.MinHitNormalAlignment
                    && !IsRejectedSurface(_hit.collider, null, out _))
                {
                    if (SpawnImpactSurfaceDecal(_hit.point, _hit.normal, prepared.Scale, primary: true))
                    {
                        placed++;
                        BloodFXDecalSurfaces.EnsureSurfaceReceivesDecals(
                            _hit.collider, _hit.point, _hit.triangleIndex, verbose ? Diagnostics : null);
                    }
                }

                // Directional fan of satellite splatter decals (plus floor splash under a wall slam).
                if (placed < budget)
                {
                    Vector3 fanOrigin = point + normal * BloodFXImpactSplatterPlan.FanStandOff;
                    PullShortOfWall(point + normal * SurfaceOffset, ref fanOrigin, mask);
                    uint seed = unchecked((uint)key * 0x9E3779B9u ^ (uint)Time.frameCount * 0x85EBCA6Bu ^ (uint)Random.Range(1, int.MaxValue));
                    BloodFXImpactSplatterPlan.PlanFanRays(prepared, seed, ImpactFanRays);

                    for (int i = 0; i < BloodFXImpactSplatterPlan.FanRayCount && placed < budget; i++)
                    {
                        Vector3 rayDirection = ToVector(ImpactFanRays[i]);
                        if (!Physics.Raycast(fanOrigin, rayDirection, out _hit, BloodFXImpactSplatterPlan.FanReach, mask, QueryTriggerInteraction.Ignore))
                            continue;

                        if (IsRejectedSurface(_hit.collider, null, out _))
                            continue;

                        if (!SpawnImpactSurfaceDecal(_hit.point, _hit.normal, prepared.Scale, primary: false))
                            continue;

                        placed++;
                        BloodFXDecalSurfaces.EnsureSurfaceReceivesDecals(
                            _hit.collider, _hit.point, _hit.triangleIndex, verbose ? Diagnostics : null);
                    }
                }
            }

            BloodFXBootstrap.Trace(
                $"impact splatter key={key} point={Format(point)} normal={Format(normal)} speed={impactVelocity.magnitude:0.##} "
                + $"glancing={(prepared.HasTangent ? "y" : "n")} scale={prepared.Scale:0.##} decals={placed}/{budget} "
                + $"viewerDist={FormatDistance(viewerDistance)}"
                + (verbose && Diagnostics.Length > 0 ? " ->" + Diagnostics : string.Empty) + ".");

            return true;
        }

        private static bool SpawnImpactSurfaceDecal(Vector3 point, Vector3 normal, float scale, bool primary)
        {
            bool useSpots = !primary && Random.value < 0.3f;
            GameObject prefab = useSpots ? BloodFXAssets.SpotsPrefab : BloodFXAssets.WallPrefab;
            prefab = prefab != null ? prefab : (useSpots ? BloodFXAssets.WallPrefab : BloodFXAssets.SpotsPrefab);
            if (prefab == null)
                return false;

            Quaternion rotation = ProjectAlong(-normal) * Quaternion.AngleAxis(Random.Range(0f, 360f), Vector3.forward);
            GameObject instance = BloodFXDecalBank.Rent(
                prefab,
                point + normal * SurfaceOffset,
                rotation,
                WorldDecalParent(point));

            float rawSize = primary
                ? Random.Range(0.95f, 1.45f) * scale
                : (useSpots ? Random.Range(0.45f, 1.15f) : Random.Range(0.65f, 1.35f)) * scale;
            float size = BloodFXImpactSplatterPlan.ClampDecalSize(rawSize);
            ApplyProjectorScale(instance, size, size * 0.5f, WorldDecalFrontMargin);
            BloodFXDecalRegistry.RegisterWorldDecal(instance);
            return true;
        }

        // ------------------------------------------------------------- finisher gore

        /// <summary>
        /// Whether a sustained wound chute (#322) can run at all. Callers that own a fallback
        /// presentation check this BEFORE starting one, so a disabled system or a missing bundle
        /// degrades to their fallback rather than to no gore at all.
        /// </summary>
        public static bool FinisherGoreReady =>
            (BloodFXBootstrap.Enabled?.Value ?? false) && BloodFXAssets.IsAvailable;

        /// <summary>
        /// Open a blood chute at a wound that will keep moving for the length of a cut (#322).
        /// <paramref name="key"/> owns the chute — pass a stable id (the attacker's instance id) and
        /// hand the same one to <see cref="EndFinisherGore"/>. <paramref name="sourceRoot"/> is
        /// excluded from environment splatter so the chute cannot paint the body it is pouring out
        /// of; <paramref name="pose"/> is re-asked every pulse so the wound tracks the pair.
        /// </summary>
        public static bool BeginFinisherGore(
            int key,
            Transform sourceRoot,
            BloodFXWoundPose pose,
            in BloodFXFinisherTargets targets,
            float scale,
            string label)
        {
            if (!FinisherGoreReady)
            {
                BloodFXBootstrap.Trace($"finisher gore UNAVAILABLE key={key} label='{label}'.");
                return false;
            }

            return BloodFXFinisherGore.Begin(key, sourceRoot, pose, in targets, scale, label);
        }

        /// <summary>Close the chute owned by <paramref name="key"/>. Safe to call when none is open.</summary>
        public static void EndFinisherGore(int key, string reason)
        {
            BloodFXFinisherGore.End(key, reason);
        }

        /// <summary>
        /// One beat of a running chute. Called from <see cref="BloodFXFinisherGore"/> only.
        ///
        /// The burst runs at <see cref="Tier.Heavy"/> (a chainsaw through a torso is the heaviest
        /// wound this system presents) while the splatter runs a tier down and only on the pulses the
        /// driver budgeted for: emission is a free round-robin replay, decals are not.
        /// </summary>
        internal static void EmitFinisherPulse(
            Transform sourceRoot,
            Vector3 origin,
            Vector3 direction,
            float scale,
            bool placeDecals,
            bool emitFallbackParticles,
            in BloodFXFinisherTargets targets)
        {
            if (!FinisherGoreReady)
                return;

            bool nearby = IsWithinViewerRange(origin, out float viewerDistance);
            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);

            // Burst and environment paint are momentary presentation, so they stay viewer-gated.
            // Body paint persists on a moving victim and must be there if that body later enters view.
            int environmentPlaced = 0;
            if (nearby)
            {
                // A manifest chute owns the continuous particles. Legacy manifests retain the
                // established pooled burst + directional spray fallback with no hardcoded name.
                // #1789: either way the pulse raises the gore signal once, inside PlayBurst or here.
                if (emitFallbackParticles)
                    PlayBurst(origin, direction, Tier.Heavy, intensity, Color.clear, scale);
                else
                    BloodFXGoreSignal.Raise(origin, direction, TierWeight(Tier.Heavy), false, Color.clear);
                if (placeDecals)
                {
                    environmentPlaced = SprayEnvironment(
                        sourceRoot,
                        origin,
                        direction,
                        Tier.Medium,
                        intensity,
                        Color.clear);
                }
            }

            int bodyPlaced = placeDecals
                ? PlaceFinisherBodyDecal(in targets, origin, direction)
                : 0;

            BloodFXBootstrap.Trace(
                $"finisher gore pulse origin={Format(origin)} dir={Format(direction)} scale={scale:0.##} "
                + $"particles={(nearby
                    ? (emitFallbackParticles ? "burst-spray-fallback" : "dedicated-chute")
                    : "far")} "
                + $"environmentDecals={(placeDecals ? environmentPlaced.ToString() : "budgeted-out")} "
                + $"bodyDecals={(placeDecals ? bodyPlaced.ToString() : "budgeted-out")} "
                + $"viewerDist={FormatDistance(viewerDistance)}.");
        }

        /// <summary>
        /// This client's camera distance to a creature stream (#1439) and whether the stream is
        /// inside "Hide Blood Farther Than". With no camera resolved the distance is 0 and the stream
        /// counts as in range, failing open like <see cref="IsWithinViewerRange"/>; with the gate
        /// off every stream is in range but still ranked by its real distance.
        /// </summary>
        internal static float CreatureStreamViewerDistance(Vector3 origin, out bool inRange)
        {
            Transform viewer = ResolveViewer();
            if (viewer == null)
            {
                inRange = true;
                return 0f;
            }

            float distance = Vector3.Distance(viewer.position, origin);
            float limit = BloodFXBootstrap.MaxViewerDistance?.Value ?? 0f;
            inRange = limit <= 0f || distance <= limit;
            return distance;
        }

        /// <summary>
        /// One decal spray of a creature stream beat (#1439). Called from
        /// <see cref="BloodFXCreatureStream"/> only, on beats its ledger allowed a decal. Runs the
        /// wound splatter at <see cref="Tier.Medium"/> in the stream's blood colour
        /// (<paramref name="tint"/>; <see cref="Color.clear"/> keeps the authored red), held to
        /// <paramref name="maxDecals"/> because every decal takes a slot in the round-long world cap.
        /// </summary>
        internal static int EmitCreatureStreamDecal(
            int key,
            Transform sourceRoot,
            Vector3 origin,
            Vector3 direction,
            float intensity,
            int maxDecals,
            Color tint)
        {
            float scaled = Mathf.Max(0.01f, intensity * (BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f));
            int placed = SprayEnvironment(
                sourceRoot,
                origin,
                direction,
                Tier.Medium,
                scaled,
                tint,
                SprayPattern.Wound,
                maxDecals,
                null);

            BloodFXBootstrap.Trace(
                $"creature stream decal key={key} origin={Format(origin)} dir={Format(direction)} "
                + $"intensity={intensity:0.##} placed={placed}.");
            return placed;
        }

        private static int PlaceFinisherBodyDecal(
            in BloodFXFinisherTargets targets,
            Vector3 origin,
            Vector3 outwardDirection)
        {
            PlayerControllerB victim = targets.Victim;
            Transform anchor = targets.BodyAnchor;
            if (victim == null || anchor == null || !BloodFXAssets.HasBodyPrefabs)
                return 0;

            BloodFXDecalSurfaces.AuditPlayerMaterials(victim);

            long channelKey = BloodFXDecalRegistry.ChannelFor(
                victim.GetInstanceID(),
                BodyChannel.Finisher);
            bool final = BloodFXDecalRegistry.BodyCount(channelKey) >= FinisherBodyDecalCap - 1;
            var profile = new BloodFXBodyDecals.Profile(
                0.26f,
                0.28f,
                0.42f,
                0.24f,
                0.04f,
                1.15f);

            // ResolveFinisherWoundPose returns the direction blood exits. PlaceAt accepts an
            // incoming direction, so negate it to project from the wound surface into the body.
            GameObject instance = BloodFXBodyDecals.PlaceAt(
                channelKey,
                anchor,
                origin,
                -outwardDirection,
                in profile,
                final,
                FinisherBodyDecalCap,
                $"player='{BloodFXDecalSurfaces.SafeName(victim)}' source=finisher bodyIndex={targets.BodyIndex}",
                BloodFXAssets.WoundPrefab);

            // #1843: the anchor is on the live rig, and a local victim stays in first person through
            // the finisher with LOD0 shadows-only or hidden, so this torso-size box would paint only
            // their first-person arms. Same gate as hit wounds.
            BloodFXBodyWounds.GateNewLiveRigDecal(victim, instance);
            return instance != null ? 1 : 0;
        }

        // ------------------------------------------------------------------ gates

        /// <summary>
        /// Smallest gap between two cosmetic blood events (burst, splatter) on one player or
        /// creature: the configured rate limit, never narrower than the dedupe floor.
        /// </summary>
        private static float ResolveMinimumHitInterval()
        {
            float eventsPerSecond = BloodFXBootstrap.MaxEventsPerSecond?.Value ?? 0f;
            return (float)BloodFXWoundGate.CosmeticInterval(eventsPerSecond, DuplicateSuppressionSeconds);
        }

        /// <summary>
        /// Whether a blood event at <paramref name="origin"/> is close enough to this client's
        /// camera to be worth presenting. Damage RPCs run on every client, so without this a hit
        /// on the far side of the moon still instantiates decals and spends slots in the global
        /// world-decal cap — evicting blood in the room the local player is actually standing in.
        ///
        /// Fails OPEN: if no camera can be resolved (early load, unusual spectate state) blood is
        /// placed as before, because silently dropping every effect is far worse than placing one
        /// nobody sees.
        /// </summary>
        internal static bool IsWithinViewerRange(Vector3 origin, out float distance)
        {
            distance = -1f;

            float limit = BloodFXBootstrap.MaxViewerDistance?.Value ?? 0f;
            if (limit <= 0f)
                return true;

            Transform viewer = ResolveViewer();
            if (viewer == null)
                return true;

            distance = Vector3.Distance(viewer.position, origin);
            return distance <= limit;
        }

        /// <summary>
        /// Where this client is looking from. StartOfRound.activeCamera is the authoritative
        /// answer because it already tracks spectating and the ship monitor; the rest are
        /// fallbacks for the frames before it is assigned.
        /// </summary>
        private static Transform ResolveViewer()
        {
            StartOfRound round = StartOfRound.Instance;
            if (round != null)
            {
                if (round.activeCamera != null)
                    return round.activeCamera.transform;

                PlayerControllerB local = round.localPlayerController;
                if (local != null)
                    return local.gameplayCamera != null ? local.gameplayCamera.transform : local.transform;
            }

            Camera main = Camera.main;
            return main != null ? main.transform : null;
        }

        /// <summary>For Info lines: the viewer's name and its distance from the event.</summary>
        private static string DescribeViewer(float distance)
        {
            Transform viewer = ResolveViewer();
            return $"viewer={(viewer != null ? viewer.name : "none")} dist={FormatDistance(distance)}";
        }

        /// <summary>For Info lines: why the viewer gate refused an event.</summary>
        private static string DescribeFar(float distance)
        {
            float limit = BloodFXBootstrap.MaxViewerDistance?.Value ?? 0f;
            return $"far: {DescribeViewer(distance)} limit={limit:0.#}m";
        }

        /// <summary>
        /// What a world decal at <paramref name="point"/> is parented to: the ship
        /// (<c>StartOfRound.elevatorTransform</c>) when the point lies inside its bounds, so blood on
        /// the ship's floor and walls leaves with it, else the decal root (#1301). The world pose is
        /// set at instantiation and <see cref="ApplyProjectorScale"/> makes the projector ignore the
        /// parent's scale, as for ship pools, so the decal looks the same under either parent.
        /// </summary>
        private static Transform WorldDecalParent(Vector3 point)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round != null && IsInShip(round.shipBounds, round.elevatorTransform, point))
                return round.elevatorTransform;

            return BloodFXAssets.DecalRoot;
        }

        /// <summary>
        /// Whether <paramref name="point"/> is aboard the ship: inside <c>StartOfRound.shipBounds</c>
        /// with an elevator to ride. The one test for world decals and settling gib pieces (#1301).
        /// </summary>
        internal static bool IsInShip(Collider shipBounds, Transform elevator, Vector3 point)
        {
            return elevator != null && shipBounds != null && shipBounds.bounds.Contains(point);
        }

        /// <summary>
        /// <paramref name="scale"/> multiplies the prefabs' authored SIZE, where
        /// <paramref name="intensity"/> and the tier both scale particle COUNT: separate levers, so
        /// a heavier wound is not only more particles in the same volume. Every player blood caller
        /// here passes 1f and keeps the look that already has an in-game verdict; the head crush's
        /// larger, faster blast does not come through here (<see cref="PlayHeadBurst"/>).
        ///
        /// Every caller has already passed <see cref="IsWithinViewerRange"/>, so each burst the pool
        /// hands out is one nearby gore event for <see cref="BloodFXGoreSignal"/> (#1789), weighted
        /// by tier alone. An empty pool draws nothing and signals nothing.
        /// </summary>
        private static void PlayBurst(
            Vector3 origin, Vector3 direction, Tier tier, float intensity, Color tint, float scale, bool isGib = false)
        {
            float multiplier = TierEmission(tier) * intensity;

            BloodFXAssets.PooledParticle burst = BloodFXAssets.TakeBurst();
            if (burst != null)
            {
                BloodFXGoreSignal.Raise(origin, direction, TierWeight(tier), isGib, tint);
                burst.Play(origin, Quaternion.identity, multiplier, tint, scale);
            }

            if (direction.sqrMagnitude <= 0.0001f)
                return;

            BloodFXAssets.PooledParticle spray = BloodFXAssets.TakeSpray();
            spray?.Play(origin, Quaternion.LookRotation(direction, Vector3.up), multiplier, tint, scale);
        }

        // ---------------------------------------------------------- world splatter

        /// <summary>
        /// Fling rays out of a wound and paint what they land on.
        ///
        /// <b>Takes a Transform, not a player (#120).</b> The only thing this ever wanted from the
        /// wounded party was "do not paint the thing that is bleeding", and a creature needs exactly
        /// the same exclusion. <paramref name="sourceRoot"/> may be null, which the creature path
        /// relies on: <see cref="IsRejectedSurface"/> already refuses every <c>EnemyAI</c> outright,
        /// so a monster is excluded by the general rule before the specific one is needed.
        ///
        /// <paramref name="pattern"/> picks the ray directions and reach; the ray count and the
        /// decal budget are the tier's either way.
        /// </summary>
        private static int SprayEnvironment(
            Transform sourceRoot,
            Vector3 origin,
            Vector3 direction,
            Tier tier,
            float intensity,
            Color tint,
            SprayPattern pattern = SprayPattern.Wound)
        {
            return SprayEnvironment(sourceRoot, origin, direction, tier, intensity, tint, pattern, int.MaxValue, null);
        }

        /// <summary>
        /// The splatter above with at most <paramref name="maxDecals"/> decals and, when
        /// <paramref name="tally"/> is given, every ray counted into it (#1301 gib ring; the extra
        /// all-layer ray on a miss runs only then).
        /// </summary>
        private static int SprayEnvironment(
            Transform sourceRoot,
            Vector3 origin,
            Vector3 direction,
            Tier tier,
            float intensity,
            Color tint,
            SprayPattern pattern,
            int maxDecals,
            SurfaceTally tally)
        {
            int cap = Mathf.Max(0, BloodFXBootstrap.WorldDecalCap?.Value ?? 48);
            if (cap == 0)
                return 0;

            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : ~0;

            int rayCount = TierRayCount(tier);
            int budget = Mathf.Min(maxDecals, Mathf.Max(1, Mathf.RoundToInt(TierDecalBudget(tier) * intensity)));
            int placed = 0;
            int rayHits = 0;
            int rejected = 0;
            if (tally != null)
                tally.Budget = budget;

            bool ring = pattern == SprayPattern.GibRing;
            float reach = ring ? GibSplatterMaxDistance : SplatterMaxDistance;
            float ringPhase = ring ? Random.Range(0f, 360f) : 0f;

            bool verbose = BloodFXBootstrap.Verbose;
            if (verbose)
                Diagnostics.Length = 0;

            for (int i = 0; i < rayCount && placed < budget; i++)
            {
                // Wound: the first two or three rays go down (floor pooling), the rest fan out in a
                // hemisphere biased away from the incoming hit. Gib ring: see GibRingRay.
                Vector3 rayDirection = ring
                    ? GibRingRay(i, rayCount, ringPhase)
                    : i < TierFloorRays(tier)
                        ? Vector3.Slerp(Vector3.down, Random.onUnitSphere, 0.25f)
                        : BiasedHemisphere(direction);

                if (tally != null)
                    tally.Rays++;

                if (!Physics.Raycast(origin, rayDirection, out _hit, reach, mask, QueryTriggerInteraction.Ignore))
                {
                    if (tally != null)
                        CountMiss(tally, origin, rayDirection, reach);
                    continue;
                }

                rayHits++;
                bool floor = !BloodFXGibWallPass.IsWallNormal(_hit.normal.y);
                tally?.CountHit(floor);

                if (IsRejectedSurface(_hit.collider, sourceRoot, out string rejectReason))
                {
                    rejected++;
                    tally?.CountRejected(floor, _hit.collider, rejectReason);
                    if (verbose)
                    {
                        Diagnostics.Append(" {rejected '")
                            .Append(_hit.collider != null ? _hit.collider.name : "<null>")
                            .Append("' reason=").Append(rejectReason).Append('}');
                    }

                    continue;
                }

                if (!SpawnSurfaceDecal(_hit.point, _hit.normal, tier, tint))
                    continue;

                placed++;

                Collider hitCollider = _hit.collider;

                if (verbose)
                {
                    int layer = hitCollider != null ? hitCollider.gameObject.layer : -1;
                    Diagnostics.Append(" {'")
                        .Append(hitCollider != null ? hitCollider.name : "<null>")
                        .Append("' layer=").Append(layer)
                        .Append('(').Append(layer >= 0 ? LayerMask.LayerToName(layer) : "n/a").Append(')')
                        .Append(" surface=").Append(floor ? "floor" : "wall")
                        .Append(" n=").Append(Format(_hit.normal));
                }

                // Audits the surface we just painted and, unless the config says otherwise,
                // flips it to decal-receiving. This is what makes wall blood visible: interior
                // tile materials ship with Receive Decals off while floors have it on.
                BloodFXDecalSurfaces.SurfaceRepair repair = BloodFXDecalSurfaces.EnsureSurfaceReceivesDecals(
                    hitCollider, _hit.point, _hit.triangleIndex, verbose ? Diagnostics : null);
                tally?.CountPlaced(floor, hitCollider, repair);

                if (verbose)
                    Diagnostics.Append('}');
            }

            if (verbose)
            {
                BloodFXBootstrap.Trace(
                    $"splatter tier={tier} pattern={pattern} rays={rayCount} rayHits={rayHits} rejected={rejected} decals={placed}"
                    + (Diagnostics.Length > 0 ? " ->" + Diagnostics : " -> none"));
            }

            return placed;
        }

        /// <summary>
        /// Wall/floor blood may only land on static room geometry. Held items, any player
        /// (not just the one bleeding) and enemies are all rejected: a decal projector box
        /// on a moving object would smear across it and follow it around the level.
        ///
        /// <b>The enemy reject stays a blanket one, and that is not an oversight.</b> #120 asked
        /// whether it should become material-aware now that creatures bleed; the answer is that this
        /// guard governs WORLD decals, and the reason a monster cannot receive one is not that it is
        /// the wrong material — it is that it walks away. Blood ON a creature is a body-decal
        /// problem (parented, per-species sizing) and is not in this phase.
        /// </summary>
        private static bool IsRejectedSurface(Collider collider, Transform sourceRoot, out string reason)
        {
            if (collider == null)
            {
                reason = "null_collider";
                return true;
            }

            Transform transform = collider.transform;

            if (sourceRoot != null && transform.IsChildOf(sourceRoot))
            {
                reason = "hit_source";
                return true;
            }

            if (collider.GetComponentInParent<GrabbableObject>() != null)
            {
                reason = "grabbable_item";
                return true;
            }

            if (collider.GetComponentInParent<PlayerControllerB>() != null)
            {
                reason = "other_player";
                return true;
            }

            if (collider.GetComponentInParent<EnemyAI>() != null)
            {
                reason = "enemy";
                return true;
            }

            reason = null;
            return false;
        }

        private static Vector3 BiasedHemisphere(Vector3 direction)
        {
            Vector3 random = Random.onUnitSphere;
            if (direction.sqrMagnitude <= 0.0001f)
                return random;

            // Fold the sample into the hemisphere the hit is travelling towards, then relax it
            // back so the spread stays wide rather than a tight cone.
            if (Vector3.Dot(random, direction) < 0f)
                random = Vector3.Reflect(random, direction);

            return Vector3.Slerp(random, direction, 0.35f).normalized;
        }

        /// <summary>
        /// Ray <paramref name="index"/> of <paramref name="count"/> in the gib burst's ring
        /// (#1301): evenly spaced around the body from <paramref name="phase"/> (degrees), jittered
        /// by up to <see cref="GibRingAzimuthJitter"/> of a step, alternately pitched down at the
        /// floor and level at the walls. The blast direction plays no part, so blood reaches the
        /// floor and walls all round even when the body was thrown straight up.
        /// </summary>
        private static Vector3 GibRingRay(int index, int count, float phase)
        {
            float step = 360f / count;
            float azimuth = phase + index * step + Random.Range(-GibRingAzimuthJitter, GibRingAzimuthJitter) * step;
            float pitch = index % 2 == 0
                ? Random.Range(GibRingFloorPitchMin, GibRingFloorPitchMax)
                : Random.Range(GibRingWallPitchMin, GibRingWallPitchMax);

            // Unity's positive pitch about X tips +Z downward.
            return Quaternion.Euler(pitch, azimuth, 0f) * Vector3.forward;
        }

        /// <summary>
        /// One gib death's splatter as <see cref="BloodFXDecalBank"/> sizes it (#1301 G4): the most
        /// decals its ring (<see cref="SprayGibRing"/>) and wall pass place, and the chance each such
        /// decal, like every heavy death spray, picks a wall prefab in <see cref="SpawnSurfaceDecal"/>.
        /// </summary>
        internal static void GibSplatterMix(out int sprayDecals, out float wallWeight)
        {
            float intensity = Mathf.Max(0.01f, BloodFXBootstrap.IntensityMultiplier?.Value ?? 1f);
            sprayDecals = Mathf.Max(1, Mathf.RoundToInt(TierDecalBudget(Tier.Heavy) * intensity)) + BloodFXGibWallPass.DecalBudget;
            wallWeight = 1f - TierSpotsWeight(Tier.Heavy);
        }

        private static bool SpawnSurfaceDecal(Vector3 point, Vector3 normal, Tier tier, Color tint)
        {
            bool useSpots = Random.value < TierSpotsWeight(tier);
            GameObject prefab = useSpots ? BloodFXAssets.SpotsPrefab : BloodFXAssets.WallPrefab;
            prefab = prefab != null ? prefab : (useSpots ? BloodFXAssets.WallPrefab : BloodFXAssets.SpotsPrefab);
            if (prefab == null)
                return false;

            Quaternion rotation = ProjectAlong(-normal);
            rotation *= Quaternion.AngleAxis(Random.Range(0f, 360f), Vector3.forward);

            GameObject instance = BloodFXDecalBank.Rent(
                prefab,
                point + normal * SurfaceOffset,
                rotation,
                WorldDecalParent(point));

            float scale = useSpots ? Random.Range(0.4f, 1.4f) : Random.Range(0.7f, 1.8f);
            ApplyProjectorScale(instance, scale, scale * 0.5f, WorldDecalFrontMargin);
            BloodFXTint.ApplyDecalTint(instance, tint);

            // World decals are the known-good case (floor blood is visible), so dumping the
            // first one gives a direct A/B against the body projector description.
            if (!_loggedWorldProjector && BloodFXBootstrap.Verbose)
            {
                _loggedWorldProjector = true;
                BloodFXBootstrap.Trace("first world decal " + DescribeProjector(instance) + ".");
            }

            BloodFXDecalRegistry.RegisterWorldDecal(instance);
            return true;
        }

        /// <summary>
        /// The puddle prefab to place a death pool with now, or null with why none goes down: blood
        /// effects were turned off while the pool waited for a head burst, the bundle has none, or
        /// 'Max Wall And Floor Blood' is 0, which means no wall or floor blood at all (no visual and
        /// no pool registration).
        /// </summary>
        private static GameObject DeathPoolPrefab(out string skipped)
        {
            if (!(BloodFXBootstrap.Enabled?.Value ?? false))
            {
                skipped = "blood effects are off";
                return null;
            }

            GameObject prefab = BloodFXAssets.PuddlePrefab;
            skipped = prefab == null
                ? "no puddle prefab"
                : Mathf.Max(0, BloodFXBootstrap.WorldDecalCap?.Value ?? 48) == 0
                    ? "'Max Wall And Floor Blood' is 0"
                    : null;
            return skipped == null ? prefab : null;
        }

        /// <summary>
        /// A death's pool where the body fell: straight down from <see cref="DeathPoolProbeLift"/>
        /// above the player's feet, <see cref="DeathPoolProbeReach"/> at most, with the splatter's
        /// mask (so a pool never finds a floor the wall decals would ignore, or the other way
        /// round), else at the feet facing up; riding the ship when the player died aboard (vanilla
        /// DropBlood's rule); its width rolled. True when a floor was found.
        /// </summary>
        private static bool FindDeathPoolFloor(PlayerControllerB player, out BloodFXDeathPool pool)
        {
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : ~0;

            Vector3 point = player.transform.position;
            Vector3 normal = Vector3.up;
            bool foundFloor = Physics.Raycast(
                point + Vector3.up * DeathPoolProbeLift, Vector3.down, out _hit, DeathPoolProbeReach, mask, QueryTriggerInteraction.Ignore);
            if (foundFloor)
            {
                point = _hit.point;
                normal = _hit.normal;
            }

            pool = new BloodFXDeathPool(point, normal, player.isInElevator, Random.Range(1.4f, 2.2f));
            return foundFloor;
        }

        /// <summary>
        /// Puts <paramref name="pool"/> down with <paramref name="prefab"/> (none when it is null) and
        /// registers it in the pool registry, not the world FIFO, so splatter and prints never evict
        /// it; on the ship's floor and riding the ship when <see cref="BloodFXDeathPool.Aboard"/>.
        /// Body-less (gib) deaths reach here too: KillPlayerClientRpc runs for every death.
        /// </summary>
        private static bool PlaceDeathPool(GameObject prefab, in BloodFXDeathPool pool)
        {
            if (prefab == null)
                return false;

            Transform ship = ShipFrame(pool.Aboard);
            GameObject instance = PlacePoolDecal(prefab, ship, pool.Point, pool.Normal, pool.Width);
            BloodFXDecalRegistry.RegisterPool(
                instance,
                ship != null ? BloodFXPoolParent.Ship : BloodFXPoolParent.World,
                BloodFXRigidFrame.ToLocal(ship, pool.Point),
                BloodFXPoolRegistry.RadiusFromWidth(pool.Width),
                BloodFXFootprints.Now);
            return true;
        }

        /// <summary>The ship when <paramref name="aboard"/> and a round is loaded; otherwise null, the world.</summary>
        private static Transform ShipFrame(bool aboard)
        {
            StartOfRound round = StartOfRound.Instance;
            return aboard && round != null ? round.elevatorTransform : null;
        }

        /// <summary>
        /// One pool visual centred on <paramref name="point"/>, projecting into the floor along
        /// -<paramref name="normal"/>. Shared by death puddles and the late-join pool replay (#1301).
        /// </summary>
        internal static GameObject PlacePoolDecal(GameObject prefab, Transform parent, Vector3 point, Vector3 normal, float width)
        {
            Quaternion rotation = ProjectAlong(-normal) * Quaternion.AngleAxis(Random.Range(0f, 360f), Vector3.forward);
            GameObject instance = BloodFXDecalBank.Rent(
                prefab, point + normal * SurfaceOffset, rotation, parent != null ? parent : BloodFXAssets.DecalRoot);
            ApplyProjectorScale(instance, width, 0.6f, WorldDecalFrontMargin);
            return instance;
        }

        // --------------------------------------------------------- #374 phase 0 gate probe

        /// <summary>
        /// Place one body decal on an arbitrary bone, bypassing every gate the real body-decal
        /// path applies — no damage event, no rate limit, no <see cref="PlayerControllerB"/> —
        /// so the one question "can this surface show an HDRP decal at all" is answerable in a
        /// single in-game run. #374 gates the whole Bundy half of the issue on that answer.
        ///
        /// This is NOT the creature body-blood path and must not grow into one. That path is
        /// #374 Phase 1/2, goes through the generalized primitive
        /// (<see cref="BloodFXBodyDecals.PlaceAt"/>), and carries its own channel, cap and replication.
        ///
        /// Registered on the body FIFO under <paramref name="ownerKey"/> — which is already a
        /// plain int, not a player — so repeated probes cap and dissolve like any other body
        /// decal and round-end teardown collects them, instead of needing a lifetime of their own.
        ///
        /// <paramref name="standoff"/> and <paramref name="depth"/> are deliberately generous
        /// next to the player torso constants above. Those are tuned to hug a known-radius suit
        /// and project inward only; a probe has to straddle a bone whose surface radius is not
        /// known, on a creature authored much larger than a player, so it spans well outside and
        /// well past the bone. Painting the far side of a limb is an acceptable cost for a
        /// probe whose only job is yes/no.
        /// </summary>
        public static GameObject PlaceGateProbeDecal(
            int ownerKey,
            Transform anchor,
            Vector3 outward,
            float size,
            float standoff,
            float depth,
            string label)
        {
            if (anchor == null || !BloodFXAssets.HasBodyPrefabs)
                return null;

            GameObject prefab = BloodFXAssets.BodyPrefab;
            if (prefab == null)
                return null;

            // RegisterBodyDecal hands the decal straight back at cap 0 (BloodFXDecalBank.Return
            // destroys a body prefab's decal at the end of the frame), so the instance would still
            // test non-null here and this would report a decal it had just thrown away. Refuse
            // instead: a probe that reports success and shows nothing is the exact failure this
            // gate exists to rule out.
            int cap = Mathf.Max(0, BloodFXBootstrap.CreatureBodyDecalCap?.Value ?? 10);
            if (cap == 0)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] gate probe decal '{label}' refused: "
                    + "'Max Blood On Each Creature' is 0, so any decal placed would be destroyed on registration.");
                return null;
            }

            long channelKey = BloodFXDecalRegistry.ChannelFor(ownerKey, BodyChannel.Creature);

            Vector3 facing = outward;
            facing.y = 0f;
            if (facing.sqrMagnitude <= 0.0001f)
                facing = Vector3.forward;
            facing.Normalize();

            // No random roll or size jitter here on purpose: a probe that looks the same every
            // time is one fewer variable when the answer is "I think I saw something".
            Vector3 surface = anchor.position + facing * standoff;
            GameObject instance = BloodFXDecalBank.Rent(prefab, surface, ProjectAlong(-facing), anchor);
            ApplyProjectorScale(instance, size, depth, BodyDecalFrontMargin);
            BloodFXDecalRegistry.RegisterBodyDecal(channelKey, instance, cap);

            // Unconditional: this is an explicitly requested one-shot diagnostic, and a gate answer
            // that only prints when a second debug flag happens to be on is how the last round of
            // this question went unanswered.
            BloodFXBootstrap.Log?.LogInfo(
                $"[Y4NGZCompany.BloodFX] gate probe decal '{label}' bone='{anchor.name}' "
                + $"pos={Format(surface)} facing={Format(facing)} prefab='{prefab.name}' "
                + $"size={size:0.###} standoff={standoff:0.###} depth={depth:0.###} "
                + $"count={BloodFXDecalRegistry.BodyCount(channelKey)} "
                + DescribeProjector(instance) + ".");

            return instance;
        }

        // ------------------------------------------------------------------ utils

        /// <summary>HDRP DecalProjectors project along +Z, so aim +Z down the projection axis.</summary>
        internal static Quaternion ProjectAlong(Vector3 projectionAxis)
        {
            Vector3 forward = projectionAxis.sqrMagnitude > 0.0001f ? projectionAxis.normalized : Vector3.down;
            Vector3 up = Mathf.Abs(Vector3.Dot(forward, Vector3.up)) > 0.95f ? Vector3.forward : Vector3.up;
            return Quaternion.LookRotation(forward, up);
        }

        /// <summary>
        /// Size and place a projector's volume. HDRP centres the box on `pivot` (default zero,
        /// i.e. straddling the transform), so a naive size assignment leaves half the depth
        /// standing in FRONT of the spawn point — which is what painted the held revolver.
        /// Pushing the pivot forward by half the depth (less <paramref name="frontMargin"/>)
        /// makes the box start at the spawn point and run inward only.
        /// </summary>
        internal static void ApplyProjectorScale(GameObject instance, float width, float depth, float frontMargin)
        {
            if (instance == null)
                return;

            var projector = instance.GetComponent<DecalProjector>();
            if (projector == null)
                projector = instance.GetComponentInChildren<DecalProjector>(true);
            if (projector == null)
                return;

            float clampedDepth = Mathf.Max(0.05f, depth);
            projector.size = new Vector3(width, width, clampedDepth);
            projector.pivot = new Vector3(0f, 0f, clampedDepth * 0.5f - Mathf.Min(frontMargin, clampedDepth * 0.5f));

            // Bone and prop hierarchies carry arbitrary scales; the sizes above are world
            // metres and must stay that way.
            projector.scaleMode = DecalScaleMode.ScaleInvariant;
            projector.decalLayerMask = DecalLayerEnum.Everything;

            // DecalSystem only skips the angle-fade maths when startAngleFade == 180 exactly
            // (see DecalSystem.UpdateCachedData). Anything else authored on the prefab would
            // fade blood out by surface angle, which is never what we want here — we already
            // align the projector to the surface normal ourselves.
            projector.startAngleFade = 180f;
            projector.endAngleFade = 180f;
            projector.fadeFactor = 1f;
        }

        private static Transform ResolveTorsoAnchor(PlayerControllerB player)
        {
            if (player == null)
                return null;

            if (player.upperSpine != null)
                return player.upperSpine;
            if (player.lowerSpine != null)
                return player.lowerSpine;
            if (player.playerBodyAnimator != null)
                return player.playerBodyAnimator.transform;

            return player.transform;
        }

        public static string Format(Vector3 value)
        {
            return $"({value.x:0.##},{value.y:0.##},{value.z:0.##})";
        }

        /// <summary>Distance is -1 when the proximity gate is off or no camera resolved.</summary>
        private static string FormatDistance(float distance)
        {
            return distance < 0f ? "n/a" : distance.ToString("0.#") + "m";
        }

        /// <summary>
        /// Reports what the spawned projector actually ended up as. DecalProjector.IsValid()
        /// is the cheap answer to "is this prefab's material even a usable decal material" —
        /// the other candidate explanation for a decal that logs fine and draws nothing.
        /// </summary>
        internal static string DescribeProjector(GameObject instance)
        {
            if (instance == null)
                return "projector=<no instance>";

            var projector = instance.GetComponent<DecalProjector>();
            if (projector == null)
                projector = instance.GetComponentInChildren<DecalProjector>(true);
            if (projector == null)
                return "projector=<none on prefab>";

            Material material = projector.material;
            return $"projector[valid={projector.IsValid()} "
                   + $"mat='{(material != null ? material.name : "<null>")}' "
                   + $"shader='{(material != null && material.shader != null ? material.shader.name : "<null>")}' "
                   + $"size={Format(projector.size)} pivot={Format(projector.pivot)} "
                   + $"drawDist={projector.drawDistance:0.#} fade={projector.fadeFactor:0.##} "
                   + $"scaleMode={projector.scaleMode} decalLayers={projector.decalLayerMask} "
                   + $"enabled={projector.enabled && projector.gameObject.activeInHierarchy}]";
        }

        // ------------------------------------------------------------------ tiers

        private enum SprayPattern
        {
            /// <summary>A few rays down, the rest in a hemisphere biased along the hit; 2.5 m reach.</summary>
            Wound,

            /// <summary>#1301 gib burst: an even ring round the body, floor and walls; 3 m reach.</summary>
            GibRing
        }

        private enum Tier
        {
            Small,
            Medium,
            Heavy
        }

        private static Tier GetTier(int damage)
        {
            if (damage < 15)
                return Tier.Small;
            return damage <= 40 ? Tier.Medium : Tier.Heavy;
        }

        private static float TierEmission(Tier tier)
        {
            switch (tier)
            {
                case Tier.Small: return 0.6f;
                case Tier.Medium: return 1f;
                default: return 1.8f;
            }
        }

        /// <summary>
        /// How heavy a burst reads to <see cref="BloodFXGoreSignal"/> listeners, 0..1 (#1789). The
        /// tier alone: intensity and scale are this machine's look, not how much gore there was.
        /// </summary>
        private static float TierWeight(Tier tier)
        {
            switch (tier)
            {
                case Tier.Small: return 0.35f;
                case Tier.Medium: return 0.6f;
                case Tier.Heavy: return 1f;
                default: return 0.6f;
            }
        }

        private static int TierRayCount(Tier tier)
        {
            switch (tier)
            {
                case Tier.Small: return 6;
                case Tier.Medium: return 8;
                default: return 10;
            }
        }

        private static int TierFloorRays(Tier tier)
        {
            return tier == Tier.Heavy ? 3 : 2;
        }

        private static int TierDecalBudget(Tier tier)
        {
            switch (tier)
            {
                case Tier.Small: return 2;
                case Tier.Medium: return 4;
                default: return 7;
            }
        }

        private static float TierSpotsWeight(Tier tier)
        {
            switch (tier)
            {
                case Tier.Small: return 0.85f;
                case Tier.Medium: return 0.5f;
                default: return 0.2f;
            }
        }
    }
}
