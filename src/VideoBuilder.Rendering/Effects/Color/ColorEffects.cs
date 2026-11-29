using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「色」の効果: 色調補正・単色化・反転・レベル補正・ポスタリゼーション・拡張色調補正・色相変換。</summary>
public static partial class Effects
{
    private static void RegisterColor()
    {
        Register(new ColorCorrect());
        Register(new Mono());
        Register(new Flip());
        Register(new ChromaticAberration());
        Register(new Noise());
        Register(new Vignette());
        Register(new GradientOverlay());
        Register(new Levels());
        Register(new Posterize());
        Register(new ExtColor());
        Register(new HueConvert());
        Register(new Lut());
        Register(new Curves());
        Register(new WhiteBalance());
        Register(new ShadowHighlight());
        Register(new GradientMap());
        Register(new Look());
        Register(new OverlapInvertMarker());
    }

    private sealed class ColorCorrect : IVideoEffect, IColorMatrixEffect
    {
        public string Id => "filter.color";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            float brightness = (a.Track("brightness") - 100) / 100f;   // 加算
            float contrast = a.Track("contrast") / 100f;
            float gain = a.Track("luminance") / 100f;                  // 乗算
            float sat = a.Track("saturation") / 100f;
            float hue = a.Track("hue");
            var m = Identity();
            float off = 0.5f * (1 - contrast) + brightness;
            m = Concat(new float[] { contrast, 0, 0, 0, off, 0, contrast, 0, 0, off, 0, 0, contrast, 0, off, 0, 0, 0, 1, 0 }, m);
            m = Concat(new float[] { gain, 0, 0, 0, 0, 0, gain, 0, 0, 0, 0, 0, gain, 0, 0, 0, 0, 0, 1, 0 }, m);
            if (Math.Abs(sat - 1) > 1e-4) m = Concat(Saturation(sat), m);
            if (Math.Abs(hue) > 1e-4) m = Concat(HueRotate(hue), m);
            return ApplyMatrix(s, a, m);
        }

