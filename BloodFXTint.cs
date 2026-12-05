using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// Runtime recolouring for blood (#120). Nothing in this system carried colour before: the
    /// bundle materials did, which is precisely why a tint is possible at all — the decal textures
    /// are greyscale masks with no hue baked into them.
    ///
    /// <b>The sentinel is alpha, and it means "leave the authored colour alone".</b> A tint of
    /// <see cref="Color.clear"/> — or anything with a non-positive alpha — is not a transparent
    /// blood colour, it is the instruction to draw the asset exactly as authored. Human blood is
    /// already red in the bundle, so the flesh path passes clear and gets the shipped look bit for
    /// bit; only the species that bleed something else pay for a tint. That asymmetry is deliberate:
    /// the red path is the one with an in-game verdict behind it and it should stay byte-identical.
    ///
    /// <b>Particles and decals need different mechanisms.</b> Every shipped blood particle system
    /// renders with Shader_LiquidBase, a graph with no Vertex Color node: a ParticleSystem's start
    /// colour never reaches the pixel, and the red comes from the material's <c>_MainColor</c> and
    /// <c>_SecondaryColor</c>. Particles therefore take a per-renderer <c>MaterialPropertyBlock</c>
    /// on those two properties, which shares nothing with any other renderer and costs no batching
    /// (a ParticleSystemRenderer is never SRP-Batcher compatible). An HDRP <see cref="DecalProjector"/>
    /// is drawn by the decal system rather than by a <c>Renderer</c>, so a block does nothing at all
    /// there and the only lever is the material itself, which is why decals still need the cached
    /// tinted material below.
    /// </summary>
    internal static class BloodFXTint
    {
        /// <summary>Shader_Decal.shadergraph's three colour inputs. <c>_MainColor</c> alone is not
        /// enough: the shipped material leaves red in the specular highlight and the rim, so a green
        /// decal tinted through main only reads as green with a red sheen.</summary>
        private const string MainColorProperty = "_MainColor";
        private const string SecondaryColorProperty = "_SecondaryColor";
        private const string SpecularColorProperty = "_SpecularColor";

        /// <summary>
        /// The colours a pack VFX Graph exposes (#1439 W9-D1): the wound set's four graphs draw their
        /// red from these, through Shader_LiquidBase, over greyscale masks. All three move under a
        /// tint, the highlight too, because the authored highlight (1,0.78,0.75) is itself a pale red.
        /// </summary>
        internal static readonly string[] GraphColorProperties = { "BloodColorMain", "BloodColorSecondary", "BloodSpecularColor" };

        private static readonly int[] GraphColorIds =
        {
            Shader.PropertyToID(GraphColorProperties[0]),
            Shader.PropertyToID(GraphColorProperties[1]),
            Shader.PropertyToID(GraphColorProperties[2]),
        };

        /// <summary>
        /// One instanced material per (source material, tint) pair, for the lifetime of the session.
        ///
        /// <b>A cache, not a clone per decal.</b> The environment spray places up to seven decals per
        /// event against a 48-decal cap; instantiating a Material for each would leak one native
        /// object per decal with nothing to destroy them, because the projector's material is not
        /// owned by the GameObject the registry destroys.
        /// </summary>
        private static readonly Dictionary<long, Material> Instances = new Dictionary<long, Material>(8);

        /// <summary>Whether a tint asks for anything at all. See the alpha sentinel above.</summary>
        internal static bool IsTinted(Color tint)
        {
            return BloodFXTintRule.IsTinted(tint.a);
        }

        /// <summary>
        /// The particle graph's two blood colours. <c>_SpecularColor</c> is left alone on purpose:
        /// in Shader_LiquidBase it is the shader's warm-white highlight added on top, not a blood hue,
        /// and tinting it would grey or colour the gloss of every species.
        /// </summary>
        private static readonly int MainColorId = Shader.PropertyToID(MainColorProperty);
        private static readonly int SecondaryColorId = Shader.PropertyToID(SecondaryColorProperty);

        /// <summary>
        /// One block for every particle renderer, created on the first tinted play (main thread).
        /// Reuse is safe because <c>SetPropertyBlock</c> copies the values into the renderer; the
        /// block is cleared before each write so one renderer's colours never reach the next.
        /// </summary>
        private static MaterialPropertyBlock _particleBlock;

        /// <summary>(material, tint) keys already traced, so a verbose session logs each colour once.</summary>
        private static readonly HashSet<long> TracedParticleTints = new HashSet<long>();

        /// <summary>
        /// Tint a particle renderer through its property block: each of <c>_MainColor</c> and
        /// <c>_SecondaryColor</c> the material has becomes its authored colour moved by
        /// <see cref="BloodFXTintRule.TintAuthoredColor"/>, keeping the authored alpha.
        ///
        /// False, writing nothing, when the renderer or its material is missing, the tint is the
        /// "authored" sentinel, or the material has neither property; a future particle shader with
        /// different inputs then draws its authored colour rather than a block it ignores. Allocates
        /// nothing past the first call, except the once-per-colour trace while verbose logging is on.
        /// </summary>
        internal static bool ApplyParticleTint(ParticleSystemRenderer renderer, Color tint)
        {
            if (renderer == null || !IsTinted(tint))
                return false;

            Material source = renderer.sharedMaterial;
            if (source == null)
                return false;

            bool hasMain = source.HasProperty(MainColorId);
            bool hasSecondary = source.HasProperty(SecondaryColorId);
            if (!hasMain && !hasSecondary)
                return false;

            if (_particleBlock == null)
                _particleBlock = new MaterialPropertyBlock();

            _particleBlock.Clear();
            Color main = default;
            Color secondary = default;
            if (hasMain)
            {
                main = TintParticleColor(source.GetColor(MainColorId), tint);
                _particleBlock.SetColor(MainColorId, main);
            }

            if (hasSecondary)
            {
                secondary = TintParticleColor(source.GetColor(SecondaryColorId), tint);
                _particleBlock.SetColor(SecondaryColorId, secondary);
            }

            renderer.SetPropertyBlock(_particleBlock);

            if (BloodFXBootstrap.Verbose && TracedParticleTints.Add(Key(source, tint)))
            {
                BloodFXBootstrap.Trace(
                    $"particle tint source='{source.name}' tint=({tint.r:0.##},{tint.g:0.##},{tint.b:0.##}) "
                    + $"main={FormatParticleColor(hasMain, main)} secondary={FormatParticleColor(hasSecondary, secondary)} "
                    + $"renderer='{renderer.gameObject.name}'.");
            }

            return true;
        }

        /// <summary>
        /// Remove a particle renderer's property block. Null removes the block outright, so the
        /// renderer draws its shared material exactly as authored again.
        /// </summary>
        internal static void ClearParticleTint(ParticleSystemRenderer renderer)
        {
            if (renderer != null)
                renderer.SetPropertyBlock(null);
        }

        private static Color TintParticleColor(Color authored, Color tint)
        {
            BloodFXTintRule.TintAuthoredColor(
                authored.r, authored.g, authored.b, tint.r, tint.g, tint.b, out float r, out float g, out float b);
            return new Color(r, g, b, authored.a);
        }

        private static string FormatParticleColor(bool present, Color color)
        {
            return present ? $"({color.r:0.###},{color.g:0.###},{color.b:0.###})" : "none";
        }

        /// <summary>
        /// Read a graph instance's authored <see cref="GraphColorProperties"/> into
        /// <paramref name="authored"/> (length 3). Call it on a fresh instance, before any tint has
        /// overridden them. False when the graph lacks one of them.
        /// </summary>
        internal static bool ReadGraphColors(UnityEngine.VFX.VisualEffect effect, Vector4[] authored)
        {
            for (int i = 0; i < GraphColorIds.Length; i++)
            {
                if (!effect.HasVector4(GraphColorIds[i]))
                    return false;

                authored[i] = effect.GetVector4(GraphColorIds[i]);
            }

            return true;
        }

        /// <summary>
        /// Tint a pack graph (#1439 W9-D1): each of its three colours becomes its authored value
        /// moved by <see cref="BloodFXTintRule.TintAuthoredColor"/>, keeping the authored alpha, as
        /// an override on this instance only. No-op for the "authored" sentinel. Allocates nothing.
        /// </summary>
        internal static void ApplyGraphTint(UnityEngine.VFX.VisualEffect effect, Vector4[] authored, Color tint)
        {
            if (effect == null || !IsTinted(tint))
                return;

            for (int i = 0; i < GraphColorIds.Length; i++)
            {
                Vector4 a = authored[i];
                BloodFXTintRule.TintAuthoredColor(a.x, a.y, a.z, tint.r, tint.g, tint.b, out float r, out float g, out float b);
                effect.SetVector4(GraphColorIds[i], new Vector4(r, g, b, a.w));
            }
        }

        /// <summary>Drop a graph's colour overrides, so it draws its authored colours again.</summary>
        internal static void ClearGraphTint(UnityEngine.VFX.VisualEffect effect)
        {
            if (effect == null)
                return;

            for (int i = 0; i < GraphColorIds.Length; i++)
                effect.ResetOverride(GraphColorIds[i]);
        }

        /// <summary>
        /// Point a freshly spawned decal's projector at a tinted copy of its own material.
        ///
        /// No-op when the tint is the "authored" sentinel, when the instance carries no projector,
        /// or when the material has none of the three colour properties — a future decal shader with
        /// different inputs then draws its authored colour rather than silently drawing nothing.
        /// </summary>
        internal static void ApplyDecalTint(GameObject instance, Color tint)
        {
            if (instance == null || !IsTinted(tint))
                return;

            DecalProjector projector = instance.GetComponent<DecalProjector>();
            if (projector == null)
                projector = instance.GetComponentInChildren<DecalProjector>(true);
            if (projector == null)
                return;

            Material tinted = Resolve(projector.material, tint);
            if (tinted != null)
                projector.material = tinted;
        }

        /// <summary>
        /// The tinted instance of <paramref name="source"/>, created once and reused.
        ///
        /// Returns the source unchanged when there is nothing to do, so a caller never has to
        /// branch. The authored ALPHA of each property is preserved and only the hue is replaced:
        /// the shipped material writes alpha 0 into <c>_MainColor</c> and <c>_SecondaryColor</c> and
        /// 1 into <c>_SpecularColor</c>, and those are the shader's own conventions to keep.
        /// </summary>
        private static Material Resolve(Material source, Color tint)
        {
            if (source == null || !IsTinted(tint))
                return source;

            long key = Key(source, tint);
            // Unity's overloaded != catches a material destroyed out from under the dictionary
            // (an UnloadUnusedAssets sweep), so a stale entry rebuilds instead of returning a
            // reference that draws nothing.
            if (Instances.TryGetValue(key, out Material cached) && cached != null)
                return cached;

            var instanced = new Material(source)
            {
                name = source.name + "_Y4NGZTint",
                // Not owned by any scene object and never saved. Without this the material is a
                // candidate for an UnloadUnusedAssets sweep between rounds, and the decals already
                // placed with it go black.
                hideFlags = HideFlags.HideAndDontSave,
            };

            SetHue(instanced, MainColorProperty, tint);
            SetHue(instanced, SecondaryColorProperty, new Color(
                BloodFXTintRule.DecalSecondaryChannel(tint.r),
                BloodFXTintRule.DecalSecondaryChannel(tint.g),
                BloodFXTintRule.DecalSecondaryChannel(tint.b)));
            SetHue(instanced, SpecularColorProperty, new Color(
                BloodFXTintRule.DecalSpecularChannel(tint.r),
                BloodFXTintRule.DecalSpecularChannel(tint.g),
                BloodFXTintRule.DecalSpecularChannel(tint.b)));

            Instances[key] = instanced;
            BloodFXBloodShine.TrackCopy(source, instanced);
            BloodFXBootstrap.Trace(
                $"tint material created source='{source.name}' "
                + $"tint=({tint.r:0.##},{tint.g:0.##},{tint.b:0.##}) cached={Instances.Count}.");
            return instanced;
        }

        /// <summary>Replace a colour property's RGB, keeping whatever alpha the asset authored.</summary>
        private static void SetHue(Material material, string property, Color hue)
        {
            if (!material.HasProperty(property))
                return;

            float authoredAlpha = material.GetColor(property).a;
            material.SetColor(property, new Color(hue.r, hue.g, hue.b, authoredAlpha));
        }

        /// <summary>
        /// (source material, tint) packed into one long. The tint is quantised to 8 bits per channel
        /// because the key exists to collapse the handful of species colours onto a handful of
        /// materials — a float-exact key would mint a new material for a rounding difference.
        /// </summary>
        private static long Key(Material source, Color tint)
        {
            int rgb = (Quantise(tint.r) << 16) | (Quantise(tint.g) << 8) | Quantise(tint.b);
            return ((long)(uint)source.GetInstanceID() << 32) | (uint)rgb;
        }

        private static int Quantise(float channel)
        {
            return Mathf.Clamp(Mathf.RoundToInt(channel * 255f), 0, 255);
        }
    }
}
