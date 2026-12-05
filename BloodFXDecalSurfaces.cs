using System.Collections.Generic;
using System.Text;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Controls WHICH surfaces this system's decals are allowed to land on.
    ///
    /// An HDRP DecalProjector paints every decal-receiving surface inside its box, so a torso
    /// projector catches the revolver held in front of the chest. The fix is a material-level
    /// opt-out: HDRP Lit exposes `_SupportDecals`; clearing it (plus the `_DISABLE_DECALS`
    /// keyword and moving the material out of the 2225..2500 "opaque decal" render-queue range
    /// HDRP uses to build its decal depth-prepass list) makes a surface stop receiving decals
    /// entirely. Applied to every GrabbableObject material. Materials are shared assets, so one
    /// marking covers every instance — which is exactly what we want: items should never receive
    /// blood, or any other decal.
    ///
    /// Decal layers cannot do that job in this build. The live HDRP asset reports
    /// supportDecalLayers=TRUE, but the shipped v81 data carries the decal-layer shader keyword
    /// "DECAL_LAYERS" in none of globalgamemanagers*, level*, sharedassets* or resources.assets:
    /// every decal-layer shader variant was stripped at build time, so a projector on a
    /// non-default decal layer draws NOTHING. Every decal therefore uses the default layer.
    ///
    /// "_DISABLE_DECALS" by contrast IS present (globalgamemanagers.assets,
    /// sharedassets1.assets, sharedassets3.assets), so that shader_feature variant is in the
    /// build and toggling the keyword at runtime — in either direction — takes effect. That
    /// is what makes both the opt-out and its inverse (EnsureSurfaceReceivesDecals, which turns
    /// decal reception ON for interior wall materials that shipped with it off) work.
    /// </summary>
    public static class BloodFXDecalSurfaces
    {
        // HDRenderQueue boundaries (Unity.RenderPipelines.HighDefinition.Runtime, v14):
        //   2000 opaque             2225 opaque + receives decals
        //   2450 opaque alpha-test  2475 opaque alpha-test + receives decals
        private const int QueueOpaque = 2000;
        private const int QueueOpaqueDecal = 2225;
        private const int QueueOpaqueAlphaTest = 2450;
        private const int QueueOpaqueAlphaTestDecal = 2475;
        private const int QueueOpaqueMax = 2500;

        private static readonly int SupportDecalsId = Shader.PropertyToID("_SupportDecals");
        private const string DisableDecalsKeyword = "_DISABLE_DECALS";

        private static readonly HashSet<int> ShieldedMaterials = new HashSet<int>();
        private static readonly HashSet<int> ReceptiveMaterials = new HashSet<int>();
        private static readonly HashSet<int> AuditedPlayers = new HashSet<int>();

        // #1301 per-instance receiver repair for the player and corpse renderers. Copies this
        // class made and installed, one per (renderer, material slot).
        private const string HdrpLitShaderName = "HDRP/Lit";
        private static readonly List<OwnedMaterial> OwnedMaterials = new List<OwnedMaterial>(8);
        private static readonly List<Material> SlotScratch = new List<Material>(4);
        private static readonly HashSet<long> UnsupportedReceivers = new HashSet<long>();

        // (renderer, material) pairs already found unsupported or unrepairable this round, skipped
        // before any classify or copy so a modded suit costs nothing per wound after the first.
        private static readonly HashSet<long> SkippedReceiverSlots = new HashSet<long>();

        private static bool _itemPrefabsSwept;
        private static int _shieldedMaterialCount;
        private static int _receptiveMaterialCount;

        // ------------------------------------------------------- material shielding

        /// <summary>Stop one material receiving decals. Returns true if this call changed it.</summary>
        private static bool ShieldMaterial(Material material)
        {
            if (material == null)
                return false;
            if (!ShieldedMaterials.Add(material.GetInstanceID()))
                return false;

            bool touched = false;

            if (material.HasProperty(SupportDecalsId) && material.GetFloat(SupportDecalsId) > 0f)
            {
                material.SetFloat(SupportDecalsId, 0f);
                touched = true;
            }

            if (!material.IsKeywordEnabled(DisableDecalsKeyword))
            {
                material.EnableKeyword(DisableDecalsKeyword);
                touched = true;
            }

            // Move out of HDRP's decal render-queue ranges, preserving the sort offset.
            // Deliberately NOT via HDMaterial.ValidateMaterial: that wipes shaderKeywords and
            // rebuilds them from properties, which is a much larger blast radius on shared
            // game materials than the three edits we actually need.
            int queue = material.renderQueue;
            if (queue >= QueueOpaqueAlphaTestDecal && queue <= QueueOpaqueMax)
            {
                material.renderQueue = Mathf.Clamp(
                    QueueOpaqueAlphaTest + (queue - QueueOpaqueAlphaTestDecal),
                    QueueOpaqueAlphaTest,
                    QueueOpaqueAlphaTestDecal - 1);
                touched = true;
            }
            else if (queue >= QueueOpaqueDecal && queue < QueueOpaqueAlphaTest)
            {
                material.renderQueue = QueueOpaque + (queue - QueueOpaqueDecal);
                touched = true;
            }

            if (touched)
                _shieldedMaterialCount++;

            return touched;
        }

        /// <summary>Shield every renderer material under <paramref name="root"/>. Cheap after the first pass.</summary>
        internal static int ShieldHierarchy(GameObject root)
        {
            if (root == null)
                return 0;

            int changed = 0;
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;

                Material[] materials = renderer.sharedMaterials;
                if (materials == null)
                    continue;

                for (int m = 0; m < materials.Length; m++)
                {
                    if (ShieldMaterial(materials[m]))
                        changed++;
                }
            }

            return changed;
        }

        /// <summary>
        /// Single pass over StartOfRound's item registry. Item instances share their prefab's
        /// materials, so this covers every item that will ever spawn this session.
        /// </summary>
        internal static void SweepItemPrefabs()
        {
            if (_itemPrefabsSwept)
                return;

            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allItemsList == null || round.allItemsList.itemsList == null)
                return;

            _itemPrefabsSwept = true;

            int items = 0;
            int changed = 0;
            List<Item> list = round.allItemsList.itemsList;
            for (int i = 0; i < list.Count; i++)
            {
                Item item = list[i];
                if (item == null || item.spawnPrefab == null)
                    continue;

                items++;
                changed += ShieldHierarchy(item.spawnPrefab);
            }

            BloodFXBootstrap.Log?.LogInfo(
                $"[Y4NGZCompany.BloodFX] Item decal shield: swept {items} item prefabs, "
                + $"{changed} materials marked no-decals (total shielded={_shieldedMaterialCount}).");
        }

        // ------------------------------------------- room surfaces (inverse of shield)

        /// <summary>How <see cref="EnsureSurfaceReceivesDecals"/> found the renderer behind a hit collider.</summary>
        internal enum SurfaceSource : byte
        {
            /// <summary>No enabled renderer covers the hit point.</summary>
            None,

            /// <summary>The collider's own renderer.</summary>
            Self,

            /// <summary>The nearest renderer on an ancestor of the collider.</summary>
            Parent,

            /// <summary>A renderer below the collider, found by the bounds search.</summary>
            Child,

            /// <summary>A renderer near the collider (under one of its nearest ancestors), found by the bounds search.</summary>
            Bounds,

            /// <summary>The collider's own renderer is disabled (a collision mesh) and no other renderer covers the point.</summary>
            Disabled,

            /// <summary>A TerrainCollider: drawn by its Terrain, never a renderer; not searched, no material touched.</summary>
            Terrain
        }

        /// <summary>Whether the surface a world decal landed on can show it, after any repair.</summary>
        internal enum SurfaceState : byte
        {
            /// <summary>Already in HDRP's opaque decal band.</summary>
            Receives,

            /// <summary>Moved into the opaque decal band by this call.</summary>
            Repaired,

            /// <summary>No renderer resolved (see <see cref="SurfaceSource"/>).</summary>
            NoRenderer,

            /// <summary>The renderer has no materials.</summary>
            NoMaterials,

            /// <summary>Transparent (queue above 2500): the repair cannot move it.</summary>
            Transparent,

            /// <summary>Still outside the decal band after the repair.</summary>
            Blocked,

            /// <summary>Does not receive and "Show Blood On Facility Walls" is off.</summary>
            RepairOff,

            /// <summary>An item material the decal shield owns; never un-shielded.</summary>
            ItemShielded
        }

        /// <summary>
        /// What one <see cref="EnsureSurfaceReceivesDecals"/> call found: how the renderer was
        /// resolved, the surface's state and the material that state belongs to. When the hit
        /// sub-mesh is known (<see cref="HitMaterial"/>) the state is that material's; otherwise
        /// it is the best state among every resolved material.
        /// </summary>
        internal readonly struct SurfaceRepair
        {
            internal readonly SurfaceSource Source;
            internal readonly SurfaceState State;
            internal readonly Renderer Renderer;
            internal readonly Material Material;
            internal readonly bool HitMaterial;

            internal SurfaceRepair(SurfaceSource source, SurfaceState state, Renderer renderer, Material material, bool hitMaterial)
            {
                Source = source;
                State = state;
                Renderer = renderer;
                Material = material;
                HitMaterial = hitMaterial;
            }

            internal bool Receives => State == SurfaceState.Receives || State == SurfaceState.Repaired;
        }

        // Renderer bounds are grown by this much (m) on every side before testing a hit point.
        private const float SurfaceBoundsMargin = 0.1f;

        // Bounds search: the collider and at most this many ancestors up (a tile's own root, not the
        // dungeon), never into a scene root or an ancestor with more direct children than
        // SurfaceSearchMaxChildren (an outdoor environment root), at most this many candidates kept
        // per collider, at most this many renderers repaired for one hit.
        private const int SurfaceSearchDepth = 2;
        private const int SurfaceSearchMaxChildren = 64;
        private const int MaxSurfaceCandidates = 128;
        private const int MaxResolvedRenderers = 4;
        private const int MaxCachedColliders = 256;
        private const int MaxCachedCandidates = 8192;

        private static readonly Dictionary<int, CandidateSpan> SurfaceCandidates = new Dictionary<int, CandidateSpan>(64);
        private static readonly List<Renderer> CandidateRenderers = new List<Renderer>(256);
        private static readonly List<Bounds> CandidateBounds = new List<Bounds>(256);
        private static readonly List<MeshRenderer> SearchScratch = new List<MeshRenderer>(256);
        private static readonly List<Renderer> ResolvedRenderers = new List<Renderer>(MaxResolvedRenderers);
        private static readonly List<Material> RoomMaterialScratch = new List<Material>(4);

        /// <summary>
        /// Audit — and, when "Show Blood On Facility Walls" is on, fix — the surface a
        /// world blood decal just landed on at <paramref name="point"/>, and say what it found.
        ///
        /// Floors showed blood and walls never did, from identical placement code, because
        /// the interior wall/tile materials ship with HDRP's "Receive Decals" cleared. This
        /// is the exact inverse of ShieldMaterial: set _SupportDecals, drop _DISABLE_DECALS,
        /// and move the render queue back INTO HDRP's 2225..2500 decal band so the surface
        /// rejoins the decal depth-prepass renderer list.
        ///
        /// Only ever reached for colliders that already passed the item/player/enemy
        /// rejection filter, i.e. static room geometry, and shielded item materials are
        /// skipped explicitly so the two systems can never fight over one material.
        /// <paramref name="triangleIndex"/> is the hit's (-1 when unknown); it names the hit
        /// sub-mesh of a multi-material tile mesh, so the returned state is the hit material's.
        /// </summary>
        internal static SurfaceRepair EnsureSurfaceReceivesDecals(Collider collider, Vector3 point, int triangleIndex, StringBuilder verbose)
        {
            if (collider == null)
                return new SurfaceRepair(SurfaceSource.None, SurfaceState.NoRenderer, null, null, false);

            SurfaceSource source = ResolveSurfaceRenderers(collider, point, ResolvedRenderers);
            if (ResolvedRenderers.Count == 0)
            {
                verbose?.Append(" surfaceMat=<no renderer: ").Append(Describe(source)).Append('>');
                return new SurfaceRepair(source, SurfaceState.NoRenderer, null, null, false);
            }

            verbose?.Append(" renderer=").Append(Describe(source));
            bool allowFix = BloodFXBootstrap.EnableDecalsOnRoomMaterials?.Value ?? true;
            Renderer first = ResolvedRenderers[0];
            SurfaceState best = SurfaceState.NoMaterials;
            Material bestMaterial = null;
            Material hitMaterial = null;
            SurfaceState hitState = SurfaceState.NoMaterials;

            for (int r = 0; r < ResolvedRenderers.Count; r++)
            {
                ResolvedRenderers[r].GetSharedMaterials(RoomMaterialScratch);
                int hitSlot = r == 0 && source == SurfaceSource.Self
                    ? (RoomMaterialScratch.Count == 1 ? 0 : HitSubMesh(collider, first, triangleIndex))
                    : -1;

                for (int i = 0; i < RoomMaterialScratch.Count; i++)
                {
                    Material material = RoomMaterialScratch[i];
                    if (material == null)
                        continue;

                    if (verbose != null)
                        AppendMaterialAudit(verbose, " surfaceMat", material);

                    SurfaceState state = RepairRoomMaterial(material, allowFix, verbose);
                    if (i == hitSlot)
                    {
                        hitMaterial = material;
                        hitState = state;
                    }

                    if (bestMaterial == null || Rank(state) > Rank(best))
                    {
                        best = state;
                        bestMaterial = material;
                    }
                }

                RoomMaterialScratch.Clear();
            }

            ResolvedRenderers.Clear();
            if (bestMaterial == null)
                verbose?.Append(" surfaceMat=<none>");

            return hitMaterial != null
                ? new SurfaceRepair(source, hitState, first, hitMaterial, true)
                : new SurfaceRepair(source, best, first, bestMaterial, false);
        }

        /// <summary>Forget the cached bounds-search candidates (round clear: the level they belong to may be gone).</summary>
        internal static void ResetSurfaceCache()
        {
            SurfaceCandidates.Clear();
            CandidateRenderers.Clear();
            CandidateBounds.Clear();
        }

        /// <summary>Lower-case name for Info lines: self, parent, child, bounds, none, disabled or terrain.</summary>
        internal static string Describe(SurfaceSource source)
        {
            switch (source)
            {
                case SurfaceSource.Self: return "self";
                case SurfaceSource.Parent: return "parent";
                case SurfaceSource.Child: return "child";
                case SurfaceSource.Bounds: return "bounds";
                case SurfaceSource.Disabled: return "disabled";
                case SurfaceSource.Terrain: return "terrain";
                default: return "none";
            }
        }

        /// <summary>Lower-case name for Info lines.</summary>
        internal static string Describe(SurfaceState state)
        {
            switch (state)
            {
                case SurfaceState.Receives: return "receives";
                case SurfaceState.Repaired: return "repaired";
                case SurfaceState.NoMaterials: return "no-materials";
                case SurfaceState.Transparent: return "transparent";
                case SurfaceState.Blocked: return "blocked";
                case SurfaceState.RepairOff: return "repair-off";
                case SurfaceState.ItemShielded: return "item-shielded";
                default: return "no-renderer";
            }
        }

        /// <summary>
        /// A raycast hit reports the collider, not the renderer. Facility tiles carry both on one
        /// GameObject, so the collider's own enabled renderer is taken when its bounds cover the
        /// hit point, then the nearest ancestor renderer on the same terms. Anything else (a
        /// disabled collision-mesh renderer, a helper volume, a split hierarchy) goes to the cached
        /// bounds search: enabled MeshRenderers under the collider or one of its nearest ancestors
        /// whose bounds cover the point. A TerrainCollider has no renderer to find and sits under
        /// outdoor roots too wide to search, so it resolves to <see cref="SurfaceSource.Terrain"/>.
        /// </summary>
        private static SurfaceSource ResolveSurfaceRenderers(Collider collider, Vector3 point, List<Renderer> resolved)
        {
            resolved.Clear();
            if (collider is TerrainCollider)
                return SurfaceSource.Terrain;

            Renderer own = collider.GetComponent<Renderer>();
            if (own != null && own.enabled && Covers(own.bounds, point))
            {
                resolved.Add(own);
                return SurfaceSource.Self;
            }

            Transform parent = collider.transform.parent;
            Renderer above = parent != null ? parent.GetComponentInParent<Renderer>() : null;
            if (above != null && above.enabled && Covers(above.bounds, point))
            {
                resolved.Add(above);
                return SurfaceSource.Parent;
            }

            SearchNearbyRenderers(collider, own, point, resolved);
            if (resolved.Count > 0)
                return resolved[0].transform.IsChildOf(collider.transform) ? SurfaceSource.Child : SurfaceSource.Bounds;

            return own != null && !own.enabled ? SurfaceSource.Disabled : SurfaceSource.None;
        }

        private static void SearchNearbyRenderers(Collider collider, Renderer own, Vector3 point, List<Renderer> resolved)
        {
            int key = collider.GetInstanceID();
            if (!SurfaceCandidates.TryGetValue(key, out CandidateSpan span) || span.Collider != collider)
            {
                span = CacheCandidates(collider, own);
                SurfaceCandidates[key] = span;
            }

            int end = span.Start + span.Count;
            for (int i = span.Start; i < end && resolved.Count < MaxResolvedRenderers; i++)
            {
                if (!Covers(CandidateBounds[i], point))
                    continue;

                Renderer candidate = CandidateRenderers[i];
                if (candidate != null && candidate.enabled)
                    resolved.Add(candidate);
            }
        }

        /// <summary>
        /// Once per collider: the enabled MeshRenderers whose bounds meet the collider's, from the
        /// collider's own subtree outward to <see cref="SurfaceSearchDepth"/> ancestors, stopping at
        /// the first level that has any. The climb stops below a scene root and below an ancestor
        /// with more than <see cref="SurfaceSearchMaxChildren"/> direct children, so an outdoor
        /// environment root is never enumerated. Every hit on the collider lies inside its bounds, so
        /// a renderer covering one must be among these when it sits under a searched level. Kept with
        /// their bounds (room geometry does not move), so later hits test the point without touching
        /// the hierarchy.
        /// </summary>
        private static CandidateSpan CacheCandidates(Collider collider, Renderer own)
        {
            if (SurfaceCandidates.Count >= MaxCachedColliders || CandidateRenderers.Count + MaxSurfaceCandidates > MaxCachedCandidates)
                ResetSurfaceCache();

            int start = CandidateRenderers.Count;
            Bounds area = collider.bounds;
            area.Expand(SurfaceBoundsMargin * 2f);
            Transform root = collider.transform;
            for (int depth = 0; depth <= SurfaceSearchDepth; depth++)
            {
                root.GetComponentsInChildren(false, SearchScratch);
                for (int i = 0; i < SearchScratch.Count && CandidateRenderers.Count - start < MaxSurfaceCandidates; i++)
                {
                    MeshRenderer renderer = SearchScratch[i];
                    if (renderer == null || renderer == own || !renderer.enabled)
                        continue;

                    Bounds bounds = renderer.bounds;
                    if (!area.Intersects(bounds))
                        continue;

                    CandidateRenderers.Add(renderer);
                    CandidateBounds.Add(bounds);
                }

                SearchScratch.Clear();
                if (CandidateRenderers.Count > start)
                    break;

                Transform up = root.parent;
                if (up == null || up.parent == null || up.childCount > SurfaceSearchMaxChildren)
                    break;

                root = up;
            }

            return new CandidateSpan(collider, start, CandidateRenderers.Count - start);
        }

        private static bool Covers(Bounds bounds, Vector3 point)
        {
            Vector3 min = bounds.min;
            Vector3 max = bounds.max;
            return point.x >= min.x - SurfaceBoundsMargin && point.x <= max.x + SurfaceBoundsMargin
                && point.y >= min.y - SurfaceBoundsMargin && point.y <= max.y + SurfaceBoundsMargin
                && point.z >= min.z - SurfaceBoundsMargin && point.z <= max.z + SurfaceBoundsMargin;
        }

        /// <summary>
        /// The material slot of the sub-mesh a MeshCollider hit landed on, when the collider and the
        /// renderer share one mesh (facility tiles put floor, wall and ceiling in one); -1 otherwise.
        /// Reads sub-mesh ranges only, never vertex or index data.
        /// </summary>
        private static int HitSubMesh(Collider collider, Renderer renderer, int triangleIndex)
        {
            if (triangleIndex < 0 || !(collider is MeshCollider meshCollider))
                return -1;

            Mesh mesh = meshCollider.sharedMesh;
            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (mesh == null || filter == null || filter.sharedMesh != mesh)
                return -1;

            try
            {
                long index = (long)triangleIndex * 3;
                for (int s = 0; s < mesh.subMeshCount; s++)
                {
                    if (mesh.GetTopology(s) != MeshTopology.Triangles)
                        return -1;

                    long first = mesh.GetIndexStart(s);
                    if (index >= first && index < first + mesh.GetIndexCount(s))
                        return s;
                }
            }
            catch (UnityException)
            {
                // A mesh that refuses even its sub-mesh table: report the renderer's best state instead.
            }

            return -1;
        }

        /// <summary>One room material's state after the once-per-material repair.</summary>
        private static SurfaceState RepairRoomMaterial(Material material, bool allowFix, StringBuilder verbose)
        {
            if (ShieldedMaterials.Contains(material.GetInstanceID()))
            {
                verbose?.Append(" [skipped: item-shielded]");
                return SurfaceState.ItemShielded;
            }

            bool received = ClassifyDecalReception(material, out _) == DecalReception.OpaqueDecalBand;
            if (allowFix && !received)
                MakeMaterialReceiveDecals(material, verbose);

            DecalReception after = ClassifyDecalReception(material, out _);
            if (after == DecalReception.OpaqueDecalBand)
                return received ? SurfaceState.Receives : SurfaceState.Repaired;
            if (after == DecalReception.Transparent)
                return SurfaceState.Transparent;

            return allowFix ? SurfaceState.Blocked : SurfaceState.RepairOff;
        }

        /// <summary>Which of two material states describes a multi-material surface better: receiving wins.</summary>
        private static int Rank(SurfaceState state)
        {
            switch (state)
            {
                case SurfaceState.Repaired: return 6;
                case SurfaceState.Receives: return 5;
                case SurfaceState.Transparent: return 4;
                case SurfaceState.RepairOff: return 3;
                case SurfaceState.Blocked: return 2;
                case SurfaceState.ItemShielded: return 1;
                default: return 0;
            }
        }

        private readonly struct CandidateSpan
        {
            internal readonly Collider Collider;
            internal readonly int Start;
            internal readonly int Count;

            internal CandidateSpan(Collider collider, int start, int count)
            {
                Collider = collider;
                Start = start;
                Count = count;
            }
        }

        private static void MakeMaterialReceiveDecals(Material material, StringBuilder verbose)
        {
            // Never un-shield an item: the shield is the only thing keeping blood off held props.
            if (ShieldedMaterials.Contains(material.GetInstanceID()))
            {
                verbose?.Append(" [skipped: item-shielded]");
                return;
            }

            if (!ReceptiveMaterials.Add(material.GetInstanceID()))
                return;

            if (!ApplyDecalReception(material))
                return;

            _receptiveMaterialCount++;
            verbose?.Append(" [FIXED -> receives decals, queue=").Append(material.renderQueue).Append(']');

            BloodFXBootstrap.Trace(
                $"room material '{material.name}' (shader '{(material.shader != null ? material.shader.name : "<null>")}') "
                + $"switched to decal-receiving; queue={material.renderQueue}, total fixed={_receptiveMaterialCount}.");
        }

        /// <summary>
        /// The three writes that make one material decal-receiving, and nothing else — no dedupe
        /// set, no counter, no logging. Returns true when this call actually changed something.
        ///
        /// The bookkeeping lives in the callers because the two callers need opposite bookkeeping:
        /// a shared room material must be touched once ever, a per-instance copy must be touched
        /// every single time. See <see cref="MakeInstanceMaterialReceiveDecals"/>.
        /// </summary>
        private static bool ApplyDecalReception(Material material)
        {
            bool touched = false;

            if (material.HasProperty(SupportDecalsId) && material.GetFloat(SupportDecalsId) <= 0f)
            {
                material.SetFloat(SupportDecalsId, 1f);
                touched = true;
            }

            if (material.IsKeywordEnabled(DisableDecalsKeyword))
            {
                material.DisableKeyword(DisableDecalsKeyword);
                touched = true;
            }

            // Move back into the decal band, preserving the sort offset and the alpha-test
            // bucket the material was already in. Note what is NOT handled: a transparent
            // material (queue > QueueOpaqueMax) matches neither branch and is left exactly
            // where it is. That is deliberate — a render-queue write alone would not turn an
            // alpha-blended material opaque, it would only sort it wrongly — but it means a
            // caller that ignores the return of ClassifyDecalReception gets a silent no-op.
            int queue = material.renderQueue;
            if (queue >= QueueOpaque && queue < QueueOpaqueDecal)
            {
                material.renderQueue = QueueOpaqueDecal + (queue - QueueOpaque);
                touched = true;
            }
            else if (queue >= QueueOpaqueAlphaTest && queue < QueueOpaqueAlphaTestDecal)
            {
                material.renderQueue = Mathf.Min(
                    QueueOpaqueAlphaTestDecal + (queue - QueueOpaqueAlphaTest),
                    QueueOpaqueMax);
                touched = true;
            }

            return touched;
        }

        // -------------------------------------------- per-instance copies (creature skin)

        /// <summary>How HDRP will treat one material as a decal RECEIVER.</summary>
        public enum DecalReception
        {
            /// <summary>
            /// Decals enabled and the render queue sits inside HDRP's 2225..2500 opaque decal
            /// band, so the surface is in the decal depth-prepass renderer list. The only path
            /// this build is known to actually draw.
            /// </summary>
            OpaqueDecalBand,

            /// <summary>
            /// Decals enabled but the material is transparent (queue > 2500). HDRP routes those
            /// through the forward transparent decal path rather than the opaque band, and that
            /// path has never been shown to draw here. Unproven rather than failed — and nothing
            /// in <see cref="ApplyDecalReception"/> can move it.
            /// </summary>
            Transparent,

            /// <summary>
            /// _SupportDecals cleared, _DISABLE_DECALS set, or opaque and below 2225. No decal
            /// can land on this surface.
            /// </summary>
            Blocked,
        }

        /// <summary>
        /// The single decal-reception verdict, shared by the audit line and by the per-instance
        /// fixer so the two can never disagree about what "receives decals" means.
        /// </summary>
        internal static DecalReception ClassifyDecalReception(Material material, out int queue)
        {
            queue = 0;
            if (material == null)
                return DecalReception.Blocked;

            queue = material.renderQueue;

            if (material.HasProperty(SupportDecalsId) && material.GetFloat(SupportDecalsId) <= 0f)
                return DecalReception.Blocked;
            if (material.IsKeywordEnabled(DisableDecalsKeyword))
                return DecalReception.Blocked;
            if (queue > QueueOpaqueMax)
                return DecalReception.Transparent;

            return queue >= QueueOpaqueDecal ? DecalReception.OpaqueDecalBand : DecalReception.Blocked;
        }

        /// <summary>
        /// Force one PER-INSTANCE material copy to receive decals, and append its verdict to
        /// <paramref name="verbose"/>. This is how a creature's own skin is made paintable
        /// (#374 Phase 0) — always on the copies <c>Renderer.materials</c> hands out, never on
        /// the shared bundle asset, which every other spawn and the pack itself are reading.
        ///
        /// Deliberately shares none of <see cref="MakeMaterialReceiveDecals"/>'s bookkeeping:
        ///
        ///   - No <see cref="ReceptiveMaterials"/> dedupe. That set is never cleared and Unity
        ///     recycles instance IDs, so the fresh copy made for a second spawn can collide with
        ///     a destroyed one's ID. On a shared room material a redundant skip costs nothing;
        ///     on a per-instance copy it means that spawn is silently never made receptive.
        ///   - No <see cref="ShieldedMaterials"/> check, for the same recycled-ID reason, and
        ///     because these copies are minted by this plugin from a known creature material.
        ///     There is no held prop to protect here, and a false positive would be the same
        ///     silent skip in a different disguise.
        ///
        /// Act on the returned verdict rather than assuming success:
        /// <see cref="DecalReception.Transparent"/> is a real outcome the writes cannot fix.
        /// </summary>
        public static DecalReception MakeInstanceMaterialReceiveDecals(Material material, StringBuilder verbose)
        {
            if (material == null)
            {
                verbose?.Append(" <null mat>");
                return DecalReception.Blocked;
            }

            bool changed = ApplyDecalReception(material);
            DecalReception reception = ClassifyDecalReception(material, out int queue);

            if (verbose != null)
            {
                AppendMaterialAudit(verbose, " |", material);
                verbose.Append(changed ? " [FIXED]" : " [already set]");

                // Never report this as a bare boolean: the two failure modes need different
                // answers, and both of them look identical from "receivesDecals=false".
                if (reception == DecalReception.Transparent)
                {
                    verbose.Append(" [UNPROVEN: transparent, queue=").Append(queue)
                        .Append(" is above the ").Append(QueueOpaqueDecal).Append("..").Append(QueueOpaqueMax)
                        .Append(" opaque decal band and cannot be moved into it]");
                }
                else if (reception == DecalReception.Blocked)
                {
                    verbose.Append(" [BLOCKED: queue=").Append(queue)
                        .Append(" outside ").Append(QueueOpaqueDecal).Append("..").Append(QueueOpaqueMax)
                        .Append(", or decals still disabled on the material]");
                }
            }

            return reception;
        }

        // ------------------------------------- player and corpse receivers (#1301)

        /// <summary>
        /// Make the four player renderers able to show body wounds. Vanilla suits already receive
        /// decals as authored (HDRP/Lit, queue 2225, _SupportDecals 1), so for them this only
        /// classifies and changes nothing. A slot that does not receive is repaired on a copy made for
        /// that renderer, never on the shared suit material every player and the suit rack read.
        ///
        /// Runs on every wound (no allocation unless a slot needs a copy) and after
        /// <c>UnlockableSuit.SwitchSuitForPlayer</c>, which assigns the shared suit material straight
        /// over whatever slot 0 held, a copy of ours included.
        /// </summary>
        internal static void EnsurePlayerReceivesDecals(PlayerControllerB player)
        {
            if (player == null)
                return;

            ReleaseOrphanedMaterials();
            RepairRenderer(player.thisPlayerModel, "thisPlayerModel", false);
            RepairRenderer(player.thisPlayerModelLOD1, "thisPlayerModelLOD1", false);
            RepairRenderer(player.thisPlayerModelLOD2, "thisPlayerModelLOD2", false);
            RepairRenderer(player.thisPlayerModelArms, "thisPlayerModelArms", false);
        }

        /// <summary>
        /// The corpse counterpart of <see cref="EnsurePlayerReceivesDecals"/>. Must run after
        /// <c>DeadBodyInfo.Start</c>: that is where the corpse gets its suit material and where its
        /// renderingLayerMask is overwritten (DeadBodyInfo.cs:164-171). The renderer lookup is the one
        /// vanilla uses there.
        /// </summary>
        internal static void EnsureCorpseReceivesDecals(DeadBodyInfo body)
        {
            if (body == null)
                return;

            SkinnedMeshRenderer renderer = body.GetComponentInChildren<SkinnedMeshRenderer>();
            if (renderer == null)
                return;

            ReleaseOrphanedMaterials();
            RepairRenderer(renderer, "corpse", true);
        }

        /// <summary>
        /// <c>StartOfRound.ReviveDeadPlayers</c> destroys every corpse in the same call, so their copies
        /// go now. Object.Destroy is deferred to the end of the frame for both, so no corpse ever
        /// renders with a destroyed material.
        /// </summary>
        internal static void ReleaseCorpseMaterials()
        {
            for (int i = OwnedMaterials.Count - 1; i >= 0; i--)
            {
                if (OwnedMaterials[i].Corpse)
                    ReleaseOwnedAt(i);
            }
        }

        /// <summary>
        /// Copy-on-repair for one renderer. Only a slot that classifies as not receiving AND uses
        /// HDRP/Lit is copied: <see cref="ApplyDecalReception"/> is written against HDRP/Lit's
        /// properties and render-queue bands. Transparent materials (SuitManMat) and other shaders
        /// (model-replacement suits) are logged once per (renderer, shader) and left untouched; a
        /// (renderer, material) pair found unsupported or unrepairable is skipped until the next
        /// round clear. The copy is assigned through a copy of the sharedMaterials array, so the other
        /// slots keep their shared materials.
        /// </summary>
        private static void RepairRenderer(Renderer renderer, string label, bool corpse)
        {
            if (renderer == null)
                return;

            renderer.GetSharedMaterials(SlotScratch);
            Material[] assigned = null;
            long rendererKey = (long)renderer.GetInstanceID() << 32;

            for (int slot = 0; slot < SlotScratch.Count; slot++)
            {
                Material material = SlotScratch[slot];
                if (material == null || IsOwnedCopy(material))
                    continue;

                long slotKey = rendererKey | (uint)material.GetInstanceID();
                if (SkippedReceiverSlots.Contains(slotKey))
                    continue;

                DecalReception reception = ClassifyDecalReception(material, out int queue);
                if (reception == DecalReception.OpaqueDecalBand)
                    continue;

                if (reception == DecalReception.Transparent || material.shader == null
                    || material.shader.name != HdrpLitShaderName)
                {
                    SkippedReceiverSlots.Add(slotKey);
                    LogUnsupportedReceiver(
                        renderer,
                        material,
                        label,
                        reception == DecalReception.Transparent ? $"transparent (queue {queue})" : "not HDRP/Lit");
                    continue;
                }

                var copy = new Material(material) { name = material.name + " (BloodFX decals)" };
                ApplyDecalReception(copy);
                if (ClassifyDecalReception(copy, out _) != DecalReception.OpaqueDecalBand)
                {
                    Object.Destroy(copy);
                    SkippedReceiverSlots.Add(slotKey);
                    LogUnsupportedReceiver(renderer, material, label, $"not repairable (queue {queue})");
                    continue;
                }

                if (assigned == null)
                    assigned = SlotScratch.ToArray();
                assigned[slot] = copy;
                OwnedMaterials.Add(new OwnedMaterial(renderer, slot, copy, corpse));

                BloodFXBootstrap.Trace(
                    $"receiver repair: {label} '{renderer.name}' slot {slot} material '{material.name}' "
                    + $"queue {queue} -> per-renderer copy at queue {copy.renderQueue}.");
            }

            SlotScratch.Clear();
            if (assigned != null)
                renderer.sharedMaterials = assigned;
        }

        private static bool IsOwnedCopy(Material material)
        {
            for (int i = 0; i < OwnedMaterials.Count; i++)
            {
                if (OwnedMaterials[i].Copy == material)
                    return true;
            }

            return false;
        }

        /// <summary>
        /// Destroy every copy that no renderer shows any more: its renderer is gone, or something
        /// (a suit switch, the join-time suit sync) assigned another material over its slot.
        /// </summary>
        private static void ReleaseOrphanedMaterials()
        {
            for (int i = OwnedMaterials.Count - 1; i >= 0; i--)
            {
                OwnedMaterial owned = OwnedMaterials[i];
                if (owned.Renderer == null)
                {
                    ReleaseOwnedAt(i);
                    continue;
                }

                owned.Renderer.GetSharedMaterials(SlotScratch);
                bool installed = owned.Slot < SlotScratch.Count && SlotScratch[owned.Slot] == owned.Copy;
                SlotScratch.Clear();
                if (!installed)
                    ReleaseOwnedAt(i);
            }
        }

        private static void ReleaseOwnedAt(int index)
        {
            Material copy = OwnedMaterials[index].Copy;
            OwnedMaterials.RemoveAt(index);
            if (copy != null)
                Object.Destroy(copy);
        }

        private static void LogUnsupportedReceiver(Renderer renderer, Material material, string label, string reason)
        {
            Shader shader = material.shader;
            long key = ((long)renderer.GetInstanceID() << 32) | (uint)(shader != null ? shader.GetInstanceID() : 0);
            if (!UnsupportedReceivers.Add(key))
                return;

            BloodFXBootstrap.Log?.LogInfo(
                $"[Y4NGZCompany.BloodFX] Body blood cannot show on {label} '{renderer.name}': material "
                + $"'{material.name}' (shader '{(shader != null ? shader.name : "<null>")}') is {reason}; "
                + "left untouched.");
        }

        private readonly struct OwnedMaterial
        {
            internal readonly Renderer Renderer;
            internal readonly int Slot;
            internal readonly Material Copy;
            internal readonly bool Corpse;

            internal OwnedMaterial(Renderer renderer, int slot, Material copy, bool corpse)
            {
                Renderer = renderer;
                Slot = slot;
                Copy = copy;
                Corpse = corpse;
            }
        }

        internal static void ResetPlayerState()
        {
            AuditedPlayers.Clear();
            SkippedReceiverSlots.Clear();
            ReleaseOrphanedMaterials();
        }

        // ------------------------------------------------------------- audit (task 1)

        /// <summary>
        /// One-time enumeration of a player's SkinnedMeshRenderers on their first body decal.
        /// Answers "can the suit show blood at all" without needing to see it.
        /// </summary>
        internal static void AuditPlayerMaterials(PlayerControllerB player)
        {
            if (player == null || !BloodFXBootstrap.Verbose)
                return;
            if (!AuditedPlayers.Add(player.GetInstanceID()))
                return;

            var builder = new StringBuilder(512);
            builder.Append("material audit: player='").Append(SafeName(player)).Append("' ");

            AppendRendererAudit(builder, "thisPlayerModel", player.thisPlayerModel);
            AppendRendererAudit(builder, "LOD1", player.thisPlayerModelLOD1);
            AppendRendererAudit(builder, "LOD2", player.thisPlayerModelLOD2);
            AppendRendererAudit(builder, "arms", player.thisPlayerModelArms);

            BloodFXBootstrap.Trace(builder.ToString());
        }

        private static void AppendRendererAudit(StringBuilder builder, string label, Renderer renderer)
        {
            builder.Append('[').Append(label).Append(": ");
            if (renderer == null)
            {
                builder.Append("null] ");
                return;
            }

            builder.Append("renderingLayerMask=0x").Append(renderer.renderingLayerMask.ToString("X"));

            Material[] materials = renderer.sharedMaterials;
            if (materials == null || materials.Length == 0)
            {
                builder.Append(" no materials] ");
                return;
            }

            for (int i = 0; i < materials.Length; i++)
                AppendMaterialAudit(builder, " |", materials[i]);

            builder.Append("] ");
        }

        /// <summary>
        /// The single material verdict format, shared by the suit audit and the world-surface
        /// audit so the two can be compared line for line.
        /// </summary>
        private static void AppendMaterialAudit(StringBuilder builder, string label, Material material)
        {
            builder.Append(label);

            if (material == null)
            {
                builder.Append(" <null mat>");
                return;
            }

            bool hasProperty = material.HasProperty(SupportDecalsId);
            float supportDecals = hasProperty ? material.GetFloat(SupportDecalsId) : -1f;
            bool disabledKeyword = material.IsKeywordEnabled(DisableDecalsKeyword);
            int queue = material.renderQueue;
            bool opaque = queue <= QueueOpaqueMax;
            bool inDecalQueue = queue >= QueueOpaqueDecal && queue <= QueueOpaqueMax;

            // An opaque surface must ALSO sit in HDRP's decal queue band, or it is left out of
            // the decal depth-prepass renderer list and no decal can reach it whatever the
            // keyword says. That is the wall-vs-floor discriminator. Taken from the shared
            // classifier so this line and the per-instance fixer cannot drift apart.
            bool receives = ClassifyDecalReception(material, out _) != DecalReception.Blocked;

            builder.Append(" '").Append(material.name).Append("' shader='")
                .Append(material.shader != null ? material.shader.name : "<null>")
                .Append("' _SupportDecals=").Append(hasProperty ? supportDecals.ToString("0.##") : "n/a")
                .Append(" DECALS_OFF=").Append(disabledKeyword)
                .Append(" queue=").Append(queue)
                .Append(opaque ? (inDecalQueue ? "(decal range)" : "(no-decal range)") : "(transparent)")
                .Append(" receivesDecals=").Append(receives);
        }

        internal static string SafeName(PlayerControllerB player)
        {
            if (player == null)
                return "<null>";

            return string.IsNullOrEmpty(player.playerUsername)
                ? "player" + player.playerClientId.ToString()
                : player.playerUsername;
        }
    }

    /// <summary>
    /// Hooks that keep item materials out of the decal receiver set. The StartOfRound sweep
    /// is the bulk pass; GrabItemOnClient is the safety net for anything spawned outside the
    /// registry (modded items, enemy-dropped props).
    /// </summary>
    [HarmonyPatch]
    internal static class BloodFXDecalShieldPatches
    {
        [HarmonyPatch(typeof(StartOfRound), "Start")]
        [HarmonyPostfix]
        private static void StartOfRoundStartPostfix()
        {
            BloodFXDecalSurfaces.SweepItemPrefabs();
        }

        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.GrabItemOnClient))]
        [HarmonyPostfix]
        private static void GrabItemOnClientPostfix(GrabbableObject __instance)
        {
            if (__instance == null)
                return;

            int changed = BloodFXDecalSurfaces.ShieldHierarchy(__instance.gameObject);
            if (changed > 0)
                BloodFXBootstrap.Trace($"item shield: '{__instance.name}' -> {changed} materials marked no-decals.");
        }

        [HarmonyPatch(typeof(GrabbableObject), nameof(GrabbableObject.EquipItem))]
        [HarmonyPostfix]
        private static void EquipItemPostfix(GrabbableObject __instance)
        {
            if (__instance == null)
                return;

            BloodFXDecalSurfaces.ShieldHierarchy(__instance.gameObject);
        }
    }
}
