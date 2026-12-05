namespace Y4NGZCompany.Experience.BloodFX
{
    /// <summary>
    /// What a pooled particle instance does with its renderers' property block on a play (#1439).
    /// </summary>
    internal enum BloodFXRendererTintStep
    {
        /// <summary>Write nothing: the authored path never touches a renderer that was never tinted.</summary>
        Leave,

        /// <summary>Write the tinted colours into the renderer's property block.</summary>
        Apply,

        /// <summary>Remove a block an earlier tinted play left, so the shared material draws again.</summary>
        Clear,
    }

    /// <summary>
    /// The Unity-free half of the blood tint rule (#120, #1439), so a console suite can run the real
    /// decisions: whether a tint asks for anything, which colour an authored particle colour becomes
    /// under a tint, and what a pooled instance does with its renderers' property block.
    /// <see cref="BloodFXTint"/> wraps these around Unity's Color and renderer types; keep this file
    /// free of UnityEngine so the regression project can link it.
    /// </summary>
    internal static class BloodFXTintRule
    {
        /// <summary>
        /// Whether a tint asks for anything at all. Alpha is the sentinel: a tint of alpha 0 (or
        /// less, or NaN) means "draw the asset exactly as authored", it is not a transparent blood.
        /// </summary>
        internal static bool IsTinted(float tintAlpha)
        {
            return tintAlpha > 0f;
        }

        /// <summary>
        /// An authored blood colour moved under <paramref name="tr"/>/<paramref name="tg"/>/<paramref name="tb"/>.
        ///
        /// <b>The tint is what pure red (1,0,0) becomes, and every authored colour is moved the same
        /// way.</b> The particle material does not carry one red but a dark main, a darker secondary
        /// and their lerp across the texture mask, so replacing them with the tint would flatten the
        /// shading the asset was authored with. In HSV the tint's hue is added to the authored hue and
        /// its saturation and value multiply the authored ones: a pure red tint (hue 0, saturation 1,
        /// value 1) gives back the authored colour up to float round-off, which is what makes this a
        /// generalisation of the authored look rather than a second opinion about it. The shipped red
        /// path never comes through here anyway: red callers pass the alpha sentinel and draw the
        /// material untouched.
        ///
        /// Tint channels are sanitised (NaN reads as 0, the rest clamp to [0,1]) so a bad consumer
        /// colour gives black or a clamped hue rather than a NaN material colour. Hue, saturation and
        /// value use Unity's <c>Color.RGBToHSV</c>/<c>HSVToRGB</c> convention, all in [0,1].
        /// </summary>
        internal static void TintAuthoredColor(
            float ar, float ag, float ab, float tr, float tg, float tb, out float r, out float g, out float b)
        {
            RgbToHsv(ar, ag, ab, out float authoredHue, out float authoredSaturation, out float authoredValue);
            RgbToHsv(
                SanitiseChannel(tr), SanitiseChannel(tg), SanitiseChannel(tb),
                out float tintHue, out float tintSaturation, out float tintValue);

            float hue = authoredHue + tintHue;
            hue -= (float)System.Math.Floor(hue);
            HsvToRgb(hue, authoredSaturation * tintSaturation, authoredValue * tintValue, out r, out g, out b);
        }

        /// <summary>
        /// The renderer step for one play of a pooled instance. A tint always writes. An untinted
        /// play clears only when an earlier tinted play left a block behind: the pool is round robin
        /// and shared across species, so without the clear one insect hit would draw that instance
        /// green for every human who bleeds through it afterwards. With no block set the authored
        /// path writes nothing, so a renderer that was never tinted draws exactly as shipped.
        /// </summary>
        internal static BloodFXRendererTintStep RendererStep(bool tinted, bool blockSet)
        {
            if (tinted)
                return BloodFXRendererTintStep.Apply;

            return blockSet ? BloodFXRendererTintStep.Clear : BloodFXRendererTintStep.Leave;
        }

        /// <summary>
        /// How a tinted decal's two derived colours follow its main one, the tint itself (#120).
        /// These are not taste: they are read off the shipped red decal material and inverted:
        /// <c>_MainColor</c> (1,0,0), <c>_SecondaryColor</c> (0.509,0,0) = main x 0.51,
        /// <c>_SpecularColor</c> (1,0.7,0.7) = Lerp(main, white, 0.7). Feeding pure red back through
        /// both reproduces the authored values, which makes this a generalisation of the authored
        /// look rather than a second opinion about it.
        /// </summary>
        internal const float DecalSecondaryFactor = 0.51f;
        internal const float DecalSpecularWhiteMix = 0.7f;

        /// <summary>One channel of a tinted decal's <c>_SecondaryColor</c>.</summary>
        internal static float DecalSecondaryChannel(float tint)
        {
            return tint * DecalSecondaryFactor;
        }

        /// <summary>One channel of a tinted decal's <c>_SpecularColor</c>: the tint lerped toward white.</summary>
        internal static float DecalSpecularChannel(float tint)
        {
            return tint + (1f - tint) * DecalSpecularWhiteMix;
        }

        private static float SanitiseChannel(float channel)
        {
            if (float.IsNaN(channel) || channel < 0f)
                return 0f;

            return channel > 1f ? 1f : channel;
        }

        /// <summary>Unity's <c>Color.RGBToHSV</c>: the dominant channel picks the hue sextant.</summary>
        private static void RgbToHsv(float r, float g, float b, out float h, out float s, out float v)
        {
            float offset;
            float first;
            float second;
            if (b > g && b > r)
            {
                offset = 4f;
                v = b;
                first = r;
                second = g;
            }
            else if (g > r)
            {
                offset = 2f;
                v = g;
                first = b;
                second = r;
            }
            else
            {
                offset = 0f;
                v = r;
                first = g;
                second = b;
            }

            if (v == 0f)
            {
                h = 0f;
                s = 0f;
                return;
            }

            float min = first < second ? first : second;
            float delta = v - min;
            if (delta != 0f)
            {
                s = delta / v;
                h = offset + (first - second) / delta;
            }
            else
            {
                s = 0f;
                h = offset + (first - second);
            }

            h /= 6f;
            if (h < 0f)
                h += 1f;
        }

        /// <summary>Unity's <c>Color.HSVToRGB</c> with HDR on, so an authored value above 1 survives.</summary>
        private static void HsvToRgb(float h, float s, float v, out float r, out float g, out float b)
        {
            if (s == 0f || v == 0f)
            {
                r = v;
                g = v;
                b = v;
                return;
            }

            float scaled = h * 6f;
            int sextant = (int)System.Math.Floor(scaled);
            float fraction = scaled - sextant;
            float p = v * (1f - s);
            float q = v * (1f - s * fraction);
            float t = v * (1f - s * (1f - fraction));
            switch (sextant)
            {
                case 1:
                    r = q;
                    g = v;
                    b = p;
                    break;
                case 2:
                    r = p;
                    g = v;
                    b = t;
                    break;
                case 3:
                    r = p;
                    g = q;
                    b = v;
                    break;
                case 4:
                    r = t;
                    g = p;
                    b = v;
                    break;
                case 5:
                case -1:
                    r = v;
                    g = p;
                    b = q;
                    break;
                default:
                    // 0, and 6 for a hue that rounded up to 1.
                    r = v;
                    g = t;
                    b = p;
                    break;
            }
        }
    }
}