        public float[]? GetMatrix(EffectArgs a)
        {
            float brightness = (a.Track("brightness") - 100) / 100f, contrast = a.Track("contrast") / 100f;
            float gain = a.Track("luminance") / 100f, sat = a.Track("saturation") / 100f, hue = a.Track("hue");
            var m = Identity();
            float off = 0.5f * (1 - contrast) + brightness;
            m = Concat(new float[] { contrast, 0, 0, 0, off, 0, contrast, 0, 0, off, 0, 0, contrast, 0, off, 0, 0, 0, 1, 0 }, m);
            m = Concat(new float[] { gain, 0, 0, 0, 0, 0, gain, 0, 0, 0, 0, 0, gain, 0, 0, 0, 0, 0, 1, 0 }, m);
            if (Math.Abs(sat - 1) > 1e-4) m = Concat(Saturation(sat), m);
            if (Math.Abs(hue) > 1e-4) m = Concat(HueRotate(hue), m);
            return m;
        }
    }

    private sealed class Mono : IVideoEffect, IColorMatrixEffect
    {
        public string Id => "filter.mono";
        public float[]? GetMatrix(EffectArgs a)
        {
            float t = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            var c = a.Color("color");
            float cr = c.Red / 255f, cg = c.Green / 255f, cb = c.Blue / 255f;
            const float lr = 0.2126f, lg = 0.7152f, lb = 0.0722f;
            float[] target = a.Check("keep")
                ? new float[] { lr * cr, lg * cr, lb * cr, 0, 0, lr * cg, lg * cg, lb * cg, 0, 0, lr * cb, lg * cb, lb * cb, 0, 0, 0, 0, 0, 1, 0 }
                : new float[] { 0, 0, 0, 0, cr, 0, 0, 0, 0, cg, 0, 0, 0, 0, cb, 0, 0, 0, 1, 0 };
            var id = Identity();
            var m = new float[20];
            for (int i = 0; i < 20; i++) m[i] = id[i] + (target[i] - id[i]) * t;
            return m;
        }

        public Sprite Apply(Sprite s, EffectArgs a) => ApplyMatrix(s, a, GetMatrix(a)!);
    }

    private sealed class Flip : IVideoEffect
    {
        public string Id => "filter.flip";
        public Sprite Apply(Sprite s, EffectArgs a)
        {
            bool v = a.Check("vertical"), h = a.Check("horizontal"), luma = a.Check("luma");
            if (!v && !h && !luma) return s;
            using var cf = luma ? SKColorFilter.CreateColorMatrix(new float[] { -1, 0, 0, 0, 1, 0, -1, 0, 0, 1, 0, 0, -1, 0, 1, 0, 0, 0, 1, 0 }) : null;
            using var paint = new SKPaint { ColorFilter = cf };
            var r = Redraw(s, a, 0, 0, 0, 0, (c, x, y) =>
            {
                c.Scale(h ? -1 : 1, v ? -1 : 1, s.Width / 2f, s.Height / 2f);
                c.DrawImage(s.Image, x, y, paint);
            });
            return new Sprite(r.Image, h ? s.Width - s.Cx : s.Cx, v ? s.Height - s.Cy : s.Cy);
        }
    }

    /// <summary>レベル補正: 入力の黒・白とガンマ、出力の黒・白で明るさの分布を整える。</summary>
    private sealed class Levels : IVideoEffect, IPixelEffect
    {
        public string Id => "filter.levels";
        private static byte[] Lut(EffectArgs a) =>
            PixelFx.LevelsLut(a.Track("inBlack"), a.Track("inWhite"), a.Track("gamma"), a.Track("outBlack"), a.Track("outWhite"));

        public void Process(PixelBuffer b, EffectArgs a) => PixelFx.ApplyLut(b.Pointer, b.Width, b.Height, b.RowBytes, Lut(a));

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            var lut = Lut(a);
            bool identity = true;
            for (int i = 0; i < 256 && identity; i++) identity = lut[i] == i;
            if (identity) return s;
            return ApplyLut(s, a, lut);
        }
    }

    /// <summary>ポスタリゼーション: 色の段階を減らして、イラストやポスターのような絵にする。</summary>
    private sealed class Posterize : IVideoEffect, IPixelEffect
    {
        public string Id => "filter.posterize";
        private static int Steps(EffectArgs a) => Math.Clamp((int)MathF.Round(a.Track("levels")), 2, 256);

        public void Process(PixelBuffer b, EffectArgs a) => PixelFx.ApplyLut(b.Pointer, b.Width, b.Height, b.RowBytes, PixelFx.PosterizeLut(Steps(a)));

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            int n = Steps(a);
            if (n >= 256) return s;
            var lut = PixelFx.PosterizeLut(n);
            return ApplyLut(s, a, lut);
        }
    }

    /// <summary>拡張色設定: 赤・緑・青をそれぞれ足す / 引く (−255〜255)。色の変換なので、ほかの色の変換とまとめて処理される。</summary>
    private sealed class ExtColor : IVideoEffect, IColorMatrixEffect
    {
        public string Id => "filter.extcolor";
        public float[]? GetMatrix(EffectArgs a)
        {
            float r = a.Track("r") / 255f, g = a.Track("g") / 255f, b = a.Track("b") / 255f;
            if (r == 0 && g == 0 && b == 0) return null;
            return new float[] { 1, 0, 0, 0, r, 0, 1, 0, 0, g, 0, 0, 1, 0, b, 0, 0, 0, 1, 0 };
        }
        public Sprite Apply(Sprite s, EffectArgs a) => GetMatrix(a) is { } m ? ApplyMatrix(s, a, m) : s;
    }

    /// <summary>特定色域変換: 指定の色に近い色相だけを、別の色相に変える (彩度・明るさも変えられる)。</summary>
    private sealed class HueConvert : PixelEffectBase
    {
        public override string Id => "filter.hueconvert";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            a.Color("from").ToHsv(out float fromHue, out _, out _);
            a.Color("to").ToHsv(out float toHue, out _, out _);
            float shift = toHue - fromHue + a.Track("hue");
            float range = a.Track("range"), edge = a.Track("edge");
            float sat = a.Track("saturation") / 100f, val = a.Track("value") / 100f;
            if (MathF.Abs(shift % 360) < 1e-3f && sat == 1 && val == 1) return null;
            return (px, w, h, rb) => PixelFx.HueConvert(px, w, h, rb, fromHue, range, edge, shift, sat, val);
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            a.Color("from").ToHsv(out float fromHue, out _, out _);
            a.Color("to").ToHsv(out float toHue, out _, out _);
            float shift = toHue - fromHue + a.Track("hue");
            float sat = a.Track("saturation") / 100f, val = a.Track("value") / 100f;
            if (MathF.Abs(shift % 360) < 1e-3f && sat == 1 && val == 1) return s;
            return ApplyGpuShader(s, a, HueConvertShader, u =>
            {
                u["keyHue"] = fromHue; u["range"] = a.Track("range"); u["edge"] = MathF.Max(0.001f, a.Track("edge"));
                u["shift"] = shift; u["satScale"] = sat; u["valScale"] = val;
            });
        }
    }
}
