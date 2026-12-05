using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Ordinary player body wounds (#1301): one wound per distinct canonical hit, spread across the
    /// torso, arms and legs, carried onto the corpse at death, and mirrored onto the first-person arms
    /// so the local player can see a wound on their own arm.
    ///
    /// Wounds live in the int-keyed Hits store (<see cref="BloodFXDecalRegistry.RegisterBodyWound"/>),
    /// keyed on the player, under "Max Blood On Each Player". That key never changes when the wounds
    /// move to the corpse, so the cap, FIFO and respawn clear keep meaning "this player's blood".
    ///
    /// Event-driven like the rest of the plugin, with one exception: the local body gate (#1843)
    /// watches the local player's own LOD0 body every frame and switches that player's projectors
    /// only when its state changes. Rig lookups walk a hierarchy once per player (and once per
    /// corpse) and are cached.
    /// </summary>
    internal static class BloodFXBodyWounds
    {
        // Torso geometry is the single-stamp geometry this replaced, unchanged. The volume hugs the
        // suit and projects INWARD: the spawn point sits just outside the suit and the box runs from
        // FrontMargin outside it to Depth inside, stopping short of the spine so it cannot punch
        // through onto the back. Anything poking out in front of the chest paints whatever is held
        // there (the revolver in the first in-game test). Dark red on a dark suit needs presence at
        // third-person distance, which is why the widths are generous.
        private static readonly BloodFXBodyDecals.Profile TorsoProfile =
            new BloodFXBodyDecals.Profile(0.26f, 0.28f, 0.42f, 0.24f, 0.04f, 1.15f);

        // Limbs follow the same rule at limb scale. The ragdoll's limb capsules are ~0.08 m (arms) and
        // ~0.10 m (legs) in radius, so the spawn point sits just outside them and the depth ends near
        // the bone axis, short of the far side of the limb. Widths stay below the torso's.
        private static readonly BloodFXBodyDecals.Profile ArmProfile =
            new BloodFXBodyDecals.Profile(0.12f, 0.15f, 0.22f, 0.12f, 0.03f, 1.15f);

        private static readonly BloodFXBodyDecals.Profile LegProfile =
            new BloodFXBodyDecals.Profile(0.14f, 0.17f, 0.26f, 0.14f, 0.03f, 1.15f);

        // Player.prefab: metarig > spine (holds thigh.L/thigh.R) > spine.001 (lowerSpine) > ...; the
        // first-person arms rig is a sibling of spine under metarig.
        private const string BodyRigRootName = "spine";

        private static readonly Dictionary<int, PlayerRig> PlayerRigs = new Dictionary<int, PlayerRig>(4);
        private static readonly Dictionary<int, CorpseRig> CorpseRigs = new Dictionary<int, CorpseRig>(4);
        private static readonly List<Transform> RigScratch = new List<Transform>(64);
        private static readonly List<GameObject> WoundScratch = new List<GameObject>(16);
        private static readonly List<int> StaleCorpses = new List<int>(4);

        // #1843 local body gate. The tick delegate is cached so registering it allocates once.
        // _gatedKey is the local player the gate last ran for (0: none, never an instance id);
        // _gatedLive is what it last applied to that player's decals, valid once _gateApplied.
        private const int NoGatedPlayer = 0;
        private static readonly System.Action LocalBodyGateTick = TickLocalBodyGate;
        private static bool _gateTickAdded;
        private static int _gatedKey = NoGatedPlayer;
        private static bool _gatedLive;
        private static bool _gateApplied;

        // ------------------------------------------------------------------ entry points

        /// <summary>
        /// One canonical hit on a living player's own rig. <paramref name="direction"/> is the
        /// direction the hit travelled (zero when unknown). An arm wound on the local, living owner
        /// also gets its first-person mirror.
        /// </summary>
        internal static void AddHitWound(PlayerControllerB player, Vector3 direction, bool heavy, string path)
        {
            int cap = BloodFXDecalRegistry.BodyWoundCap;
            if (player == null || cap == 0 || !BloodFXAssets.HasBodyPrefabs)
                return;

            GameObject prefab = BloodFXAssets.BodyPrefab;
            if (prefab == null)
                return;

            PlayerRig rig = ResolvePlayerRig(player);
            int wound = BloodFXWoundBones.Select(Random.value, FacingSide(player.thisPlayerBody, direction));
            Transform bone = rig.Body[wound];
            if (bone == null)
            {
                // A rig missing the chosen bone (model-replacement mods move or rename some) falls back to
                // the chest, then to whatever torso anchor the player exposes.
                wound = BloodFXWoundBones.Chest;
                bone = rig.Body[wound] != null ? rig.Body[wound] : ResolveTorsoAnchor(player);
            }

            if (bone == null)
            {
                BloodFXBootstrap.Trace(
                    $"wound ABORTED (no rig bone) player='{BloodFXDecalSurfaces.SafeName(player)}' path={path}.");
                return;
            }

            // "Can this suit show blood" audit and the per-renderer receiver repair (a no-op for
            // every vanilla suit).
            BloodFXDecalSurfaces.AuditPlayerMaterials(player);
            BloodFXDecalSurfaces.EnsurePlayerReceivesDecals(player);

            int key = player.GetInstanceID();

            // The last slot draws from the same body pool but at full width, so a repeatedly wounded
            // player reads as soaked rather than as separate spots. (A dedicated "accumulation" prefab
            // was retired in the 2026-07-31 asset audit: it shared the floor-puddle material.)
            bool final = BloodFXDecalRegistry.BodyCount(key) >= cap - 1;
            GameObject instance = Place(
                bone,
                rig.Body[BloodFXWoundBones.SegmentEndOf(wound)],
                wound,
                direction,
                heavy,
                final,
                prefab,
                out float size,
                out Vector3 surface);

            // First-person arms render only for the local owner while alive (the body renderer is
            // shadows-only for them), so this is the only way they ever see an arm wound.
            GameObject mirror = null;
            if (BloodFXWoundBones.IsArm(wound) && IsLocalLivingOwner(player))
            {
                Transform armsBone = rig.Arms[wound];
                if (armsBone != null)
                    mirror = BloodFXBodyDecals.MirrorOnto(instance, armsBone);
            }

            // #1843: after the mirror clone, which copies the projector's enabled state.
            GateNewLiveRigDecal(player, instance);

            BloodFXDecalRegistry.RegisterBodyWound(key, instance, mirror);

            if (!BloodFXBootstrap.Verbose)
                return;

            BloodFXBootstrap.Trace(
                $"wound player='{BloodFXDecalSurfaces.SafeName(player)}' bone='{bone.name}' "
                + $"pos={BloodFXDirector.Format(surface)} prefab='{prefab.name}' size={size:0.###} "
                + $"heavy={(heavy ? "y" : "n")} final={(final ? "y" : "n")} mirror={(mirror != null ? "y" : "n")} "
                + $"dirKnown={(direction.sqrMagnitude > 0.0001f ? "y" : "n")} path={path} "
                + $"count={BloodFXDecalRegistry.BodyCount(key)}/{cap} "
                + BloodFXDirector.DescribeProjector(instance) + ".");
        }

        /// <summary>
        /// The death stamp, on the corpse. Counted in the player's own Hits store like any wound.
        /// Never called for a body-less death: the live rig is hidden from then until respawn.
        /// </summary>
        internal static void AddDeathWound(PlayerControllerB player, DeadBodyInfo body, Vector3 direction)
        {
            int cap = BloodFXDecalRegistry.BodyWoundCap;
            if (player == null || body == null || cap == 0 || !BloodFXAssets.HasBodyPrefabs)
                return;

            GameObject prefab = BloodFXAssets.BodyPrefab;
            if (prefab == null)
                return;

            Transform[] bones = ResolveCorpseRig(body);

            // The corpse is spawned with the player's own rotation (SpawnDeadBody), so the player's
            // right axis at death is the corpse's initial one.
            int wound = BloodFXWoundBones.Select(Random.value, FacingSide(player.thisPlayerBody, direction));
            Transform bone = bones[wound];
            if (bone == null)
            {
                wound = BloodFXWoundBones.Chest;
                bone = bones[wound];
            }

            if (bone == null)
            {
                BloodFXBootstrap.Trace(
                    $"death wound ABORTED (corpse has no rig bone) player='{BloodFXDecalSurfaces.SafeName(player)}' "
                    + $"corpse='{body.name}'.");
                return;
            }

            int key = player.GetInstanceID();
            bool final = BloodFXDecalRegistry.BodyCount(key) >= cap - 1;
            GameObject instance = Place(
                bone,
                bones[BloodFXWoundBones.SegmentEndOf(wound)],
                wound,
                direction,
                true,
                final,
                prefab,
                out float size,
                out Vector3 surface);
            BloodFXDecalRegistry.RegisterBodyWound(key, instance, null);

            if (!BloodFXBootstrap.Verbose)
                return;

            BloodFXBootstrap.Trace(
                $"death wound player='{BloodFXDecalSurfaces.SafeName(player)}' corpse='{body.name}' "
                + $"bone='{bone.name}' pos={BloodFXDirector.Format(surface)} size={size:0.###} "
                + $"count={BloodFXDecalRegistry.BodyCount(key)}/{cap} "
                + BloodFXDirector.DescribeProjector(instance) + ".");
        }

        /// <summary>
        /// <c>PlayerControllerB.SpawnDeadBody</c> just created <paramref name="body"/> for
        /// <paramref name="player"/>: move every live wound onto the same-named corpse bone with its
        /// pose relative to the bone unchanged, and drop the first-person mirrors. A wound whose bone
        /// the corpse variant lacks is destroyed (it would only ever sit on the hidden live rig).
        /// Every moved wound's projector is switched on: a corpse is never gated (#1843), and the
        /// spectating owner sees it like everyone else.
        /// </summary>
        internal static void MoveToCorpse(PlayerControllerB player, DeadBodyInfo body)
        {
            if (player == null || body == null)
                return;

            int key = player.GetInstanceID();
            BloodFXDecalRegistry.DropBodyMirrors(key);

            WoundScratch.Clear();
            BloodFXDecalRegistry.CopyBodyWounds(key, WoundScratch);
            if (WoundScratch.Count == 0)
                return;

            Transform[] bones = ResolveCorpseRig(body);
            int moved = 0;
            int dropped = 0;
            for (int i = 0; i < WoundScratch.Count; i++)
            {
                GameObject wound = WoundScratch[i];
                Transform from = wound.transform.parent;
                int slot = from != null ? BloodFXWoundBones.SlotOf(from.name) : -1;
                Transform to = slot >= 0 ? bones[slot] : null;
                if (to == null)
                {
                    BloodFXDecalRegistry.RemoveBodyWound(key, wound);
                    dropped++;
                    continue;
                }

                BloodFXBodyDecals.MoveToBone(wound.transform, to);
                BloodFXBodyDecals.SetProjectorEnabled(wound, true);
                moved++;
            }

            WoundScratch.Clear();

            if (BloodFXBootstrap.Verbose)
            {
                BloodFXBootstrap.Trace(
                    $"corpse player='{BloodFXDecalSurfaces.SafeName(player)}' corpse='{body.name}' "
                    + $"woundsMoved={moved} woundsDropped={dropped}.");
            }
        }

        /// <summary>A body-less death: the arms renderer is off until respawn, so its mirrors go.</summary>
        internal static void DropMirrors(PlayerControllerB player)
        {
            if (player != null)
                BloodFXDecalRegistry.DropBodyMirrors(player.GetInstanceID());
        }

        /// <summary>
        /// Round end / disconnect: forget cached rigs (player objects are rebuilt on rejoin) and the
        /// local body gate's state. The round clear has already let go of every decal it switched.
        /// </summary>
        internal static void ResetTransientState()
        {
            PlayerRigs.Clear();
            CorpseRigs.Clear();
            WoundScratch.Clear();
            _gatedKey = NoGatedPlayer;
            _gateApplied = false;
        }

        // ------------------------------------------------------------------ local body gate (#1843)

        /// <summary>
        /// Spawn-time half of the local body gate: a decal just placed on <paramref name="player"/>'s
        /// live rig starts in the gate's current state, so one made while the owner's own body is
        /// shadows-only never paints the first-person arms or the floor for even a frame. Call it
        /// after any first-person mirror is cloned from the decal. Other players' decals keep the
        /// prefab's enabled projector: they are never gated.
        /// </summary>
        internal static void GateNewLiveRigDecal(PlayerControllerB player, GameObject decal)
        {
            if (player == null || decal == null || !IsLocalLivingOwner(player))
                return;

            // The tick has nothing to do until the local player carries a decal, so it is added on the
            // first one and then stays for the session (the driver keeps it across scenes).
            if (!_gateTickAdded)
            {
                _gateTickAdded = true;
                BloodFXRuntimeDriver.AddTick(LocalBodyGateTick);
            }

            BloodFXBodyDecals.SetProjectorEnabled(decal, BodyProjectorsLive(player));

            // Spawn and tick LOD0 reads differ if a mod sets ShadowCastingMode.On after Update; the tick aligns all.
            _gateApplied = false;
        }

        /// <summary>
        /// Transition half of the local body gate, once per frame. Allocation-free: a dictionary
        /// lookup when the local player carries nothing, three renderer reads otherwise, and the
        /// decals are switched only when the local player or the gate's answer changes, and once
        /// after each new local decal so the tick stays the one authority for all of them.
        ///
        /// Vanilla rewrites LOD0's shadows-only mode in <c>PlayerControllerB.Update</c> every frame,
        /// in no fixed order with this tick, so at a transition the tick may act one frame late.
        /// Decals spawned meanwhile are gated by <see cref="GateNewLiveRigDecal"/>.
        /// </summary>
        private static void TickLocalBodyGate()
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB local = round != null ? round.localPlayerController : null;
            int key = local != null ? local.GetInstanceID() : NoGatedPlayer;
            if (key != _gatedKey)
            {
                // The local player object changed (a rejoin rebuilds them): the one gated before is
                // a remote player or gone now, and remote decals are never gated.
                if (_gatedKey != NoGatedPlayer)
                    BloodFXDecalRegistry.SetBodyProjectors(_gatedKey, true, null);

                _gatedKey = key;
                _gateApplied = false;
            }

            // Nothing to switch. A decal placed later is gated as it spawns, and a stale answer here
            // only costs one idempotent pass on the next frame that has decals.
            if (key == NoGatedPlayer || !BloodFXDecalRegistry.CarriesBodyDecals(key))
                return;

            bool live = BodyProjectorsLive(local);
            if (_gateApplied && live == _gatedLive)
                return;

            _gatedLive = live;
            _gateApplied = true;

            // Switching off touches only decals on the live player, never a corpse's.
            BloodFXDecalRegistry.SetBodyProjectors(key, live, live ? null : local.transform);

            if (BloodFXBootstrap.Verbose)
            {
                BloodFXBootstrap.Trace(
                    $"body gate player='{BloodFXDecalSurfaces.SafeName(local)}' projectors={(live ? "on" : "off")} "
                    + $"count={BloodFXDecalRegistry.BodyCount(key)}.");
            }
        }

        /// <summary>
        /// <see cref="BloodFXWoundGate.BodyProjectorsLive"/> for <paramref name="player"/>: LOD0
        /// (<c>thisPlayerModel</c>) is drawn in colour when it is enabled, not force-rendered off and
        /// not shadows-only. A rig without LOD0 counts as hidden.
        /// </summary>
        private static bool BodyProjectorsLive(PlayerControllerB player)
        {
            SkinnedMeshRenderer body = player.thisPlayerModel;
            bool enabled = body != null && body.enabled && !body.forceRenderingOff;
            bool shadowsOnly = body != null
                               && body.shadowCastingMode == UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly;
            return BloodFXWoundGate.BodyProjectorsLive(IsLocalLivingOwner(player), enabled, shadowsOnly);
        }

        // ------------------------------------------------------------------ placement

        private static GameObject Place(
            Transform bone,
            Transform segmentEnd,
            int wound,
            Vector3 direction,
            bool heavy,
            bool final,
            GameObject prefab,
            out float size,
            out Vector3 surface)
        {
            BloodFXBodyDecals.Profile profile = ProfileFor(BloodFXWoundBones.RegionOf(wound));

            // #1843: a shin wound's box stays above the ankle, or a heavy one reaches the floor.
            BloodFXWoundBones.DrawSpan(
                wound,
                segmentEnd != null ? Vector3.Distance(bone.position, segmentEnd.position) : 0f,
                profile.MaxWidth * profile.HeavyScale,
                out float from,
                out float to);

            surface = BloodFXBodyDecals.SegmentSurface(
                bone,
                segmentEnd,
                Random.Range(from, to),
                direction,
                profile.Radius,
                out Vector3 inward);

            return BloodFXBodyDecals.SpawnAt(bone, surface, inward, in profile, final, heavy, prefab, out size);
        }

        private static BloodFXBodyDecals.Profile ProfileFor(BloodFXWoundRegion region)
        {
            switch (region)
            {
                case BloodFXWoundRegion.Arm: return ArmProfile;
                case BloodFXWoundRegion.Leg: return LegProfile;
                default: return TorsoProfile;
            }
        }

        /// <summary>
        /// Which side of <paramref name="body"/> faced a hit travelling along
        /// <paramref name="direction"/>. Only the horizontal component counts: a fall or a blow from
        /// above has no side.
        /// </summary>
        private static BloodFXBodySide FacingSide(Transform body, Vector3 direction)
        {
            if (body == null || direction.sqrMagnitude <= 0.0001f)
                return BloodFXWoundBones.FacingSide(false, 0.0);

            Vector3 from = -direction;
            from.y = 0f;
            if (from.sqrMagnitude <= 0.0001f)
                return BloodFXWoundBones.FacingSide(true, 0.0);

            return BloodFXWoundBones.FacingSide(true, Vector3.Dot(from.normalized, body.right));
        }

        private static bool IsLocalLivingOwner(PlayerControllerB player)
        {
            StartOfRound round = StartOfRound.Instance;
            return round != null
                   && round.localPlayerController == player
                   && player.isPlayerControlled
                   && !player.isPlayerDead;
        }

        private static Transform ResolveTorsoAnchor(PlayerControllerB player)
        {
            if (player.upperSpine != null)
                return player.upperSpine;
            if (player.lowerSpine != null)
                return player.lowerSpine;

            return null;
        }

        // ------------------------------------------------------------------ rigs

        /// <summary>
        /// The live body rig is searched under <see cref="ResolveBodyRigRoot"/>, never under
        /// <c>metarig</c>: the first-person arms rig is a sibling of <c>spine</c> there and carries the
        /// same bone names.
        /// </summary>
        private static PlayerRig ResolvePlayerRig(PlayerControllerB player)
        {
            int id = player.GetInstanceID();
            if (PlayerRigs.TryGetValue(id, out PlayerRig rig) && rig.Player == player && rig.Root != null)
                return rig;

            Transform root = ResolveBodyRigRoot(player);
            rig = new PlayerRig(player, root);
            FillRig(root, rig.Body);
            FillRig(player.playerModelArmsMetarig, rig.Arms);
            PlayerRigs[id] = rig;
            return rig;
        }

        /// <summary>
        /// The body rig's root: the transform named <c>spine</c> found walking up from
        /// <c>lowerSpine</c> (or <c>upperSpine</c>), stopping at the player root. In Player.prefab
        /// <c>lowerSpine</c> is <c>spine.001</c>, whose parent <c>spine</c> holds the thighs. A rig
        /// without that name falls back to <c>lowerSpine</c>'s parent (<c>upperSpine</c> without a
        /// lower one). Shared with the footprint foot lookup.
        /// </summary>
        internal static Transform ResolveBodyRigRoot(PlayerControllerB player)
        {
            if (player == null)
                return null;

            Transform start = player.lowerSpine != null ? player.lowerSpine : player.upperSpine;
            Transform playerRoot = player.transform;
            for (Transform current = start; current != null && current != playerRoot; current = current.parent)
            {
                if (current.name == BodyRigRootName)
                    return current;
            }

            return player.lowerSpine != null ? player.lowerSpine.parent : player.upperSpine;
        }

        /// <summary>
        /// Name map for one corpse, built once. The ragdoll root stands in for the player's
        /// <c>spine</c>; every wound bone below it keeps the player's name.
        /// </summary>
        private static Transform[] ResolveCorpseRig(DeadBodyInfo body)
        {
            int id = body.GetInstanceID();
            if (CorpseRigs.TryGetValue(id, out CorpseRig rig) && rig.Body == body)
                return rig.Bones;

            // Corpses are few and short-lived; drop the ones already destroyed before adding another.
            StaleCorpses.Clear();
            foreach (KeyValuePair<int, CorpseRig> entry in CorpseRigs)
            {
                if (entry.Value.Body == null)
                    StaleCorpses.Add(entry.Key);
            }

            for (int i = 0; i < StaleCorpses.Count; i++)
                CorpseRigs.Remove(StaleCorpses[i]);
            StaleCorpses.Clear();

            rig = new CorpseRig(body);
            FillRig(body.transform, rig.Bones);
            CorpseRigs[id] = rig;
            return rig.Bones;
        }

        /// <summary>First transform under <paramref name="root"/> with each rig slot's name.</summary>
        private static void FillRig(Transform root, Transform[] slots)
        {
            if (root == null)
                return;

            root.GetComponentsInChildren(true, RigScratch);
            for (int i = 0; i < RigScratch.Count; i++)
            {
                Transform candidate = RigScratch[i];
                int slot = BloodFXWoundBones.SlotOf(candidate.name);
                if (slot >= 0 && slots[slot] == null)
                    slots[slot] = candidate;
            }

            RigScratch.Clear();
        }

        private sealed class PlayerRig
        {
            internal readonly PlayerControllerB Player;
            internal readonly Transform Root;
            internal readonly Transform[] Body = new Transform[BloodFXWoundBones.RigSlotCount];
            internal readonly Transform[] Arms = new Transform[BloodFXWoundBones.RigSlotCount];

            internal PlayerRig(PlayerControllerB player, Transform root)
            {
                Player = player;
                Root = root;
            }
        }

        private sealed class CorpseRig
        {
            internal readonly DeadBodyInfo Body;
            internal readonly Transform[] Bones = new Transform[BloodFXWoundBones.RigSlotCount];

            internal CorpseRig(DeadBodyInfo body)
            {
                Body = body;
            }
        }
    }
}
