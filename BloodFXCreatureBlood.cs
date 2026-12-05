using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// The blood system's only public surface: enough for another Y4NGZ plugin to make a creature
    /// bleed — a one-shot bleed at a point (#120) and a sustained, pulsed stream out of a wound
    /// (#1439) — and nothing else.
    ///
    /// <b>Why a facade rather than InternalsVisibleTo.</b> Every other type in this folder is
    /// internal and stays that way. When #120 added this surface, Y4NGZUpgrades needed one verb —
    /// "this creature bled here, in this colour" — and handing it the whole director would have
    /// made the pool, the caps, the decal registry and the projector geometry into a cross-plugin
    /// contract that could not be changed without breaking a separately versioned DLL. Upgrades
    /// already depends on this assembly (<c>CombatReticleHud</c> reads <c>Experience.UITheme</c>),
    /// so the pattern is established; the discipline is that the surface stays a handful of verbs:
    /// one burst, one sustained stream (begin, pulse, end, #1439), and one bone-parented wound
    /// (begin, pulse, end) with its per-cut slash, plus a body mark (#1439 W9-D1).
    ///
    /// <b>Whose plugin owns what.</b> This assembly owns HOW blood looks and how much of it the
    /// world can hold — the pool, the caps, the rate limit, the decal-receiving audit, the config
    /// section. The caller owns WHICH creatures bleed and in WHAT colour; that is a per-species
    /// classification and it lives in Upgrades' impact-material catalog, where the roster is.
    /// Neither half can be inferred from the other, which is why the split is here.
    ///
    /// <b>The config still governs.</b> A call is honoured only when the user has Blood FX on and
    /// the bundle loaded, and it respects the same intensity multiplier, rate limit and viewer
    /// distance as player blood. Turning blood off turns creature blood off with it.
    /// </summary>
    public static class BloodFXCreatureBlood
    {
        /// <summary>
        /// Whether a call would draw anything at all: the system is enabled and its bundle is
        /// loaded. Callers use this to report "blood is off" once, rather than to decide whether
        /// to call — <see cref="PlayCreatureBleed"/> re-checks both and is safe to call regardless.
        /// </summary>
        public static bool IsAvailable =>
            (BloodFXBootstrap.Enabled?.Value ?? false) && BloodFXAssets.IsAvailable;

        /// <summary>
        /// Make a creature bleed at a contact point.
        /// </summary>
        /// <param name="creatureKey">Stable per-creature id — <c>EnemyAI.GetInstanceID()</c>. Used
        /// only to rate-limit one creature independently of the others, so any consistent integer
        /// works; passing a shared constant would make every monster on the moon share one budget.</param>
        /// <param name="point">World contact point. This is a world position, not a parented one:
        /// the burst is sub-second and lives where the round landed, not where the creature walks
        /// to next.</param>
        /// <param name="direction">Which way the blood travels — the projectile's direction of
        /// travel, NOT the surface normal. Aims the spray cone and biases the splatter rays, so
        /// passing the normal sprays blood back at the shooter. <see cref="Vector3.zero"/> for an
        /// omnidirectional burst with no spray.</param>
        /// <param name="tint">The blood colour, or <see cref="Color.clear"/> — any non-positive
        /// alpha — to draw the bundle's authored colour untouched. Human red is authored, so the
        /// flesh case should pass clear and get the shipped look bit for bit; only a species that
        /// bleeds something else pays for a tint.</param>
        /// <param name="contacts">How many separate impacts this one event stands for. Coalesce a
        /// shotgun's pellets into a single call and pass the count rather than calling per pellet;
        /// several at once read as a heavier wound.</param>
        /// <param name="scale">Multiplies the burst's authored SIZE (#147). Deliberately distinct
        /// from <paramref name="contacts"/>, which raises the particle COUNT: until #147 this
        /// system had no size control on any path, so every burst was the size it was authored at
        /// — for a player wound seen at melee range — and a "heavier" wound only ever meant more
        /// particles in the same volume. Pass 1f for the authored size. The caller owns what a
        /// rifle round or a shotgun blast is worth, because the ammo families live on its side of
        /// the bridge and this plugin has no opinion about them.</param>
        /// <returns>True if a burst or at least one decal was actually placed. False means a gate
        /// declined it — disabled, no bundle, too far from the camera, or rate limited — and is a
        /// normal outcome, not an error.</returns>
        public static bool PlayCreatureBleed(
            int creatureKey, Vector3 point, Vector3 direction, Color tint, int contacts, float scale)
        {
            return BloodFXDirector.OnCreatureBled(
                creatureKey, point, direction, tint, Mathf.Max(1, contacts), Mathf.Max(0.01f, scale));
        }

        /// <summary>
        /// Open a sustained, pulsed blood stream out of a creature (#1439) — the finisher chute's
        /// particles and wound splatter, driven by the caller's beats. Client-local presentation:
        /// it sends nothing, so every machine opens its own from the creature's replicated state.
        ///
        /// <para><b>Contract.</b> Plain static methods another plugin binds by reflection with an
        /// exact parameter-type array, so it keeps working when BloodVFX is absent. Always pass the
        /// types to <c>GetMethod(name, types)</c>; a name-only lookup is ambiguous across the two
        /// <c>BeginCreatureStream</c> overloads. Prefer the six-parameter form
        /// <c>GetMethod("BeginCreatureStream", new[] { typeof(int), typeof(Transform), typeof(BloodFXWoundPose), typeof(float), typeof(string), typeof(Color) })</c>
        /// and fall back to the five-parameter one (the same types without <c>Color</c>) on an older
        /// BloodVFX that lacks it; the five-parameter form keeps the authored red. The rest:
        /// <c>GetMethod("PulseCreatureStream", new[] { typeof(int), typeof(float) })</c> and
        /// <c>GetMethod("EndCreatureStream", new[] { typeof(int), typeof(string) })</c>. The caller
        /// builds the pose with <c>Delegate.CreateDelegate(typeof(BloodFXWoundPose), target, method)</c>
        /// over a <c>bool (out Vector3, out Vector3)</c> method of its own. False from
        /// <c>BeginCreatureStream</c> means a gate declined it; none of the three throws.</para>
        ///
        /// <para><b>Gates, in order.</b> <c>Blood Effects Enabled</c> off; <c>Creature Streams Enabled</c>
        /// off; no bundle or no chute prefabs (streams need the dedicated chute); a null or destroyed
        /// <paramref name="sourceRoot"/>; a null <paramref name="pose"/> or a first poll that fails,
        /// throws or is not finite; the creature already at <c>Max Streams Per Creature</c>;
        /// <c>Max Streams Total</c> open and none farther from this camera than the newcomer
        /// (a nearer newcomer evicts the farthest instead).</para>
        ///
        /// <para><b>It closes itself</b> on round clear, when <paramref name="sourceRoot"/> is
        /// destroyed, when the pose is lost, and after 30 s without a pulse.</para>
        /// </summary>
        /// <param name="key">The caller's stable id for this stream, for example the creature's
        /// instance id x 8 + pipe index. Its own key space: it may equal a finisher key. Beginning a
        /// key that is already open ends the old stream and opens a fresh one; the caps count the
        /// old stream's slot as free, and a refused restart keeps the old stream open.</param>
        /// <param name="sourceRoot">The creature's root. Streams are counted per creature by its
        /// instance id, and it is excluded from the environment splatter.</param>
        /// <param name="pose">Re-polled every frame for the world-space wound origin and the
        /// direction the blood leaves it. Returning false (or throwing) ends the stream.</param>
        /// <param name="scale">Multiplies the chute's authored size; NaN or infinity reads as 1, then
        /// clamped to at least 0.05.</param>
        /// <param name="label">Names the stream in trace logs only.</param>
        /// <returns>True if the stream opened; false when a gate declined it, a normal outcome.</returns>
        public static bool BeginCreatureStream(
            int key, Transform sourceRoot, BloodFXWoundPose pose, float scale, string label)
        {
            return BeginCreatureStream(key, sourceRoot, pose, scale, label, Color.clear);
        }

        /// <summary>
        /// <see cref="BeginCreatureStream(int, Transform, BloodFXWoundPose, float, string)"/> with the
        /// creature's blood colour (#1439): <paramref name="tint"/> moves the authored blood colours of
        /// every chute particle renderer (through a per-renderer property block) and of the stream's
        /// wound decals so that pure red would become the tint, keeping the authored alpha and
        /// shading, so an insect bleeds green. <see cref="Color.clear"/> (any alpha of 0 or less)
        /// keeps the authored red and writes nothing, and is what the five-parameter form passes.
        /// Every other parameter, gate and lifecycle rule is the same as there. A restart of an open
        /// key takes the new tint.
        /// </summary>
        public static bool BeginCreatureStream(
            int key, Transform sourceRoot, BloodFXWoundPose pose, float scale, string label, Color tint)
        {
            try
            {
                return BloodFXCreatureStream.Begin(key, sourceRoot, pose, scale, label, tint);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature stream begin key={key} failed ({e.GetType().Name}: {e.Message}); not shown.");
                return false;
            }
        }

        /// <summary>
        /// One beat of the stream owned by <paramref name="key"/>, and a keep-alive. The stream
        /// swells to <paramref name="intensity"/> and falls back to its idle drip over 0.35 s; a beat
        /// emits up to 24 x the player's Stream Thickness extra particles (96 by
        /// default) and may place one wall or floor decal. Silent no-op when no such stream is open.
        /// </summary>
        /// <param name="key">The key the stream was begun with.</param>
        /// <param name="intensity">How hard this beat is, clamped to [0,1] (NaN as 0). Scales the
        /// beat's particles and its decal chance.</param>
        public static void PulseCreatureStream(int key, float intensity)
        {
            try
            {
                BloodFXCreatureStream.Pulse(key, intensity);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature stream pulse key={key} failed ({e.GetType().Name}: {e.Message}).");
            }
        }

        /// <summary>
        /// Close the stream owned by <paramref name="key"/>: it stops emitting, its live particles
        /// play fast and finish within 0.6 s, and then it is gone. Safe to call when none is open.
        /// </summary>
        /// <param name="key">The key the stream was begun with.</param>
        /// <param name="reason">Why it closed, for trace logs only.</param>
        public static void EndCreatureStream(int key, string reason)
        {
            try
            {
                BloodFXCreatureStream.End(key, reason);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature stream end key={key} failed ({e.GetType().Name}: {e.Message}).");
            }
        }

        /// <summary>
        /// Open a gushing wound on a creature bone (#1439 W9-D1), drawn with the blood pack's own
        /// VFX Graphs: an arterial gush spurting along <paramref name="localDirection"/>, a drip
        /// under it and a splash on the floor below. The gush is a child of
        /// <paramref name="anchor"/> at <paramref name="localPoint"/>, so it follows the bone with no
        /// polling; blood already shed stays in the world. False when a gate declined it (blood
        /// off, Creature Streams off, no <c>gush</c> graph in the bundle, a destroyed anchor, a zero
        /// or non-finite pose, or the caps). Wounds have their own key space, apart from streams
        /// and finishers.
        ///
        /// Caps: 2 open wounds per creature (the anchor's <c>EnemyAI</c>, else its root), 8 in all;
        /// at the total cap a nearer newcomer evicts the farthest wound, a farther one is refused.
        /// A wound closes itself after 30 s without a pulse or when its anchor is destroyed. A
        /// restart of an open key replaces it (and takes the new tint).
        /// </summary>
        /// <param name="key">The caller's id for this wound; reuse it for the pulse and end calls.</param>
        /// <param name="anchor">The bone the wound rides.</param>
        /// <param name="localPoint">The wound point in the anchor's local space.</param>
        /// <param name="localDirection">Which way blood leaves the wound, in the anchor's local space.</param>
        /// <param name="tint">The blood colour; <see cref="Color.clear"/> (alpha 0 or less) keeps the
        /// authored red and writes nothing to the graphs.</param>
        /// <param name="scale">Wound size in world space, whatever the bone's own scale; clamped to
        /// [0.25, 4], NaN as 1.</param>
        /// <param name="label">Free text for trace logs.</param>
        public static bool BeginCreatureWound(
            int key,
            Transform anchor,
            Vector3 localPoint,
            Vector3 localDirection,
            Color tint,
            float scale,
            string label)
        {
            try
            {
                return BloodFXCreatureWound.Begin(key, anchor, localPoint, localDirection, tint, scale, label);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature wound begin key={key} failed ({e.GetType().Name}: {e.Message}); not shown.");
                return false;
            }
        }

        /// <summary>
        /// One pulse of the wound owned by <paramref name="key"/>, and a keep-alive: the gush spurts
        /// again, a slash (as <see cref="PlayCreatureSlash"/>, in the wound's tint and size) flies
        /// from the wound along <paramref name="cutDirection"/>, and the pulse may place one floor
        /// or wall decal under the stream decal budget, sized by <paramref name="intensity"/>
        /// (clamped to [0,1], NaN as 0). Silent no-op when no such wound is open.
        /// </summary>
        /// <param name="cutDirection">Which way the blade is cutting, in world space; zero means no
        /// slash this pulse.</param>
        public static void PulseCreatureWound(int key, float intensity, Vector3 cutDirection)
        {
            try
            {
                BloodFXCreatureWound.Pulse(key, intensity, cutDirection);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature wound pulse key={key} failed ({e.GetType().Name}: {e.Message}).");
            }
        }

        /// <summary>
        /// One slash of blood torn out along a cut (#1439 W9-D1), the blood pack's VFX_SlashHigh,
        /// for a caller that sees a cut without a wound. A pool of 4 graphs plays round robin and
        /// one <paramref name="key"/> slashes at most every 0.12 s. False when a gate declined it
        /// (blood off, Creature Streams off, no <c>gush_slash</c> graph in the bundle, a non-finite
        /// point, a zero or non-finite direction, or the interval).
        /// </summary>
        /// <param name="key">The caller's id for the interval, e.g. the weapon's or the creature's.</param>
        /// <param name="point">Where the blade meets the body, in world space.</param>
        /// <param name="direction">Which way the blade is cutting, in world space.</param>
        /// <param name="tint">The blood colour; <see cref="Color.clear"/> keeps the authored red.</param>
        /// <param name="scale">Slash size; clamped to [0.25, 4], NaN as 1.</param>
        public static bool PlayCreatureSlash(int key, Vector3 point, Vector3 direction, Color tint, float scale)
        {
            try
            {
                return BloodFXCreatureWound.PlaySlash(key, point, direction, tint, scale);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature slash key={key} failed ({e.GetType().Name}: {e.Message}).");
                return false;
            }
        }

        /// <summary>
        /// Close the wound owned by <paramref name="key"/>: it stops emitting and leaves the bone,
        /// its live particles play fast and finish within 0.6 s, and its instance returns to the
        /// pool. Safe to call when none is open.
        /// </summary>
        /// <param name="reason">Why it closed, for trace logs only.</param>
        public static void EndCreatureWound(int key, string reason)
        {
            try
            {
                BloodFXCreatureWound.End(key, reason);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature wound end key={key} failed ({e.GetType().Name}: {e.Message}).");
            }
        }

        /// <summary>
        /// Paint one blood mark on a creature's body (#1439 W9-D1): a decal projector parented to
        /// <paramref name="anchor"/> at <paramref name="worldSurface"/>, projecting along
        /// <paramref name="worldDirection"/>. Marks of one <paramref name="key"/> share the creature
        /// body channel, held to the smaller of 6 and <c>Max Blood On Each Creature</c>; the oldest fades
        /// at the cap, the last slot is the widest, and they clear with the creature or at round end.
        /// The creature's materials must already receive decals. Null when nothing was placed.
        /// </summary>
        /// <param name="key">Stable per-creature id, e.g. <c>EnemyAI.GetInstanceID()</c>: the cap is per key.</param>
        /// <param name="anchor">The bone the mark rides.</param>
        /// <param name="worldSurface">The contact point on the creature's surface.</param>
        /// <param name="worldDirection">The direction the blow travelled, INTO the body (the incoming
        /// direction, not the surface normal); zero projects towards the anchor.</param>
        /// <param name="tint">The blood colour; <see cref="Color.clear"/> keeps the authored red.</param>
        /// <param name="scale">Mark size multiplier on a creature-sized base (0.32-0.48 m wide);
        /// clamped to [0.25, 4], NaN as 1.</param>
        /// <param name="label">Free text for trace logs.</param>
        public static GameObject PlaceCreatureBodyMark(
            int key,
            Transform anchor,
            Vector3 worldSurface,
            Vector3 worldDirection,
            Color tint,
            float scale,
            string label)
        {
            try
            {
                return BloodFXCreatureWound.PlaceBodyMark(key, anchor, worldSurface, worldDirection, tint, scale, label);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature body mark key={key} failed ({e.GetType().Name}: {e.Message}).");
                return null;
            }
        }

        /// <summary>
        /// Warm creature blood off-screen ahead of the first cut (#1439 W10-1, BloodVFX 1.1.6, for
        /// Better Armory's chainsaw, <c>y4ngz313/Y4NGZUpgrades#765</c>): one wound set (gush, drip,
        /// splash), the four slash graphs and one body mark, each switched on for one frame on a
        /// rig far under the ship, at most two per frame, then returned to its pool (the body mark
        /// is destroyed). BloodVFX already runs this itself at <c>StartOfRound.Awake</c> and
        /// <c>openingDoorsSequence</c>. A caller adds a round-start trigger of its own. Calling it
        /// again is safe: a run in progress or a warm machine adds no work, and a later round warms
        /// only what is missing. It opens the bundle in the calling frame if nothing has opened it
        /// yet, and switches nothing on in that frame. Client-local presentation that sends nothing.
        ///
        /// <para><b>Contract.</b> A zero-parameter static method. Bind it with
        /// <c>GetMethod("PrewarmCreatureBlood", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null)</c>.
        /// A null result means BloodVFX is older than 1.1.6: skip it. It never throws.</para>
        /// </summary>
        /// <returns>True when the prewarm is scheduled, running or complete, or nothing is missing.
        /// False when Blood FX is off or its bundle is unavailable.</returns>
        public static bool PrewarmCreatureBlood()
        {
            try
            {
                return BloodFXCreaturePrewarm.Request(BloodFXCreaturePrewarm.TriggerApi);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature blood prewarm request failed ({e.GetType().Name}: {e.Message}).");
                return false;
            }
        }

        /// <summary>
        /// Whether every item the creature blood prewarm would warm right now is warm (#1439 W10-1,
        /// BloodVFX 1.1.6). False while a run is still in progress, and false when the bundle was
        /// never opened but something needs it. True when nothing can show here (Blood FX off, or
        /// Creature Streams off with no body marks), or when the blood bundle failed to load
        /// (nothing can be warmed), because an empty plan has nothing left to warm.
        /// It never opens the bundle and never schedules work. Bind it like
        /// <see cref="PrewarmCreatureBlood"/>, with <c>Type.EmptyTypes</c>.
        /// </summary>
        public static bool IsCreatureBloodPrewarmed()
        {
            try
            {
                return BloodFXCreaturePrewarm.IsComplete();
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] creature blood prewarm query failed ({e.GetType().Name}: {e.Message}).");
                return false;
            }
        }

        /// <summary>
        /// Paint directional wall or floor blood splatter and an outward impact spray where a
        /// thrown victim or heavy body strikes static world geometry. Client-local presentation:
        /// sends nothing over the network, so every peer that runs the impact presentation calls it
        /// locally.
        ///
        /// <para><b>Contract.</b> Plain static method with BCL/Unity value types only and no
        /// overloads, so soft-dependent mods bind it by reflection:
        /// <c>GetMethod("PlayImpactSplatter", BindingFlags.Public | BindingFlags.Static, null,
        /// new[] { typeof(int), typeof(Vector3), typeof(Vector3), typeof(Vector3), typeof(float) },
        /// null)</c>. A null result means an older BloodVFX without this helper: skip it and do not
        /// throw. Never throws.</para>
        /// </summary>
        /// <param name="key">Stable per-event or per-victim id used only for per-key rate limiting
        /// (for example the victim's <c>GetInstanceID()</c> or attacker's id). Reused keys are
        /// cleared at round reset.</param>
        /// <param name="point">World contact point on or just in front of the struck wall or floor.</param>
        /// <param name="surfaceNormal">Outward unit (or non-zero) surface normal of the struck wall
        /// or floor, pointing back into the room. Zero or non-finite normals are refused.</param>
        /// <param name="impactVelocity">Incoming world velocity of the impact (m/s). The tangential
        /// component biases wall/floor splatter streaks and the outward particle spray;
        /// <see cref="Vector3.zero"/> gives a radial splash straight off the surface.</param>
        /// <param name="scale">Multiplier on burst and decal size; NaN or infinity reads as 1, then
        /// clamped to [0.25, 4]. Pass 1f for the authored heavy impact size.</param>
        /// <returns>True when the impact splatter played; false when declined by a gate (disabled,
        /// no bundle, invalid inputs, outside viewer distance, or rate limited).</returns>
        public static bool PlayImpactSplatter(
            int key, Vector3 point, Vector3 surfaceNormal, Vector3 impactVelocity, float scale)
        {
            try
            {
                return BloodFXDirector.OnImpactSplatter(key, point, surfaceNormal, impactVelocity, scale);
            }
            catch (System.Exception e)
            {
                BloodFXBootstrap.Log?.LogWarning(
                    $"[Y4NGZCompany.BloodFX] impact splatter key={key} failed ({e.GetType().Name}: {e.Message}).");
                return false;
            }
        }
    }
}
