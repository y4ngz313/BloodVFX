using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Object = UnityEngine.Object;
using Random = UnityEngine.Random;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Shows bloody footprints (#1301): pooled projector instances of the manifest's
    /// <c>footprint_l</c>/<c>footprint_r</c> prefabs, live and fading prints under one
    /// "Max Footprints", a timed fade on <c>DecalProjector.fadeFactor</c> (full until 60% of
    /// "Footprint Fade Time", then linear to 0) times the print's intensity.
    ///
    /// <para>Nothing here touches the world, pool or body decal registries. Instances (live plus
    /// parked) never exceed the budget: with the budget full the oldest print is recycled, and a
    /// parked instance of another variant is destroyed rather than kept beside a new one.</para>
    ///
    /// <para>The fade runs from <see cref="BloodFXRuntimeDriver"/>; a projector is written only when
    /// its factor changes, so a print in its full-strength phase costs one comparison a frame.</para>
    /// </summary>
    internal static class BloodFXFootprintRenderer
    {
        // Prints sit on floors: the box starts just proud of the surface and runs a short way in, so
        // it reaches small floor bumps and never a shoe standing on the print.
        private const float ProjectorDepth = 0.2f;
        private const float FrontMargin = 0.03f;

        // An authored print narrower than this is not a print; refuse rather than show a speck.
        private const float MinimumAuthoredSize = 0.01f;

        private const float DefaultLifetimeSeconds = 45f;
        private const int DefaultBudget = 64;

        private static readonly BloodFXFootprintLedger<Print> Live = new BloodFXFootprintLedger<Print>();
        private static readonly List<Print> Parked = new List<Print>(16);
        private static readonly List<Print> Released = new List<Print>(16);
        private static readonly Predicate<Print> IsGone = print => print.Root == null;
        private static readonly Action TickAction = Tick;

        private static bool _tickAdded;
        private static bool _badPrefabLogged;

        /// <summary>Prints shown now, live and fading.</summary>
        internal static int LiveCount => Live.Count;

        private static int Budget =>
            Mathf.Clamp(BloodFXBootstrap.FootprintBudget?.Value ?? DefaultBudget, 0, BloodFXFootprintLedger.MaxBudget);

        private static double LifetimeSeconds => BloodFXBootstrap.FootprintLifetimeSeconds?.Value ?? DefaultLifetimeSeconds;

        /// <summary>
        /// Shows one print with its pose rigid-local to <paramref name="frame"/> (null: world).
        /// <paramref name="ageSeconds"/> is how old the print already is (a join snapshot), so its
        /// fade picks up where the host's left off. False when the budget is 0, the print has
        /// already faded, or that foot has no usable prefab.
        /// </summary>
        internal static bool Place(
            BloodFXFoot foot, Transform frame, Vector3 localPosition, Quaternion localRotation, float intensity, double ageSeconds)
        {
            int budget = Budget;
            double lifetime = LifetimeSeconds;
            if (budget <= 0 || BloodFXFootprintLedger.IsExpired(ageSeconds, lifetime))
                return false;

            GameObject[] prefabs = foot == BloodFXFoot.Left
                ? BloodFXAssets.FootprintLeftPrefabs
                : BloodFXAssets.FootprintRightPrefabs;
            if (prefabs.Length == 0)
                return false;

            GameObject prefab = prefabs[Random.Range(0, prefabs.Length)];
            if (prefab == null)
                return false;

            Prune();
            Live.MakeRoom(budget, Released);
            ParkReleased();

            Print print = Acquire(prefab, budget);
            if (print == null)
                return false;

            Transform transform = print.Root.transform;
            transform.SetParent(frame != null ? frame : BloodFXAssets.DecalRoot, false);
            transform.SetPositionAndRotation(
                BloodFXRigidFrame.ToWorld(frame, localPosition),
                BloodFXRigidFrame.ToWorld(frame, localRotation));

            float fade = BloodFXFootprintLedger.FadeFactor(ageSeconds, lifetime, intensity);
            Configure(print, fade);
            print.Root.SetActive(true);

            Live.Add(print, BloodFXFootprints.Now - ageSeconds, intensity, fade);

            if (!_tickAdded)
            {
                _tickAdded = true;
                BloodFXRuntimeDriver.AddTick(TickAction);
            }

            return true;
        }

        /// <summary>Round boundary, or a join snapshot replacing what this machine shows: destroy every print.</summary>
        internal static void Clear()
        {
            Live.Drain(Released);
            for (int i = 0; i < Released.Count; i++)
                Destroy(Released[i]);
            Released.Clear();

            for (int i = 0; i < Parked.Count; i++)
                Destroy(Parked[i]);
            Parked.Clear();
        }

        private static void Tick()
        {
            int budget = Budget;
            if (Live.Count > 0)
            {
                double now = BloodFXFootprints.Now;
                double lifetime = LifetimeSeconds;

                Prune();
                Live.Expire(now, lifetime, Released);
                Live.Trim(budget, Released);
                ParkReleased();

                for (int i = 0; i < Live.Count; i++)
                {
                    if (Live.TryRefreshFade(i, now, lifetime, out float factor))
                        Live.ItemAt(i).Projector.fadeFactor = factor;
                }
            }

            // A lowered budget also bounds the parked instances.
            while (Parked.Count > 0 && Live.Count + Parked.Count > budget)
            {
                Destroy(Parked[Parked.Count - 1]);
                Parked.RemoveAt(Parked.Count - 1);
            }
        }

        /// <summary>
        /// A parked instance of <paramref name="prefab"/>, or a new one while instances stay under
        /// <paramref name="budget"/>. The caller has already made room for one more live print.
        /// </summary>
        private static Print Acquire(GameObject prefab, int budget)
        {
            for (int i = Parked.Count - 1; i >= 0; i--)
            {
                Print parked = Parked[i];
                if (parked.Prefab != prefab)
                    continue;

                Parked.RemoveAt(i);
                return parked;
            }

            while (Parked.Count > 0 && Live.Count + Parked.Count >= budget)
            {
                Destroy(Parked[Parked.Count - 1]);
                Parked.RemoveAt(Parked.Count - 1);
            }

            if (Live.Count + Parked.Count >= budget)
                return null;

            GameObject root = Object.Instantiate(prefab, BloodFXAssets.DecalRoot, false);
            DecalProjector projector = root.GetComponent<DecalProjector>();
            Vector2 authored = projector != null ? AuthoredSize(projector) : Vector2.zero;
            if (authored.x < MinimumAuthoredSize || authored.y < MinimumAuthoredSize)
            {
                if (!_badPrefabLogged)
                {
                    _badPrefabLogged = true;
                    BloodFXBootstrap.Log?.LogWarning(
                        $"[Y4NGZCompany.BloodFX] Footprint prefab '{prefab.name}' has no usable projector size "
                        + $"({authored.x:0.###} x {authored.y:0.###} m); its prints are skipped.");
                }

                Object.Destroy(root);
                return null;
            }

            return new Print(prefab, root, projector, authored);
        }

        /// <summary>
        /// The authored print size in metres, read before anything is overridden. A projector that
        /// inherits hierarchy scale is authored through the prefab root's scale, which the runtime
        /// replaces with scale-invariant sizing, so that scale is folded in here.
        /// </summary>
        private static Vector2 AuthoredSize(DecalProjector projector)
        {
            Vector3 size = projector.size;
            if (projector.scaleMode == DecalScaleMode.InheritFromHierarchy)
            {
                Vector3 scale = projector.transform.lossyScale;
                return new Vector2(Mathf.Abs(size.x * scale.x), Mathf.Abs(size.y * scale.y));
            }

            return new Vector2(Mathf.Abs(size.x), Mathf.Abs(size.y));
        }

        /// <summary>
        /// The <see cref="BloodFXDirector.ApplyProjectorScale"/> convention, non-square: the authored
        /// width and length (aspect preserved), a short box pushed into the surface, scale-invariant,
        /// every decal layer, no angle fade, and the timed fade factor.
        /// </summary>
        private static void Configure(Print print, float fade)
        {
            DecalProjector projector = print.Projector;
            projector.size = new Vector3(print.Authored.x, print.Authored.y, ProjectorDepth);
            projector.pivot = new Vector3(0f, 0f, ProjectorDepth * 0.5f - Mathf.Min(FrontMargin, ProjectorDepth * 0.5f));
            projector.scaleMode = DecalScaleMode.ScaleInvariant;
            projector.decalLayerMask = DecalLayerEnum.Everything;
            projector.startAngleFade = 180f;
            projector.endAngleFade = 180f;
            projector.fadeFactor = fade;
        }

        /// <summary>Drop prints whose instance went with its parent (a despawned NetworkObject, a scene unload).</summary>
        private static void Prune()
        {
            if (Live.RemoveWhere(IsGone, Released) > 0)
                Released.Clear();

            for (int i = Parked.Count - 1; i >= 0; i--)
            {
                if (Parked[i].Root == null)
                    Parked.RemoveAt(i);
            }
        }

        /// <summary>Recycled and expired prints go dark and wait, unparented from any moving object.</summary>
        private static void ParkReleased()
        {
            for (int i = 0; i < Released.Count; i++)
            {
                Print print = Released[i];
                if (print.Root == null)
                    continue;

                print.Root.SetActive(false);
                print.Root.transform.SetParent(BloodFXAssets.DecalRoot, false);
                Parked.Add(print);
            }

            Released.Clear();
        }

        private static void Destroy(Print print)
        {
            if (print.Root != null)
                Object.Destroy(print.Root);
        }

        private sealed class Print
        {
            internal readonly GameObject Prefab;
            internal readonly GameObject Root;
            internal readonly DecalProjector Projector;
            internal readonly Vector2 Authored;

            internal Print(GameObject prefab, GameObject root, DecalProjector projector, Vector2 authored)
            {
                Prefab = prefab;
                Root = root;
                Projector = projector;
                Authored = authored;
            }
        }
    }
}
