using System.Collections.Generic;
using UnityEngine;
using UnityEngine.VFX;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Creature wounds and the per-cut slash (#1439 W9-D1), and body blood marks on creatures, for
    /// other mods (Better Armory's chainsaw) through <see cref="BloodFXCreatureBlood"/>. Every
    /// visual is one of the blood pack's own VFX Graphs, converted unmodified by the bundle builder.
    ///
    /// <para><b>The wound set.</b> <c>gush</c> (the pack's VFX_ArteryHigh) is a child of the anchor
    /// bone at the caller's local pose, so it rides the bone with no polling, and spurts along the
    /// wound; every pulse fires it again. <c>gush_drip</c> (VFX_DrippingHigh) is a child of the
    /// gush and drips under it. <c>gush_splash</c> (VFX_Dripping_SplashHigh) splashes on the floor
    /// a downward ray finds under the wound, looked up again once the wound has moved
    /// <see cref="BloodFXCreatureWoundFloor.RecheckDistance"/>. All simulate in world space, so
    /// blood already shed stays where it fell. Drip and splash are optional parts: a bundle
    /// without them still plays the gush.</para>
    ///
    /// <para><b>The slash.</b> <c>gush_slash</c> (VFX_SlashHigh) fired along the cut, from a pool of
    /// <see cref="BloodFXCreatureSlashBook.PoolSize"/> shared by every key: by a wound's pulse, or
    /// on its own for a peer that sees a cut without a wound.</para>
    ///
    /// <para><b>Rules.</b> <see cref="BloodFXCreatureWoundBook{TAnchor,TInstance,TTint}"/> keeps
    /// keys, caps (2 per creature, 8 in total), far-first eviction, decal ranking, idle timeout
    /// and the pool; <see cref="BloodFXCreatureSlashBook"/> the slash pool and interval. This class
    /// feeds them time, distances and liveness and does the Unity half. Client-local presentation
    /// like the creature stream: nothing here is networked.</para>
    ///
    /// <para><b>Tint.</b> A tinted call moves each graph's exposed BloodColorMain,
    /// BloodColorSecondary and BloodSpecularColor (<see cref="BloodFXTint.ApplyGraphTint"/>); an
    /// untinted call on a graph that was never tinted writes nothing.</para>
    /// </summary>
    internal static class BloodFXCreatureWound
    {
        private const string PoolRootName = "Y4NGZCompany_BloodFXCreatureWounds";

        /// <summary>The artery graph throws along its local +X; this turns that onto the wound's +Z.</summary>
        private static readonly Quaternion GushThrowToForward = Quaternion.Euler(0f, -90f, 0f);

        private static readonly WoundRig Rig = new WoundRig();

        private static readonly BloodFXCreatureWoundBook<Transform, WoundSet, Color> Book =
            new BloodFXCreatureWoundBook<Transform, WoundSet, Color>(Rig);

        private static readonly BloodFXCreatureSlashBook SlashBook = new BloodFXCreatureSlashBook();

        private static readonly List<BloodFXCreatureStreamEnded> ScratchEnded = new List<BloodFXCreatureStreamEnded>(8);

        // Typed on Transform so Unity's destroyed-object null check applies inside the ledger.
        private static readonly System.Func<Transform, bool> AnchorAlive = anchor => anchor != null;

        private static readonly System.Func<WoundSet, float> ViewerDistance =
            wound => BloodFXDirector.CreatureStreamViewerDistance(wound.Gush.Transform.position, out _);

        private static readonly System.Action TickAction = Tick;
        private static bool _ticking;

        // The round-start prewarm's wound set (#1439 W10-1), lent outside the book until it is warm.
        private static WoundSet _prewarmSet;

        /// <summary>Open (or restart) the wound owned by <paramref name="key"/>; false when a gate declined it.</summary>
        internal static bool Begin(
            int key,
            Transform anchor,
            Vector3 localPoint,
            Vector3 localDirection,
            Color tint,
            float scale,
            string label)
        {
            BloodFXCreatureStreamSettings settings = Settings();
            bool available = settings.Enabled && GushAvailable();
            bool anchorAlive = anchor != null;
            var pose = new BloodFXCreatureWoundPose(
                localPoint.x, localPoint.y, localPoint.z, localDirection.x, localDirection.y, localDirection.z);

            float distance = 0f;
            int creatureId = 0;
            if (anchorAlive)
            {
                creatureId = CreatureRoot(anchor).GetInstanceID();
                if (pose.IsValid)
                    distance = BloodFXDirector.CreatureStreamViewerDistance(anchor.TransformPoint(localPoint), out _);
            }

            float sanitized = BloodFXCreatureMarkRule.SanitizeScale(scale);
            bool opened;
            BloodFXCreatureStreamRefusal refusal;
            ScratchEnded.Clear();
            try
            {
                opened = Book.TryBegin(
                    key,
                    creatureId,
                    anchorAlive ? anchor : null,
                    anchorAlive,
                    in pose,
                    distance,
                    Time.time,
                    in settings,
                    available,
                    sanitized,
                    in tint,
                    BloodFXTint.IsTinted(tint),
                    label,
                    ScratchEnded,
                    out refusal);
            }
            catch (System.Exception e)
            {
                TraceEnded(ScratchEnded);
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature wound key={key} label='{label}' failed to start "
                    + $"({e.GetType().Name}: {e.Message}); it is not shown.");
                return false;
            }

            TraceEnded(ScratchEnded);
            if (!opened)
            {
                if (BloodFXBootstrap.Verbose)
                {
                    BloodFXBootstrap.Trace(
                        $"creature wound REFUSED key={key} label='{label}' reason={refusal} "
                        + $"open={Book.OpenCount}/{settings.Max}.");
                }

                return false;
            }

            EnsureTicking();
            if (BloodFXBootstrap.Verbose)
            {
                BloodFXBootstrap.Trace(
                    $"creature wound START key={key} label='{label}' anchor='{anchor.name}' creature={creatureId} "
                    + $"local={BloodFXDirector.Format(localPoint)} dir={BloodFXDirector.Format(localDirection)} "
                    + $"scale={sanitized:0.##} tint=({tint.r:0.##},{tint.g:0.##},{tint.b:0.##},{tint.a:0.##}) "
                    + $"viewerDist={distance:0.#}m open={Book.OpenCount}/{settings.Max} "
                    + $"creatureOpen={Book.OpenFor(creatureId)}/{settings.PerCreature} idle={Book.IdleCount}.");
            }

            return true;
        }

        /// <summary>
        /// One pulse of the wound owned by <paramref name="key"/>: the gush fires again, a slash
        /// flies along <paramref name="cutDirection"/> (world; zero means no slash this pulse) and
        /// floor decals follow the ledger. A no-op when none is open.
        /// </summary>
        internal static void Pulse(int key, float intensity, Vector3 cutDirection)
        {
            if (Book.OpenCount == 0 || !Book.TryGetOpen(key, out WoundSet wound, out Color tint) || !Rig.IsUsable(wound))
                return;

            Transform gush = wound.Gush.Transform;
            Vector3 origin = gush.position;
            float distance = BloodFXDirector.CreatureStreamViewerDistance(origin, out bool inRange);
            Book.UpdateDistance(key, distance);

            BloodFXCreatureStreamSettings settings = Settings();
            if (!Book.TryPulse(key, intensity, Time.time, Random.value, inRange, in settings, out BloodFXCreatureStreamBeat beat))
                return;

            if (IsDirection(cutDirection))
                PlaySlash(key, origin, cutDirection, tint, wound.Scale);

            if (beat.PlaceDecal)
            {
                // The world direction the gush throws: its local +X (GushThrowToForward).
                int placed = BloodFXDirector.EmitCreatureStreamDecal(
                    key,
                    wound.CreatureRoot,
                    origin,
                    gush.right,
                    beat.Intensity,
                    BloodFXCreatureStreamLedger.DecalsPerSpray,
                    tint);
                Book.CountDecals(key, placed);
            }
        }

        /// <summary>Close the wound owned by <paramref name="key"/>, if one is open; its drops finish falling.</summary>
        internal static void End(int key, string reason)
        {
            if (Book.OpenCount == 0)
                return;

            bool described = Book.TryDescribe(key, out string label, out int beats, out int decals);
            if (!Book.End(key, Time.time) || !described || !BloodFXBootstrap.Verbose)
                return;

            BloodFXBootstrap.Trace(
                $"creature wound END key={key} label='{label}' pulses={beats} decals={decals} reason={reason}.");
        }

        /// <summary>
        /// One slash at <paramref name="point"/> along <paramref name="direction"/> (world), sized by
        /// <paramref name="scale"/>; false when a gate, the per-key interval or a missing asset
        /// declined it.
        /// </summary>
        internal static bool PlaySlash(int key, Vector3 point, Vector3 direction, Color tint, float scale)
        {
            if (!WoundsEnabled()
                || !BloodFXChuteRig.IsFinite(point)
                || !IsDirection(direction)
                || !SlashAvailable())
            {
                return false;
            }

            if (!SlashBook.TryPlay(key, Time.time, BloodFXTint.IsTinted(tint), out int slot, out BloodFXRendererTintStep step))
                return false;

            GraphPart slash = Rig.Slash(slot);
            if (slash == null)
                return false;

            // The first play activates the instance, which plays it; later plays fire it again.
            // Particles already out fly on in world space from where they were.
            bool first = !slash.Live;
            Transform transform = slash.Transform;
            if (first)
            {
                transform.SetParent(Rig.PoolRoot(), false);
                slash.Live = true;
            }

            Vector3 forward = direction.normalized;
            transform.SetPositionAndRotation(point, Quaternion.LookRotation(forward, UpFor(forward)));
            transform.localScale = Vector3.one * BloodFXCreatureMarkRule.SanitizeScale(scale);
            ApplyTintStep(slash, step, tint);
            if (!first)
                slash.Effect.Play();

            if (BloodFXBootstrap.Verbose)
            {
                BloodFXBootstrap.Trace(
                    $"creature slash key={key} slot={slot} at={BloodFXDirector.Format(point)} "
                    + $"dir={BloodFXDirector.Format(forward)} tint={step}.");
            }

            return true;
        }

        /// <summary>Round reset or plugin teardown: every wound, finishing ones included, is parked now.</summary>
        internal static void StopAll(string reason)
        {
            SlashBook.ResetKeys();
            if (Book.OpenCount == 0 && Book.FadingCount == 0)
                return;

            ScratchEnded.Clear();
            Book.ClearAll(reason, ScratchEnded);
            TraceEnded(ScratchEnded);
        }

        /// <summary>
        /// One body blood mark on a creature: a projector parented to <paramref name="anchor"/> at
        /// <paramref name="worldSurface"/>, projecting along <paramref name="worldDirection"/> (the
        /// direction the blow travelled, into the body; zero projects towards the anchor). Held to
        /// <see cref="BloodFXCreatureMarkRule.Cap"/> marks per creature key in the creature body
        /// channel, the oldest fading first. Null when nothing was placed.
        /// </summary>
        internal static GameObject PlaceBodyMark(
            int key,
            Transform anchor,
            Vector3 worldSurface,
            Vector3 worldDirection,
            Color tint,
            float scale,
            string label)
        {
            if (anchor == null
                || !(BloodFXBootstrap.Enabled?.Value ?? false)
                || !BloodFXAssets.IsAvailable
                || !BloodFXAssets.HasBodyPrefabs
                || !BloodFXChuteRig.IsFinite(worldSurface)
                || !BloodFXChuteRig.IsFinite(worldDirection))
            {
                return null;
            }

            int cap = BloodFXCreatureMarkRule.Cap(BloodFXBootstrap.CreatureBodyDecalCapValue);
            if (cap == 0)
                return null;

            float s = BloodFXCreatureMarkRule.SanitizeScale(scale);
            var profile = new BloodFXBodyDecals.Profile(
                BloodFXCreatureMarkRule.Radius * s,
                BloodFXCreatureMarkRule.MinWidth * s,
                BloodFXCreatureMarkRule.MaxWidth * s,
                BloodFXCreatureMarkRule.Depth * s,
                BloodFXCreatureMarkRule.FrontMargin,
                BloodFXCreatureMarkRule.HeavyScale);

            long channelKey = BloodFXDecalRegistry.ChannelFor(key, BodyChannel.Creature);
            bool final = BloodFXCreatureMarkRule.IsFinal(BloodFXDecalRegistry.BodyCount(channelKey), cap);
            GameObject instance = BloodFXBodyDecals.PlaceAt(
                channelKey, anchor, worldSurface, worldDirection, in profile, final, cap, label);
            BloodFXTint.ApplyDecalTint(instance, tint);
            return instance;
        }

        // ------------------------------------------------------------------ prewarm (#1439 W10-1)

        /// <summary>
        /// A wound set is idle, open or finishing: the wound graphs were made and have played, so
        /// <see cref="BloodFXCreaturePrewarm"/> leaves them out.
        /// </summary>
        internal static bool PrewarmWoundSetPooled => Book.IdleCount > 0 || Book.OpenCount > 0 || Book.FadingCount > 0;

        /// <summary>Slash slot <paramref name="slot"/> exists, made by the prewarm or by a play.</summary>
        internal static bool PrewarmSlashMade(int slot)
        {
            return Rig.HasSlash(slot);
        }

        /// <summary>
        /// Make one wound set outside the book for the prewarm, parked like any new set:
        /// <paramref name="gush"/> is the gush root (the drip is its child), <paramref name="splash"/>
        /// the splash root or null without that part. False when no set can be made or one is already lent.
        /// </summary>
        internal static bool PrewarmLendWoundSet(out GameObject gush, out GameObject splash)
        {
            gush = null;
            splash = null;
            if (_prewarmSet != null)
                return false;

            WoundSet set = Rig.Create();
            if (set == null)
                return false;

            _prewarmSet = set;
            gush = set.Gush.Root;
            splash = set.Splash != null ? set.Splash.Root : null;
            return true;
        }

        /// <summary>
        /// Park every part of the lent set the way the book parks a used set: under the inactive
        /// parked root (deactivating a graph clears its particles), the gush's pose reset.
        /// </summary>
        internal static void PrewarmParkWoundSet()
        {
            WoundSet set = _prewarmSet;
            if (set != null && IsIntact(set))
                Rig.Park(set, false);
        }

        /// <summary>
        /// Hand the lent set back. Warm and intact, it joins the book's idle pool (the next wound
        /// rents it instead of making one), within the pool's bound; otherwise what is left of it is
        /// destroyed, so a later prewarm makes and warms a whole set.
        /// </summary>
        internal static void PrewarmReturnWoundSet(bool warm)
        {
            WoundSet set = _prewarmSet;
            if (set == null)
                return;

            _prewarmSet = null;
            if (warm && IsIntact(set))
                Book.Adopt(set);
            else
                Rig.Destroy(set);
        }

        /// <summary>
        /// Make the graph for slash slot <paramref name="slot"/> (parked, inactive) for the prewarm and
        /// return its root. It stays out of the pool while lent, so a real slash meanwhile makes and
        /// plays a slot of its own. Null when the slot already exists or is lent, or the bundle has no
        /// slash graph.
        /// </summary>
        internal static GameObject PrewarmLendSlash(int slot)
        {
            return Rig.LendSlash(slot);
        }

        /// <summary>
        /// The lent slash graph into slot <paramref name="slot"/>, under the parked root and not live,
        /// its pose reset: the first real slash then activates and plays it exactly as it plays a new
        /// slot. Destroyed instead when a real slash filled the slot meanwhile.
        /// </summary>
        internal static void PrewarmReturnSlash(int slot)
        {
            Rig.ReturnSlash(slot);
        }

        private static bool IsIntact(WoundSet set)
        {
            return Rig.IsUsable(set)
                   && (set.Drip == null || set.Drip.Root != null)
                   && (set.Splash == null || set.Splash.Root != null);
        }

        private static void Tick()
        {
            if (Book.OpenCount == 0 && Book.FadingCount == 0)
                return;

            Book.UpdateDistances(ViewerDistance);
            ScratchEnded.Clear();
            Book.Tick(Time.time, AnchorAlive, ScratchEnded);
            TraceEnded(ScratchEnded);
        }

        private static void EnsureTicking()
        {
            if (_ticking)
                return;

            _ticking = true;
            BloodFXRuntimeDriver.AddTick(TickAction);
        }

        private static void TraceEnded(List<BloodFXCreatureStreamEnded> ended)
        {
            if (BloodFXBootstrap.Verbose)
            {
                for (int i = 0; i < ended.Count; i++)
                    BloodFXBootstrap.Trace($"creature wound END key={ended[i].Key} reason={ended[i].Reason}.");
            }

            ended.Clear();
        }

        /// <summary>Wounds and slashes obey the master switch and the creature streams switch.</summary>
        internal static bool WoundsEnabled()
        {
            return (BloodFXBootstrap.Enabled?.Value ?? false) && (BloodFXBootstrap.CreatureStreamsEnabled?.Value ?? true);
        }

        private static BloodFXCreatureStreamSettings Settings()
        {
            return BloodFXCreatureWoundBook<Transform, WoundSet, Color>.Settings(WoundsEnabled());
        }

        private static bool GushAvailable()
        {
            return BloodFXAssets.IsAvailable && First(BloodFXAssets.GushPrefabs) != null;
        }

        private static bool SlashAvailable()
        {
            return BloodFXAssets.IsAvailable && First(BloodFXAssets.GushSlashPrefabs) != null;
        }

        private static GameObject First(GameObject[] prefabs)
        {
            return prefabs != null && prefabs.Length > 0 ? prefabs[0] : null;
        }

        private static bool IsDirection(Vector3 direction)
        {
            return BloodFXChuteRig.IsFinite(direction) && direction.sqrMagnitude > 1e-8f;
        }

        /// <summary>An up vector that is never parallel to <paramref name="forward"/> (unit length).</summary>
        private static Vector3 UpFor(Vector3 forward)
        {
            return Mathf.Abs(forward.y) > 0.95f ? Vector3.forward : Vector3.up;
        }

        /// <summary>The creature an anchor bone belongs to: its <c>EnemyAI</c>, else the hierarchy root.</summary>
        private static Transform CreatureRoot(Transform anchor)
        {
            EnemyAI enemy = anchor.GetComponentInParent<EnemyAI>();
            return enemy != null ? enemy.transform : anchor.root;
        }

        /// <summary>
        /// Write <paramref name="step"/> to one graph. The authored colours are read the first time
        /// the graph is tinted, while it is active and carries no override yet.
        /// </summary>
        private static void ApplyTintStep(GraphPart part, BloodFXRendererTintStep step, Color tint)
        {
            if (part == null)
                return;

            if (step == BloodFXRendererTintStep.Apply)
            {
                if (!part.AuthoredRead)
                {
                    part.Tintable = BloodFXTint.ReadGraphColors(part.Effect, part.Authored);
                    part.AuthoredRead = true;
                }

                if (part.Tintable)
                    BloodFXTint.ApplyGraphTint(part.Effect, part.Authored, tint);
            }
            else if (step == BloodFXRendererTintStep.Clear)
            {
                BloodFXTint.ClearGraphTint(part.Effect);
            }
        }

        /// <summary>One pooled graph instance and its authored colours, read once.</summary>
        private sealed class GraphPart
        {
            internal GameObject Root;
            internal Transform Transform;
            internal VisualEffect Effect;
            internal readonly Vector4[] Authored = new Vector4[3];
            internal bool AuthoredRead;
            internal bool Tintable;

            /// <summary>Slash only: activated under the pool root, so a play fires it again.</summary>
            internal bool Live;
        }

        private enum SplashState
        {
            Parked,
            Playing,
            Stopped,
        }

        /// <summary>One pooled wound: the gush, its drip (a child of the gush) and its floor splash.</summary>
        private sealed class WoundSet
        {
            internal GraphPart Gush;
            internal GraphPart Drip;
            internal GraphPart Splash;
            internal Transform CreatureRoot;
            internal float Scale = 1f;
            internal SplashState SplashState;
            internal bool FloorChecked;
            internal Vector3 FloorOrigin;
        }

        /// <summary>The Unity half of the wound book over pooled <see cref="WoundSet"/>s, and the slash pool.</summary>
        private sealed class WoundRig : IBloodFXWoundRig<Transform, WoundSet, Color>
        {
            // The longest authored lifetime in the set, VFX_DrippingHigh's long drip system
            // Random(2.0, 2.2) s; gush and splash finish within 0.7 s (#1439 W11-B).
            private const float ReleaseDrainSeconds = 2.2f;

            private readonly GraphPart[] _slashes = new GraphPart[BloodFXCreatureSlashBook.PoolSize];

            // The prewarm's slash graphs (#1439 W10-1), out of the pool until returned.
            private readonly GraphPart[] _lentSlashes = new GraphPart[BloodFXCreatureSlashBook.PoolSize];
            private Transform _root;
            private Transform _parked;
            private int _created;

            public WoundSet Create()
            {
                GameObject gush = First(BloodFXAssets.GushPrefabs);
                if (gush == null)
                    return null;

                // Instantiated under the inactive parked root, so nothing plays until a wound uses it.
                Transform parked = Parked();
                string suffix = "_Wound" + _created.ToString();
                _created++;
                var wound = new WoundSet { Gush = NewPart(gush, parked, suffix) };
                GameObject drip = First(BloodFXAssets.GushDripPrefabs);
                if (drip != null)
                    wound.Drip = NewPart(drip, wound.Gush.Transform, suffix);

                GameObject splash = First(BloodFXAssets.GushSplashPrefabs);
                if (splash != null)
                    wound.Splash = NewPart(splash, parked, suffix);

                return wound;
            }

            public bool IsUsable(WoundSet instance)
            {
                return instance != null && instance.Gush.Root != null;
            }

            public void Attach(
                WoundSet instance,
                Transform anchor,
                in BloodFXCreatureWoundPose pose,
                float scale,
                BloodFXRendererTintStep tintStep,
                in Color tint)
            {
                var direction = new Vector3(pose.DirX, pose.DirY, pose.DirZ);
                direction.Normalize();

                // Parenting to the live bone activates the gush and its drip, which plays them.
                Transform gush = instance.Gush.Transform;
                gush.SetParent(anchor, false);
                gush.localPosition = new Vector3(pose.X, pose.Y, pose.Z);
                gush.localRotation = Quaternion.LookRotation(direction, UpFor(direction)) * GushThrowToForward;
                SetWorldScale(gush, scale);
                instance.CreatureRoot = CreatureRoot(anchor);
                instance.Scale = scale;
                ApplyTintStep(instance.Gush, tintStep, tint);
                ApplyTintStep(instance.Drip, tintStep, tint);

                instance.FloorChecked = false;
                GraphPart splash = instance.Splash;
                if (splash == null)
                    return;

                // Activated for the tint even when no floor is found; parked again before it draws.
                splash.Transform.SetParent(PoolRoot(), false);
                splash.Transform.localScale = Vector3.one * scale;
                instance.SplashState = SplashState.Playing;
                ApplyTintStep(splash, tintStep, tint);
                PlaceSplash(instance, gush.position, attaching: true);
            }

            public void Replay(WoundSet instance)
            {
                instance.Gush.Effect.Play();
            }

            public void Sustain(WoundSet instance)
            {
                if (instance.Splash == null)
                    return;

                Vector3 origin = instance.Gush.Transform.position;
                Vector3 moved = origin - instance.FloorOrigin;
                if (BloodFXCreatureWoundFloor.NeedsRecheck(instance.FloorChecked, moved.x, moved.y, moved.z))
                    PlaceSplash(instance, origin, attaching: false);
            }

            public float Release(WoundSet instance)
            {
                instance.Gush.Effect.Stop();
                if (instance.Drip != null)
                    instance.Drip.Effect.Stop();

                if (instance.Splash != null && instance.SplashState == SplashState.Playing)
                {
                    instance.Splash.Effect.Stop();
                    instance.SplashState = SplashState.Stopped;
                }

                // Off the bone, keeping the world pose: the anchor dying now cannot take the drops.
                instance.Gush.Transform.SetParent(PoolRoot(), true);
                instance.CreatureRoot = null;
                return ReleaseDrainSeconds;
            }

            public void SetPlayRate(WoundSet instance, float playRate)
            {
                instance.Gush.Effect.playRate = playRate;
                if (instance.Drip != null)
                    instance.Drip.Effect.playRate = playRate;
                if (instance.Splash != null)
                    instance.Splash.Effect.playRate = playRate;
            }

            public void Park(WoundSet instance, bool clearBlock)
            {
                if (clearBlock)
                {
                    BloodFXTint.ClearGraphTint(instance.Gush.Effect);
                    if (instance.Drip != null)
                        BloodFXTint.ClearGraphTint(instance.Drip.Effect);
                    if (instance.Splash != null)
                        BloodFXTint.ClearGraphTint(instance.Splash.Effect);
                }

                // Under the inactive parked root: deactivating a graph clears every particle.
                Transform parked = Parked();
                Transform gush = instance.Gush.Transform;
                gush.SetParent(parked, false);
                gush.localPosition = Vector3.zero;
                gush.localRotation = Quaternion.identity;
                gush.localScale = Vector3.one;
                if (instance.Splash != null)
                    instance.Splash.Transform.SetParent(parked, false);

                instance.SplashState = SplashState.Parked;
                instance.FloorChecked = false;
                instance.CreatureRoot = null;
            }

            public void Destroy(WoundSet instance)
            {
                // The drip is a child of the gush and goes with it.
                if (instance.Gush.Root != null)
                    Object.Destroy(instance.Gush.Root);
                if (instance.Splash != null && instance.Splash.Root != null)
                    Object.Destroy(instance.Splash.Root);
            }

            /// <summary>The slash graph in <paramref name="slot"/>, made (parked, inactive) when missing.</summary>
            internal GraphPart Slash(int slot)
            {
                GraphPart part = _slashes[slot];
                if (part != null && part.Root != null)
                    return part;

                GameObject prefab = First(BloodFXAssets.GushSlashPrefabs);
                if (prefab == null)
                    return null;

                part = NewPart(prefab, Parked(), "_Slash" + slot.ToString());
                _slashes[slot] = part;
                return part;
            }

            /// <summary>Slash slot <paramref name="slot"/> was made and still exists.</summary>
            internal bool HasSlash(int slot)
            {
                GraphPart part = _slashes[slot];
                return part != null && part.Root != null;
            }

            /// <summary>A new slash graph for <paramref name="slot"/>, parked and kept out of the pool; null when the slot exists or is lent.</summary>
            internal GameObject LendSlash(int slot)
            {
                if (HasSlash(slot) || _lentSlashes[slot] != null)
                    return null;

                GameObject prefab = First(BloodFXAssets.GushSlashPrefabs);
                if (prefab == null)
                    return null;

                GraphPart part = NewPart(prefab, Parked(), "_Slash" + slot.ToString());
                _lentSlashes[slot] = part;
                return part.Root;
            }

            /// <summary>The lent graph parked into its slot, or destroyed when a play filled the slot meanwhile.</summary>
            internal void ReturnSlash(int slot)
            {
                GraphPart part = _lentSlashes[slot];
                _lentSlashes[slot] = null;
                if (part == null || part.Root == null)
                    return;

                if (HasSlash(slot))
                {
                    part.Root.SetActive(false);
                    Object.Destroy(part.Root);
                    return;
                }

                Transform transform = part.Transform;
                transform.SetParent(Parked(), false);
                transform.localPosition = Vector3.zero;
                transform.localRotation = Quaternion.identity;
                transform.localScale = Vector3.one;
                _slashes[slot] = part;
            }

            /// <summary>The active pool root: released wounds finish their drops here and slashes play here.</summary>
            internal Transform PoolRoot()
            {
                if (_root != null)
                    return _root;

                var root = new GameObject(PoolRootName);
                Object.DontDestroyOnLoad(root);
                _root = root.transform;
                _parked = null;
                return _root;
            }

            /// <summary>
            /// The floor splash under <paramref name="origin"/>: moved onto what a downward ray hits,
            /// playing again if it had stopped or was parked. With no floor in reach a playing splash
            /// stops, and one <paramref name="attaching"/> (activated this frame, nothing drawn yet)
            /// is parked again until a floor turns up.
            /// </summary>
            private void PlaceSplash(WoundSet instance, Vector3 origin, bool attaching)
            {
                instance.FloorChecked = true;
                instance.FloorOrigin = origin;
                GraphPart splash = instance.Splash;
                int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
                if (Physics.Raycast(
                        origin,
                        Vector3.down,
                        out RaycastHit hit,
                        BloodFXCreatureWoundFloor.MaxDistance,
                        mask,
                        QueryTriggerInteraction.Ignore))
                {
                    splash.Transform.SetPositionAndRotation(hit.point, Quaternion.FromToRotation(Vector3.up, hit.normal));
                    if (instance.SplashState == SplashState.Parked)
                        splash.Transform.SetParent(PoolRoot(), true);
                    else if (instance.SplashState == SplashState.Stopped)
                        splash.Effect.Play();

                    instance.SplashState = SplashState.Playing;
                    return;
                }

                if (instance.SplashState != SplashState.Playing)
                    return;

                if (attaching)
                {
                    splash.Transform.SetParent(Parked(), false);
                    instance.SplashState = SplashState.Parked;
                }
                else
                {
                    splash.Effect.Stop();
                    instance.SplashState = SplashState.Stopped;
                }
            }

            private static GraphPart NewPart(GameObject prefab, Transform parent, string suffix)
            {
                GameObject instance = Object.Instantiate(prefab, parent, false);
                instance.name = prefab.name + suffix;
                return new GraphPart
                {
                    Root = instance,
                    Transform = instance.transform,
                    Effect = instance.GetComponent<VisualEffect>(),
                };
            }

            /// <summary>Size <paramref name="transform"/> to <paramref name="scale"/> in world space, whatever its bone's scale.</summary>
            private static void SetWorldScale(Transform transform, float scale)
            {
                transform.localScale = Vector3.one;
                Vector3 inherited = transform.lossyScale;
                transform.localScale = new Vector3(
                    Compensated(scale, inherited.x), Compensated(scale, inherited.y), Compensated(scale, inherited.z));
            }

            private static float Compensated(float scale, float inherited)
            {
                float magnitude = Mathf.Abs(inherited);
                return magnitude > 1e-4f && !float.IsInfinity(magnitude) ? scale / magnitude : scale;
            }

            /// <summary>The inactive child of the pool root that holds idle instances.</summary>
            private Transform Parked()
            {
                if (_parked != null && _root != null)
                    return _parked;

                Transform root = PoolRoot();
                var parked = new GameObject("Parked");
                parked.SetActive(false);
                parked.transform.SetParent(root, false);
                _parked = parked.transform;
                return _parked;
            }
        }
    }
}
