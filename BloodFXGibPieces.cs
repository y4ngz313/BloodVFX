using System;
using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The pieces of gib deaths (#1301): cosmetic world debris keyed by deathId and nothing else.
    /// They never touch a player, a corpse or any networked state.
    ///
    /// <para><b>Pool.</b> Instances are created lazily from the manifest prefabs and reused per
    /// prefab. At most <see cref="MaxLivePieces"/> are live (every active outcome a host keeps,
    /// at the most pieces a layout makes); past that the oldest piece is recycled. A prefab's free
    /// list only ever holds instances that were live at once, so the pool is bounded by the live
    /// cap per prefab. Steady state allocates nothing: the Rigidbody, the collider set-up, the
    /// authored material array and the suit array copy are made once per instance.</para>
    ///
    /// <para><b>Physics layer.</b> Layer 12 PhysicsObject, never 20 PlayerRagdoll: bit 20 is in
    /// <c>allPlayersCollideWithMask</c>, so a gib there could trigger the jetpack crash kill
    /// (JetpackItem.cs:290), block a ladder step (PCB:5968), count as ground for the jump gate
    /// (PCB:5147) and occlude turret rays (Turret.cs:467); a collider override cannot fix physics
    /// queries. Bit 12 is in no vanilla query mask but the landmine force sphere and the spawn
    /// CheckSphere, and matrix row 12 meets no players, props, enemies, triggers or hazards. Each
    /// collider adds MiscLevelGeometry, Terrain, Railing and DecalStickableSurface through
    /// <c>includeLayers</c> (with a positive <c>layerOverridePriority</c>, so the include wins over
    /// geometry rows that omit 12) and drops InteractableObject, PlayerRagdoll and Vehicle through
    /// <c>excludeLayers</c>. The collider is on only while the piece flies. Pieces stay Untagged,
    /// are named <c>BloodFX_Gib_*</c> (never <c>spine.002</c>, which PlayerPhysicsRegion keys on)
    /// and carry no DeadBodyInfo or GrabbableObject.</para>
    ///
    /// <para><b>Life.</b> Launched dynamic (interpolated, continuous dynamic). Settled when the
    /// body sleeps, or crawls under 0.05 m/s for 1 s, or after 6 s of flight: kinematic, collider
    /// off, and parented to <c>StartOfRound.elevatorTransform</c> when it rests inside
    /// <c>shipBounds</c> so it rides the ship. It lives the outcome's lifetime, shrinks away over
    /// the last 1.5 s, and returns to the pool.</para>
    ///
    /// <para><b>Suit.</b> Slot 0 of a recognizable piece wears the victim's suit
    /// (<c>unlockablesList.unlockables[suitId].suitMaterial</c>) through this renderer's own
    /// sharedMaterials array copy; no shared material is ever edited. Chunks keep their authored
    /// materials.</para>
    /// </summary>
    internal static partial class BloodFXGibPieces
    {
        internal const int GibLayer = 12;

        /// <summary>Live pieces at most: every active outcome, each at the most pieces a layout makes.</summary>
        internal const int MaxLivePieces = BloodFXGibLedger.MaxActiveOutcomes * BloodFXGibLayout.MaxPieces;

        private const int IncludeLayers = (1 << 24) | (1 << 25) | (1 << 28) | (1 << 29);
        private const int ExcludeLayers = (1 << 9) | (1 << 20) | (1 << 30);
        private const int LayerOverridePriority = 1;

        private const float SettleSpeed = 0.05f;
        private const float SettleAfterSeconds = 1f;
        private const float MaxFlightSeconds = 6f;
        private const float ShrinkSeconds = 1.5f;
        private const float MaxAngularSpeed = 20f;

        /// <summary>
        /// How fast physics pushes overlapping pieces apart (m/s). Pieces of one death spawn close
        /// together and may start touching; a low cap separates them gently instead of popping
        /// them apart.
        /// </summary>
        private const float MaxDepenetrationSpeed = 1f;

        /// <summary>
        /// Burst height above the feet: the middle of the torso band where the chunks start
        /// (<see cref="BloodFXGibLayout.ChunkHeight"/> 1.65 m, spread 1.35-1.95 m).
        /// </summary>
        private const float BurstHeight = 1.6f;

        private const string RootName = "Y4NGZCompany_BloodFXGibs";
        private const string UntaggedTag = "Untagged";
        private const string LogPrefix = "[Y4NGZCompany.BloodFX.Gib] ";

        private static readonly Piece[] Live = new Piece[MaxLivePieces];
        private static readonly Dictionary<GameObject, Stack<Piece>> Free = new Dictionary<GameObject, Stack<Piece>>();
        private static readonly GameObject[][] Prefabs = new GameObject[BloodFXGibLayout.CategoryCount][];
        private static readonly int[] VariantCounts = new int[BloodFXGibLayout.CategoryCount];
        private static readonly BloodFXGibPieceSpec[] Specs = new BloodFXGibPieceSpec[BloodFXGibLayout.MaxPieces];
        private static readonly string[] Names =
        {
            "BloodFX_Gib_Head",
            "BloodFX_Gib_ArmL",
            "BloodFX_Gib_ArmR",
            "BloodFX_Gib_LegL",
            "BloodFX_Gib_LegR",
            "BloodFX_Gib_Chunk",
            "BloodFX_Gib_Torso",
            "BloodFX_Gib_Pelvis"
        };

        /// <summary>
        /// Gib deaths launched on this machine whose Info line waits one frame (#1301), so it can
        /// say whether the first piece is still live and drawn. One per active outcome is plenty;
        /// past that the oldest is written at once. Made once, so reporting allocates no state.
        /// </summary>
        private static readonly PieceReport[] Reports = CreateReports(BloodFXGibLedger.MaxActiveOutcomes);
        private static int _pendingReports;

        private static Transform _root;
        private static int _liveCount;
        private static uint _serial;
        private static bool _badPrefabWarned;

        /// <summary>Pieces live right now (launched or placed at rest, not yet back in the pool).</summary>
        internal static int LiveCount => _liveCount;

        /// <summary>
        /// Launches the pieces of <paramref name="outcome"/> (world space) at the host's piece
        /// counts, and plays its burst, cloud and burst sound. Nothing happens without the gib kit.
        /// A blast outcome (<see cref="BloodFXGibBlast"/>) flings the pieces out of its explosion
        /// origin instead of the layout's own launch and inherited share. One Info line reports the
        /// pieces a frame later (<see cref="Tick"/>), or at once when none launched.
        /// </summary>
        internal static void Spawn(in BloodFXGibOutcome outcome)
        {
            long spawnStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!RefreshPrefabs())
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Gib death #{outcome.DeathId}: no pieces (this machine has no complete gib kit).");
                BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Pieces, spawnStart);
                return;
            }

            Vector3 feet = ToVector(outcome.Position);
            Quaternion facing = Quaternion.Euler(0f, outcome.Yaw, 0f);
            Material suit = ResolveSuit(outcome.SuitId);
            float now = Time.time;

            bool blastCounts = BloodFXGibBlast.IsBlast(outcome.Velocity);
            int count = BloodFXGibLayout.Select(outcome.Seed, VariantCounts, outcome.SurvivorMax, outcome.ChunkMax, Specs, blastCounts);

            // A blast replaces the layout's launch velocities and the inherited share; a slower body
            // keeps both exactly as the phase-2 layout made them.
            bool blast = BloodFXGibBlast.Apply(outcome.Seed, outcome.Yaw, outcome.Velocity, Specs, count, out BloodFXGibVec3 blastOrigin);
            Vector3 inherited = blast ? Vector3.zero : ToVector(BloodFXGibLayout.InheritedVelocity(outcome.Velocity));

            PieceReport report = OpenReport();
            long piecesStart = System.Diagnostics.Stopwatch.GetTimestamp();
            int launched = 0;
            for (int i = 0; i < count; i++)
            {
                BloodFXGibPieceSpec spec = Specs[i];
                Piece piece = Take(spec.Category, spec.Variant);
                if (piece == null)
                    continue;

                Vector3 position = feet + facing * ToVector(spec.Offset);
                Vector3 velocity = facing * ToVector(spec.Velocity) + inherited;
                Launch(piece, outcome.DeathId, position, facing, velocity, facing * ToVector(spec.Spin), outcome.LifetimeSeconds, suit, now);

                report.Categories[(int)spec.Category]++;
                if (launched++ == 0)
                {
                    report.First = piece;
                    report.FirstSerial = piece.Serial;
                    report.FirstPosition = position;
                    report.FirstSpeed = velocity.magnitude;
                }
            }
            long piecesTicks = System.Diagnostics.Stopwatch.GetTimestamp() - piecesStart;

            Vector3 origin = feet + Vector3.up * BurstHeight;
            Vector3 heading = blast
                ? ToVector(outcome.Velocity)
                : (inherited.sqrMagnitude > 0.0001f ? inherited : Vector3.up);
            BloodFXDirector.OpenGibDecalShare(outcome.DeathId);
            BloodFXDirector.PlayGibBurst(outcome.DeathId, origin, heading);
            long decalTicks = BloodFXDirector.LastGibRingTicks;
            long plumeTicks = BloodFXDirector.LastGibPlumeTicks;
            long wallsStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (blast)
                BloodFXDirector.PlayGibWallPass(outcome.DeathId, outcome.Seed, origin, feet, feet + facing * ToVector(blastOrigin), heading);
            long audioStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long wallTicks = audioStart - wallsStart;
            BloodFXGibAudio.PlayBurst(origin);
            long audioTicks = System.Diagnostics.Stopwatch.GetTimestamp() - audioStart;
            BloodFXBootstrap.Trace($"Gib: death #{outcome.DeathId} burst {launched} piece(s) at {BloodFXDirector.Format(feet)}.");
            long totalTicks = System.Diagnostics.Stopwatch.GetTimestamp() - spawnStart;
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Pieces, spawnStart);
            BloodFXGibFrameCost.OpenSampler(outcome.DeathId);

            if (launched == 0)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Gib death #{outcome.DeathId}: no pieces launched at {BloodFXDirector.Format(feet)} ("
                    + (count == 0
                        ? $"the layout drew none at maxima {outcome.SurvivorMax}/{outcome.ChunkMax}"
                        : $"none of {count} piece(s) had a usable prefab")
                    + ")."
                    + FormatStageMs(piecesTicks, decalTicks, wallTicks, plumeTicks, audioTicks, totalTicks));
                return;
            }

            report.DeathId = outcome.DeathId;
            report.Frame = Time.frameCount;
            report.Blast = blast;
            report.Origin = feet + facing * ToVector(blastOrigin);
            report.BodySpeed = outcome.Velocity.Magnitude;
            report.Feet = feet;
            report.Launched = launched;
            report.Requested = count;
            report.PiecesTicks = piecesTicks;
            report.DecalTicks = decalTicks;
            report.WallTicks = wallTicks;
            report.PlumeTicks = plumeTicks;
            report.AudioTicks = audioTicks;
            report.TotalTicks = totalTicks;
            _pendingReports++;
        }

        /// <summary>
        /// Launches the pieces of a post-death Full corpse detonation (<see cref="BloodFXGibCorpseDetonation"/>,
        /// world space) clustered just in front of the struck wall/floor and biased along the
        /// rebound/wall plane, then plays <c>PlayGibBurst</c> (which runs <c>SprayGibRing</c>),
        /// <c>PlayGibWallPass</c> and burst audio at the impact site. Nothing happens without the gib kit.
        /// </summary>
        internal static void SpawnCorpseDetonation(in BloodFXGibCorpseDetonation detonation)
        {
            long spawnStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!RefreshPrefabs())
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Corpse detonation #{detonation.DeathId}: no pieces (this machine has no complete gib kit).");
                BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Pieces, spawnStart);
                return;
            }

            BloodFXGibVec3 unitNormal = BloodFXGibCorpsePlan.NormalizeNormal(detonation.ImpactNormal);
            BloodFXGibVec3 centerGib = BloodFXGibCorpsePlan.DetonationCenter(detonation.ImpactPoint, unitNormal);
            Vector3 center = ToVector(centerGib);
            Quaternion facing = Quaternion.Euler(0f, detonation.Yaw, 0f);
            Material suit = ResolveSuit(detonation.SuitId);
            float now = Time.time;

            int count = BloodFXGibCorpsePlan.LayoutPieces(
                detonation.Seed, unitNormal, detonation.LaunchVelocity, VariantCounts,
                detonation.SurvivorMax, detonation.ChunkMax, Specs);

            PieceReport report = OpenReport();
            long piecesStart = System.Diagnostics.Stopwatch.GetTimestamp();
            int launched = 0;
            for (int i = 0; i < count; i++)
            {
                BloodFXGibPieceSpec spec = Specs[i];
                Piece piece = Take(spec.Category, spec.Variant);
                if (piece == null)
                    continue;

                Vector3 position = center + ToVector(spec.Offset);
                Vector3 velocity = ToVector(spec.Velocity);
                Launch(piece, detonation.DeathId, position, facing, velocity, facing * ToVector(spec.Spin), detonation.LifetimeSeconds, suit, now);

                report.Categories[(int)spec.Category]++;
                if (launched++ == 0)
                {
                    report.First = piece;
                    report.FirstSerial = piece.Serial;
                    report.FirstPosition = position;
                    report.FirstSpeed = velocity.magnitude;
                }
            }
            long piecesTicks = System.Diagnostics.Stopwatch.GetTimestamp() - piecesStart;

            Vector3 rebound = ToVector(detonation.LaunchVelocity);
            Vector3 burstHeading = rebound.sqrMagnitude > 0.0001f ? rebound : ToVector(unitNormal);
            Vector3 wallFeet = center - Vector3.up;
            Vector3 wallHeading = ToVector(BloodFXGibCorpsePlan.WallPassHeading(unitNormal, detonation.LaunchVelocity));

            BloodFXDirector.OpenGibDecalShare(detonation.DeathId);
            BloodFXDirector.PlayGibBurst(detonation.DeathId, center, burstHeading);
            long decalTicks = BloodFXDirector.LastGibRingTicks;
            long plumeTicks = BloodFXDirector.LastGibPlumeTicks;
            long wallsStart = System.Diagnostics.Stopwatch.GetTimestamp();
            BloodFXDirector.PlayGibWallPass(detonation.DeathId, detonation.Seed, center, wallFeet, center, wallHeading);
            long audioStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long wallTicks = audioStart - wallsStart;
            BloodFXGibAudio.PlayBurst(center);
            long audioTicks = System.Diagnostics.Stopwatch.GetTimestamp() - audioStart;
            BloodFXBootstrap.Trace($"Gib: corpse detonation #{detonation.DeathId} burst {launched} piece(s) at {BloodFXDirector.Format(center)}.");
            long totalTicks = System.Diagnostics.Stopwatch.GetTimestamp() - spawnStart;
            BloodFXGibFrameCost.End(BloodFXGibFrameCost.Stage.Pieces, spawnStart);
            BloodFXGibFrameCost.OpenSampler(detonation.DeathId);

            if (launched == 0)
            {
                BloodFXBootstrap.Log?.LogInfo(
                    LogPrefix + $"Corpse detonation #{detonation.DeathId}: no pieces launched at {BloodFXDirector.Format(center)} ("
                    + (count == 0
                        ? $"the layout drew none at maxima {detonation.SurvivorMax}/{detonation.ChunkMax}"
                        : $"none of {count} piece(s) had a usable prefab")
                    + ")."
                    + FormatStageMs(piecesTicks, decalTicks, wallTicks, plumeTicks, audioTicks, totalTicks));
                return;
            }

            report.DeathId = detonation.DeathId;
            report.Frame = Time.frameCount;
            report.Blast = true;
            report.Origin = center;
            report.BodySpeed = detonation.LaunchVelocity.Magnitude;
            report.Feet = wallFeet;
            report.Launched = launched;
            report.Requested = count;
            report.PiecesTicks = piecesTicks;
            report.DecalTicks = decalTicks;
            report.WallTicks = wallTicks;
            report.PlumeTicks = plumeTicks;
            report.AudioTicks = audioTicks;
            report.TotalTicks = totalTicks;
            _pendingReports++;
        }

        /// <summary>
        /// Places one snapshot entry's pieces at rest, as the host had them: kinematic, no burst
        /// and no sound, for the seconds they have left. Returns how many were placed.
        /// </summary>
        internal static int SpawnAtRest(BloodFXGibSnapshot.Entry entry)
        {
            if (entry == null || !RefreshPrefabs())
                return 0;

            Transform elevator = ResolveElevator();
            Material suit = ResolveSuit(entry.SuitId);
            float now = Time.time;
            int placed = 0;
            for (int i = 0; i < entry.PieceCount; i++)
            {
                BloodFXGibSnapshot.Piece pose = entry.PieceAt(i);
                int category = (int)pose.Category;
                if (pose.Variant >= VariantCounts[category] || (pose.ShipLocal && elevator == null))
                    continue;

                Piece piece = Take(pose.Category, pose.Variant);
                if (piece == null)
                    continue;

                var rotation = Quaternion.Normalize(new Quaternion(pose.RotationX, pose.RotationY, pose.RotationZ, pose.RotationW));
                Transform transform = piece.Transform;
                if (pose.ShipLocal)
                {
                    // Through world space and SetParent(worldPositionStays), exactly as Settle
                    // parents the host's piece, so both end with the same local scale.
                    transform.SetPositionAndRotation(elevator.TransformPoint(ToVector(pose.Position)), elevator.rotation * rotation);
                    transform.localScale = piece.BaseScale;
                    transform.SetParent(elevator, true);
                }
                else
                {
                    transform.SetPositionAndRotation(ToVector(pose.Position), rotation);
                    transform.localScale = piece.BaseScale;
                }

                piece.ShrinkFrom = transform.localScale;
                Dress(piece, suit);
                piece.DeathId = entry.DeathId;
                piece.SpawnedAt = now;
                piece.Lifetime = entry.RemainingSeconds;
                piece.SlowFor = 0f;
                piece.Flying = false;
                piece.InShip = pose.ShipLocal;
                piece.Instance.SetActive(true);
                placed++;
            }

            return placed;
        }

        /// <summary>
        /// One loose piece of a Partial, Split or Tear death (#1414 S2): a torn limb at the pose
        /// its bone had, or a chunk at the waist, launched like a layout piece with
        /// <paramref name="velocity"/> and <paramref name="spin"/> (world space). The variant is
        /// <paramref name="seed"/> modulo the category's variants (at most 256, the join
        /// snapshot's byte), so every peer picks the same one. No burst and no sound: the caller
        /// places its own blood. False without the gib kit or a usable prefab.
        /// </summary>
        internal static bool SpawnLoose(
            BloodFXGibCategory category,
            uint deathId,
            uint seed,
            Vector3 position,
            Quaternion rotation,
            Vector3 velocity,
            Vector3 spin,
            float lifetime,
            int suitId)
        {
            if ((int)category >= BloodFXGibLayout.CategoryCount || !RefreshPrefabs())
                return false;

            int variants = Math.Min(VariantCounts[(int)category], byte.MaxValue + 1);
            if (variants <= 0)
                return false;

            Piece piece = Take(category, (int)(seed % (uint)variants));
            if (piece == null)
                return false;

            Launch(piece, deathId, position, rotation, velocity, spin, lifetime, ResolveSuit(suitId), Time.time);
            return true;
        }

        /// <summary>
        /// Host: appends the current pose of every live piece to the entry for its deathId, ship-
        /// relative for pieces that ride the ship.
        /// </summary>
        internal static void CapturePoses(BloodFXGibSnapshot snapshot)
        {
            if (snapshot == null || _liveCount == 0)
                return;

            Transform elevator = ResolveElevator();
            for (int e = 0; e < snapshot.Count; e++)
            {
                BloodFXGibSnapshot.Entry entry = snapshot[e];
                for (int i = 0; i < _liveCount; i++)
                {
                    Piece piece = Live[i];
                    if (piece.DeathId != entry.DeathId || piece.Instance == null || piece.Variant > byte.MaxValue)
                        continue;

                    Transform transform = piece.Transform;
                    bool shipLocal = piece.InShip && elevator != null && transform.parent == elevator;
                    Vector3 position = shipLocal ? transform.localPosition : transform.position;
                    Quaternion rotation = shipLocal ? transform.localRotation : transform.rotation;
                    var pose = new BloodFXGibSnapshot.Piece(
                        piece.Category,
                        (byte)piece.Variant,
                        shipLocal,
                        new BloodFXGibVec3(position.x, position.y, position.z),
                        rotation.x,
                        rotation.y,
                        rotation.z,
                        rotation.w);
                    if (!entry.TryAddPiece(pose))
                        break;
                }
            }
        }

        /// <summary>
        /// Per frame, from the BloodFX runtime driver. Free when no piece is live and no report or
        /// frame sample waits.
        /// </summary>
        internal static void Tick()
        {
            if (_pendingReports > 0)
                WriteDueReports(Time.frameCount);

            if (BloodFXGibFrameCost.HasPendingSamplers)
                BloodFXGibFrameCost.SampleFrames(Time.frameCount);

            if (_liveCount == 0)
                return;

            if (_root == null)
            {
                // Something destroyed the pool root and the pooled instances with it.
                ForgetPool();
                return;
            }

            float now = Time.time;
            float deltaTime = Time.deltaTime;
            StartOfRound round = StartOfRound.Instance;
            Collider shipBounds = round != null ? round.shipBounds : null;
            Transform elevator = round != null ? round.elevatorTransform : null;

            for (int i = _liveCount - 1; i >= 0; i--)
            {
                Piece piece = Live[i];
                if (piece.Instance == null)
                {
                    RemoveLive(i);
                    continue;
                }

                float age = now - piece.SpawnedAt;
                float remaining = piece.Lifetime - age;
                if (remaining <= 0f)
                {
                    Return(i);
                    continue;
                }

                if (piece.Flying)
                    Simulate(piece, age, deltaTime, shipBounds, elevator);

                if (remaining < ShrinkSeconds)
                    piece.Transform.localScale = piece.ShrinkFrom * (remaining / ShrinkSeconds);
            }
        }

        /// <summary>Round clear: every live piece goes back to the pool.</summary>
        internal static void ReturnAll()
        {
            if (_root == null)
            {
                ForgetPool();
                return;
            }

            for (int i = _liveCount - 1; i >= 0; i--)
                Return(i);
        }

        // ------------------------------------------------------------------ simulation

        private static void Launch(
            Piece piece,
            uint deathId,
            Vector3 position,
            Quaternion rotation,
            Vector3 velocity,
            Vector3 spin,
            float lifetime,
            Material suit,
            float now)
        {
            Transform transform = piece.Transform;
            transform.SetPositionAndRotation(position, rotation);
            transform.localScale = piece.BaseScale;
            piece.ShrinkFrom = piece.BaseScale;
            Dress(piece, suit);

            piece.DeathId = deathId;
            piece.SpawnedAt = now;
            piece.Lifetime = lifetime;
            piece.SlowFor = 0f;
            piece.Flying = true;
            piece.InShip = false;
            piece.Instance.SetActive(true);

            Rigidbody body = piece.Body;
            body.isKinematic = false;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;
            body.position = position;
            body.rotation = rotation;
            body.velocity = velocity;
            body.angularVelocity = spin;
            piece.Collider.enabled = true;
            body.WakeUp();

            if (piece.Probe != null)
                piece.Probe.Arm(deathId);
        }

        private static void Simulate(Piece piece, float age, float deltaTime, Collider shipBounds, Transform elevator)
        {
            Rigidbody body = piece.Body;
            bool settled = age >= MaxFlightSeconds || body.IsSleeping();
            if (!settled)
            {
                if (body.velocity.sqrMagnitude < SettleSpeed * SettleSpeed)
                {
                    piece.SlowFor += deltaTime;
                    settled = piece.SlowFor >= SettleAfterSeconds;
                }
                else
                {
                    piece.SlowFor = 0f;
                }
            }

            if (settled)
                Settle(piece, shipBounds, elevator);
        }

        private static void Settle(Piece piece, Collider shipBounds, Transform elevator)
        {
            Rigidbody body = piece.Body;
            body.velocity = Vector3.zero;
            body.angularVelocity = Vector3.zero;
            body.collisionDetectionMode = CollisionDetectionMode.Discrete;
            body.isKinematic = true;

            // A resting piece may ride the ship's transform; interpolation would fight that move.
            body.interpolation = RigidbodyInterpolation.None;
            piece.Collider.enabled = false;
            piece.Flying = false;
            if (piece.Probe != null)
                piece.Probe.Disarm();

            if (BloodFXDirector.IsInShip(shipBounds, elevator, piece.Transform.position))
            {
                piece.Transform.SetParent(elevator, true);
                piece.ShrinkFrom = piece.Transform.localScale;
                piece.InShip = true;
            }
        }

        // ------------------------------------------------------------------ pool

        private static Piece Take(BloodFXGibCategory category, int variant)
        {
            GameObject[] prefabs = Prefabs[(int)category];
            if (prefabs == null || variant < 0 || variant >= prefabs.Length || prefabs[variant] == null)
                return null;

            EnsureRoot();

            if (_liveCount == MaxLivePieces)
                Return(OldestLive());

            GameObject prefab = prefabs[variant];
            Piece piece = null;
            if (Free.TryGetValue(prefab, out Stack<Piece> free))
            {
                while (free.Count > 0 && piece == null)
                {
                    Piece candidate = free.Pop();
                    if (candidate.Instance != null)
                        piece = candidate;
                }
            }

            if (piece == null)
                piece = Create(prefab, category, variant);
            if (piece == null)
                return null;

            piece.Serial = ++_serial;
            Live[_liveCount++] = piece;
            return piece;
        }

        private static Piece Create(GameObject prefab, BloodFXGibCategory category, int variant)
        {
            GameObject instance = UnityEngine.Object.Instantiate(prefab, _root, false);
            instance.SetActive(false);

            // The loader admitted only prefabs with exactly one root primitive collider and one
            // MeshRenderer; anything else here is a bundle the contract check did not see.
            Collider collider = instance.GetComponent<Collider>();
            MeshRenderer renderer = instance.GetComponentInChildren<MeshRenderer>(true);
            if (collider == null || renderer == null)
            {
                UnityEngine.Object.Destroy(instance);
                if (!_badPrefabWarned)
                {
                    _badPrefabWarned = true;
                    BloodFXBootstrap.Log?.LogWarning(
                        LogPrefix + $"Gib prefab '{prefab.name}' has no root collider or no MeshRenderer; its pieces are skipped.");
                }

                return null;
            }

            instance.name = Names[(int)category];
            PrepareHierarchy(instance.transform);

            collider.isTrigger = false;
            collider.includeLayers = IncludeLayers;
            collider.excludeLayers = ExcludeLayers;
            collider.layerOverridePriority = LayerOverridePriority;
            collider.enabled = false;

            Rigidbody body = instance.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = true;
            body.collisionDetectionMode = CollisionDetectionMode.Discrete;
            body.interpolation = RigidbodyInterpolation.None;
            body.maxAngularVelocity = MaxAngularSpeed;
            body.maxDepenetrationVelocity = MaxDepenetrationSpeed;

            bool recognizable = category != BloodFXGibCategory.Chunk;
            Material[] authored = renderer.sharedMaterials;

            // Every piece may leave one blood mark on its first impact (#1301: chunks too, so a gib
            // death leaves blood where its flesh lands, on the floor or a wall) and plays the landing
            // sound; a chunk's is quieter (BloodFXGibAudio.PlayLand).
            BloodFXGibImpactProbe probe = instance.AddComponent<BloodFXGibImpactProbe>();
            probe.IsChunk = !recognizable;
            var piece = new Piece
            {
                Prefab = prefab,
                Instance = instance,
                Transform = instance.transform,
                Body = body,
                Collider = collider,
                Renderer = renderer,
                Authored = authored,
                Dressed = recognizable ? new Material[authored.Length] : null,
                Probe = probe,
                BaseScale = instance.transform.localScale,
                Category = category,
                Variant = variant
            };
            return piece;
        }

        private static void Return(int liveIndex)
        {
            Piece piece = Live[liveIndex];
            RemoveLive(liveIndex);
            if (piece.Instance != null)
                Bank(piece);
        }

        /// <summary>Puts <paramref name="piece"/> back in its prefab's free list: inactive, at rest, under the pool root.</summary>
        private static void Bank(Piece piece)
        {
            Rigidbody body = piece.Body;
            if (!body.isKinematic)
            {
                body.velocity = Vector3.zero;
                body.angularVelocity = Vector3.zero;
                body.collisionDetectionMode = CollisionDetectionMode.Discrete;
                body.isKinematic = true;
                body.interpolation = RigidbodyInterpolation.None;
            }

            piece.Collider.enabled = false;
            if (piece.Probe != null)
                piece.Probe.Disarm();

            piece.Transform.SetParent(_root, false);
            piece.Transform.localScale = piece.BaseScale;
            if (piece.Dressed != null)
                piece.Renderer.sharedMaterials = piece.Authored;

            piece.Instance.SetActive(false);
            piece.DeathId = 0u;
            piece.Flying = false;
            piece.InShip = false;

            if (!Free.TryGetValue(piece.Prefab, out Stack<Piece> free))
            {
                free = new Stack<Piece>();
                Free[piece.Prefab] = free;
            }

            free.Push(piece);
        }

        private static void RemoveLive(int liveIndex)
        {
            _liveCount--;
            Live[liveIndex] = Live[_liveCount];
            Live[_liveCount] = null;
        }

        private static int OldestLive()
        {
            int oldest = 0;
            for (int i = 1; i < _liveCount; i++)
            {
                if (Live[i].Serial < Live[oldest].Serial)
                    oldest = i;
            }

            return oldest;
        }

        /// <summary>
        /// The pool root is gone (destroyed by something else): drop every reference, and destroy
        /// any live piece that survived it on the ship, so the next spawn starts clean.
        /// </summary>
        private static void ForgetPool()
        {
            for (int i = 0; i < _liveCount; i++)
            {
                if (Live[i].Instance != null)
                    UnityEngine.Object.Destroy(Live[i].Instance);
            }

            Array.Clear(Live, 0, Live.Length);
            _liveCount = 0;
            Free.Clear();
            _root = null;
        }

        // ------------------------------------------------------------------ prewarm (#1301 G4)

        /// <summary>
        /// The pool root, made on first use. Kept across scene loads like the runtime driver: pieces
        /// outlive no round (every round clear, disconnect included, returns them), so only the pool
        /// persists.
        /// </summary>
        private static void EnsureRoot()
        {
            if (_root != null)
                return;

            ForgetPool();
            var root = new GameObject(RootName);
            UnityEngine.Object.DontDestroyOnLoad(root);
            _root = root.transform;
        }

        /// <summary>
        /// Round-start top-up (<see cref="BloodFXGibPrewarm"/>): creates only the pieces each
        /// prefab's free list lacks for <see cref="BloodFXGibPrewarmPlan.PieceTarget"/>, through
        /// <see cref="Create"/>, and banks them exactly as a returned piece. Returns how many it
        /// added; 0 without a complete kit or when every free list is full.
        /// </summary>
        internal static int Prewarm(in BloodFXGibPrewarmTargets targets)
        {
            if (!targets.Enabled || !RefreshPrefabs())
                return 0;

            EnsureRoot();
            int added = 0;
            for (int category = 0; category < BloodFXGibLayout.CategoryCount; category++)
            {
                GameObject[] prefabs = Prefabs[category];
                for (int variant = 0; variant < VariantCounts[category]; variant++)
                {
                    GameObject prefab = prefabs[variant];
                    if (prefab == null)
                        continue;

                    int target = BloodFXGibPrewarmPlan.PieceTarget(targets, VariantCounts, (BloodFXGibCategory)category, variant);
                    int missing = BloodFXGibPrewarmPlan.TopUp(target, CountBanked(prefab));
                    for (int i = 0; i < missing; i++)
                    {
                        Piece piece = Create(prefab, (BloodFXGibCategory)category, variant);
                        if (piece == null)
                            break;

                        Bank(piece);
                        added++;
                    }
                }
            }

            return added;
        }

        /// <summary>Banked pieces of <paramref name="prefab"/> whose instance still exists.</summary>
        private static int CountBanked(GameObject prefab)
        {
            if (!Free.TryGetValue(prefab, out Stack<Piece> free))
                return 0;

            int count = 0;
            foreach (Piece piece in free)
            {
                if (piece.Instance != null)
                    count++;
            }

            return count;
        }

        private static readonly List<Piece> WarmLent = new List<Piece>();

        /// <summary>
        /// The warm draw (<see cref="BloodFXGibPrewarm"/>): one banked instance of every piece
        /// prefab the bank holds, active under <paramref name="rig"/> in a small grid around its
        /// origin and dressed in <paramref name="suit"/> exactly as a launch dresses it. Appends each
        /// instance to <paramref name="lent"/> and returns the count; <see cref="ReturnWarmDraw"/>
        /// banks them again.
        /// </summary>
        internal static int LendWarmDraw(Transform rig, Material suit, List<GameObject> lent)
        {
            if (_root == null || rig == null)
                return 0;

            int count = 0;
            for (int category = 0; category < BloodFXGibLayout.CategoryCount; category++)
            {
                GameObject[] prefabs = Prefabs[category];
                for (int variant = 0; variant < VariantCounts[category]; variant++)
                {
                    GameObject prefab = prefabs[variant];
                    if (prefab == null || !Free.TryGetValue(prefab, out Stack<Piece> free))
                        continue;

                    Piece piece = null;
                    while (free.Count > 0 && piece == null)
                    {
                        Piece candidate = free.Pop();
                        if (candidate.Instance != null)
                            piece = candidate;
                    }

                    if (piece == null)
                        continue;

                    Transform transform = piece.Transform;
                    transform.SetParent(rig, false);
                    transform.localPosition = new Vector3((count % 6 - 2.5f) * 0.5f, (count / 6 - 1.5f) * 0.5f, 0f);
                    transform.localRotation = Quaternion.identity;
                    transform.localScale = piece.BaseScale;
                    Dress(piece, suit);
                    piece.Instance.SetActive(true);
                    WarmLent.Add(piece);
                    lent.Add(piece.Instance);
                    count++;
                }
            }

            return count;
        }

        /// <summary>Banks every piece <see cref="LendWarmDraw"/> lent (inactive, authored materials, under the pool root).</summary>
        internal static void ReturnWarmDraw()
        {
            for (int i = 0; i < WarmLent.Count; i++)
            {
                Piece piece = WarmLent[i];
                if (piece.Instance == null)
                    continue;

                if (_root == null)
                    UnityEngine.Object.Destroy(piece.Instance);
                else
                    Bank(piece);
            }

            WarmLent.Clear();
        }

        // ------------------------------------------------------------------ reports

        private static PieceReport[] CreateReports(int count)
        {
            var reports = new PieceReport[count];
            for (int i = 0; i < count; i++)
                reports[i] = new PieceReport();

            return reports;
        }

        /// <summary>A cleared report for the death being launched; when every slot waits, the oldest is written now.</summary>
        private static PieceReport OpenReport()
        {
            if (_pendingReports == Reports.Length)
                WriteReport(0, Time.frameCount);

            PieceReport report = Reports[_pendingReports];
            report.Clear();
            return report;
        }

        private static void WriteDueReports(int frame)
        {
            int i = 0;
            while (i < _pendingReports)
            {
                if (frame > Reports[i].Frame)
                    WriteReport(i, frame);
                else
                    i++;
            }
        }

        /// <summary>
        /// The Info line for one launched gib death, then the report leaves the queue (later ones
        /// move up; the instance is kept for reuse).
        /// </summary>
        private static void WriteReport(int index, int frame)
        {
            PieceReport report = Reports[index];
            Piece first = report.First;
            GameObject instance = first != null ? first.Instance : null;
            bool live = instance != null && first.Serial == report.FirstSerial && first.DeathId == report.DeathId && instance.activeSelf;
            int[] tally = report.Categories;
            string mode = report.Blast
                ? $"blast origin={BloodFXDirector.Format(report.Origin)} bodySpeed={report.BodySpeed:0.#}m/s"
                : $"layout bodySpeed={report.BodySpeed:0.#}m/s";

            // A first piece that is no longer live may already be another death's: its layer,
            // renderer and shader would describe that death, so only its state is reported.
            string firstState = "live=n";
            if (live)
            {
                Renderer renderer = first.Renderer;
                bool drawn = renderer != null;
                Material material = drawn ? renderer.sharedMaterial : null;
                Shader shader = material != null ? material.shader : null;
                firstState = $"layer={instance.layer} rendererEnabled={YesNo(drawn && renderer.enabled)} "
                             + $"visibleNow={YesNo(drawn && renderer.isVisible)} live=y "
                             + $"shader='{(shader != null ? shader.name : "<none>")}'";
            }

            BloodFXBootstrap.Log?.LogInfo(
                LogPrefix + $"Gib death #{report.DeathId} pieces, {frame - report.Frame} frame(s) after launch: mode={mode} "
                + $"feet={BloodFXDirector.Format(report.Feet)} launched={report.Launched}/{report.Requested} "
                + $"armL={tally[(int)BloodFXGibCategory.ArmLeft]} armR={tally[(int)BloodFXGibCategory.ArmRight]} "
                + $"legL={tally[(int)BloodFXGibCategory.LegLeft]} legR={tally[(int)BloodFXGibCategory.LegRight]} "
                + $"torso={tally[(int)BloodFXGibCategory.Torso]} pelvis={tally[(int)BloodFXGibCategory.Pelvis]} "
                + $"chunk={tally[(int)BloodFXGibCategory.Chunk]} stillLive={CountLive(report.DeathId)}; "
                + $"first={(first != null ? first.Category.ToString() : "none")} launchedAt={BloodFXDirector.Format(report.FirstPosition)} "
                + $"launchSpeed={report.FirstSpeed:0.#}m/s {firstState}."
                + FormatStageMs(report.PiecesTicks, report.DecalTicks, report.WallTicks, report.PlumeTicks, report.AudioTicks, report.TotalTicks));

            report.Clear();
            for (int i = index; i < _pendingReports - 1; i++)
                Reports[i] = Reports[i + 1];

            Reports[_pendingReports - 1] = report;
            _pendingReports--;
        }

        private static int CountLive(uint deathId)
        {
            int count = 0;
            for (int i = 0; i < _liveCount; i++)
            {
                if (Live[i].DeathId == deathId && Live[i].Instance != null)
                    count++;
            }

            return count;
        }

        private static string YesNo(bool value)
        {
            return value ? "y" : "n";
        }

        /// <summary>
        /// The gib frame's stage costs, appended to its pieces Info line:
        /// <c> ms: pieces=… decals=… walls=… plume=… audio=… total=…</c>.
        /// </summary>
        private static string FormatStageMs(long pieces, long decals, long walls, long plume, long audio, long total)
        {
            return " ms: pieces=" + TicksToMs(pieces) + " decals=" + TicksToMs(decals) + " walls=" + TicksToMs(walls)
                   + " plume=" + TicksToMs(plume) + " audio=" + TicksToMs(audio) + " total=" + TicksToMs(total);
        }

        private static string TicksToMs(long ticks)
        {
            double ms = ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            return ms.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>Reads the gib kit into the layout tables. False without a complete kit.</summary>
        private static bool RefreshPrefabs()
        {
            if (!BloodFXAssets.HasGibAssets)
                return false;

            SetCategory(BloodFXGibCategory.Head, BloodFXAssets.GibHeadPrefabs);
            SetCategory(BloodFXGibCategory.ArmLeft, BloodFXAssets.GibArmLeftPrefabs);
            SetCategory(BloodFXGibCategory.ArmRight, BloodFXAssets.GibArmRightPrefabs);
            SetCategory(BloodFXGibCategory.LegLeft, BloodFXAssets.GibLegLeftPrefabs);
            SetCategory(BloodFXGibCategory.LegRight, BloodFXAssets.GibLegRightPrefabs);
            SetCategory(BloodFXGibCategory.Chunk, BloodFXAssets.GibChunkPrefabs);
            SetCategory(BloodFXGibCategory.Torso, BloodFXAssets.GibTorsoPrefabs);
            SetCategory(BloodFXGibCategory.Pelvis, BloodFXAssets.GibPelvisPrefabs);
            return true;
        }

        private static void SetCategory(BloodFXGibCategory category, GameObject[] prefabs)
        {
            Prefabs[(int)category] = prefabs;
            VariantCounts[(int)category] = prefabs != null ? prefabs.Length : 0;
        }

        /// <summary>Layer 12 and Untagged on the whole instance: no vanilla tag or layer check may match a gib.</summary>
        private static void PrepareHierarchy(Transform node)
        {
            node.gameObject.layer = GibLayer;
            node.gameObject.tag = UntaggedTag;
            for (int i = 0; i < node.childCount; i++)
                PrepareHierarchy(node.GetChild(i));
        }

        private static void Dress(Piece piece, Material suit)
        {
            if (piece.Dressed == null)
                return;

            if (suit == null || piece.Authored.Length == 0)
            {
                piece.Renderer.sharedMaterials = piece.Authored;
                return;
            }

            Array.Copy(piece.Authored, piece.Dressed, piece.Authored.Length);
            piece.Dressed[0] = suit;
            piece.Renderer.sharedMaterials = piece.Dressed;
        }

        /// <summary>The victim's suit material, or null for an unknown suit. Also used by the grabbable head (#1301).</summary>
        internal static Material ResolveSuit(int suitId)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.unlockablesList == null || round.unlockablesList.unlockables == null)
                return null;

            List<UnlockableItem> unlockables = round.unlockablesList.unlockables;
            if (suitId < 0 || suitId >= unlockables.Count || unlockables[suitId] == null)
                return null;

            return unlockables[suitId].suitMaterial;
        }

        private static Transform ResolveElevator()
        {
            StartOfRound round = StartOfRound.Instance;
            return round != null ? round.elevatorTransform : null;
        }

        private static Vector3 ToVector(in BloodFXGibVec3 value)
        {
            return new Vector3(value.X, value.Y, value.Z);
        }

        /// <summary>One pooled instance and its simulation state.</summary>
        private sealed class Piece
        {
            internal GameObject Prefab;
            internal GameObject Instance;
            internal Transform Transform;
            internal Rigidbody Body;
            internal Collider Collider;
            internal Renderer Renderer;
            internal Material[] Authored;
            internal Material[] Dressed;
            internal BloodFXGibImpactProbe Probe;
            internal Vector3 BaseScale;

            /// <summary>The local scale the end-of-life shrink starts from (it changes when the piece joins the ship).</summary>
            internal Vector3 ShrinkFrom;
            internal BloodFXGibCategory Category;
            internal int Variant;

            internal uint DeathId;
            internal uint Serial;
            internal float SpawnedAt;
            internal float Lifetime;
            internal float SlowFor;
            internal bool Flying;
            internal bool InShip;
        }

        /// <summary>What one launched gib death's Info line needs, kept for a frame.</summary>
        private sealed class PieceReport
        {
            internal readonly int[] Categories = new int[BloodFXGibLayout.CategoryCount];
            internal uint DeathId;
            internal int Frame;
            internal bool Blast;
            internal Vector3 Origin;
            internal float BodySpeed;
            internal Vector3 Feet;
            internal int Launched;
            internal int Requested;
            internal Piece First;
            internal uint FirstSerial;
            internal Vector3 FirstPosition;
            internal float FirstSpeed;
            internal long PiecesTicks;
            internal long DecalTicks;
            internal long WallTicks;
            internal long PlumeTicks;
            internal long AudioTicks;
            internal long TotalTicks;

            internal void Clear()
            {
                Array.Clear(Categories, 0, Categories.Length);
                DeathId = 0u;
                Frame = 0;
                Blast = false;
                Origin = Vector3.zero;
                BodySpeed = 0f;
                Feet = Vector3.zero;
                Launched = 0;
                Requested = 0;
                First = null;
                FirstSerial = 0u;
                FirstPosition = Vector3.zero;
                FirstSpeed = 0f;
                PiecesTicks = 0L;
                DecalTicks = 0L;
                WallTicks = 0L;
                PlumeTicks = 0L;
                AudioTicks = 0L;
                TotalTicks = 0L;
            }
        }
    }
}
