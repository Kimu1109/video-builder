using System.Globalization;
using SkiaSharp;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>「色」の効果のうち色の作り込み: LUT・トーンカーブ・色温度・シャドウ / ハイライト・グラデーションマップ・カラープリセット。</summary>
public static partial class Effects
{
    /// <summary>1 ピクセルの色 (乗算を戻した 0〜1) を変える関数。</summary>
    private delegate void ColorFn(ref float r, ref float g, ref float b);

    /// <summary>色を変える (乗算済みアルファを戻してから f を呼び、strength (0〜1) の割合で元の色と混ぜる)。</summary>
    private static unsafe void MapColors(IntPtr pixels, int w, int h, int rowBytes, float strength, ColorFn f)
    {
        if (strength <= 0) return;
        PixelOps.ForBands(w, h, (y0, y1) =>
        {
            for (int y = y0; y < y1; y++)
            {
                byte* p = (byte*)pixels + (long)y * rowBytes;
                for (int x = 0; x < w; x++, p += 4)
                {
                    int a = p[3];
                    if (a == 0) continue;
                    float ia = 1f / a;
                    float b0 = p[0] * ia, g0 = p[1] * ia, r0 = p[2] * ia;
                    float r = r0, g = g0, b = b0;
                    f(ref r, ref g, ref b);
                    if (strength < 1) { r = r0 + (r - r0) * strength; g = g0 + (g - g0) * strength; b = b0 + (b - b0) * strength; }
                    p[0] = (byte)(Math.Clamp(b, 0, 1) * a + 0.5f);
                    p[1] = (byte)(Math.Clamp(g, 0, 1) * a + 0.5f);
                    p[2] = (byte)(Math.Clamp(r, 0, 1) * a + 0.5f);
                }
            }
        });
    }

    private static void Saturate(ref float r, ref float g, ref float b, float k)
    {
        float l = Luma(r, g, b);
        r = l + (r - l) * k; g = l + (g - l) * k; b = l + (b - l) * k;
    }

    private static float Smooth01(float t)
    {
        t = Math.Clamp(t, 0, 1);
        return t * t * (3 - 2 * t);
    }

    internal sealed class CubeLut
    {
        public required int Size;
        public required float[] Data;   // r が最も速く変わる順 (r, g, b)
        public required DateTime Stamp;
    }

    private static readonly Dictionary<string, CubeLut?> Cubes = new();

    /// <summary>.cube 形式の 3D LUT を読む (変わっていなければ前に読んだものを使う)。読めなければ null。</summary>
    internal static CubeLut? LoadCube(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        var stamp = File.GetLastWriteTimeUtc(path);
        lock (Cubes) if (Cubes.TryGetValue(path, out var known) && known != null && known.Stamp == stamp) return known;
        CubeLut? made = null;
        try
        {
            int size = 0;
            float[] min = { 0, 0, 0 }, max = { 1, 1, 1 };
            var data = new List<float>();
            foreach (var raw in File.ReadLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts[0] == "LUT_3D_SIZE") { size = int.Parse(parts[1], CultureInfo.InvariantCulture); continue; }
                if (parts[0] == "DOMAIN_MIN") { for (int i = 0; i < 3; i++) min[i] = float.Parse(parts[i + 1], CultureInfo.InvariantCulture); continue; }
                if (parts[0] == "DOMAIN_MAX") { for (int i = 0; i < 3; i++) max[i] = float.Parse(parts[i + 1], CultureInfo.InvariantCulture); continue; }
                if (char.IsLetter(parts[0][0])) continue;   // TITLE・LUT_1D_SIZE など
                if (parts.Length < 3) continue;
                for (int i = 0; i < 3; i++)
                    data.Add((float.Parse(parts[i], CultureInfo.InvariantCulture) - min[i]) / Math.Max(1e-6f, max[i] - min[i]));
            }
            if (size >= 2 && data.Count >= size * size * size * 3) made = new CubeLut { Size = size, Data = data.ToArray(), Stamp = stamp };
        }
        catch (Exception e) when (e is FormatException or IOException or IndexOutOfRangeException or UnauthorizedAccessException) { }
        lock (Cubes) Cubes[path] = made;
        return made;
    }

    /// <summary>3D LUT を三線形補間で引く。</summary>
    private static void SampleCube(CubeLut lut, ref float r, ref float g, ref float b)
    {
        int n = lut.Size, m = n - 1;
        float fr = Math.Clamp(r, 0, 1) * m, fg = Math.Clamp(g, 0, 1) * m, fb = Math.Clamp(b, 0, 1) * m;
        int r0 = Math.Min((int)fr, m - 1), g0 = Math.Min((int)fg, m - 1), b0 = Math.Min((int)fb, m - 1);
        float tr = fr - r0, tg = fg - g0, tb = fb - b0;
        var d = lut.Data;
        float rr = 0, gg = 0, bb = 0;
        for (int k = 0; k < 8; k++)
        {
            int dr = k & 1, dg = (k >> 1) & 1, db = (k >> 2) & 1;
            float wgt = (dr == 1 ? tr : 1 - tr) * (dg == 1 ? tg : 1 - tg) * (db == 1 ? tb : 1 - tb);
            int i = (((b0 + db) * n + (g0 + dg)) * n + (r0 + dr)) * 3;
            rr += d[i] * wgt; gg += d[i + 1] * wgt; bb += d[i + 2] * wgt;
        }
        r = rr; g = gg; b = bb;
    }

    /// <summary>LUT (.cube): 3D LUT で色を変える (カラーグレーディング)。</summary>
    private sealed class Lut : PixelEffectBase
    {
        public override string Id => "filter.lut";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            var lut = LoadCube(a.Effect.GetString("file"));
            float k = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (lut == null || k <= 0) return null;
            return (px, w, h, rb) => MapColors(px, w, h, rb, k, (ref float r, ref float g, ref float b) => SampleCube(lut, ref r, ref g, ref b));
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            var lut = LoadCube(a.Effect.GetString("file"));
            float k = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (lut == null || k <= 0) return s;
            if (CubeImage(lut) is not { } cube) return null;
            using var cubeShader = cube.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            return MapColorsOnGpu(s, a, CubeShader, k, u => u["n"] = (float)lut.Size, kids => kids["cube"] = cubeShader);
        }
    }

    /// <summary>5 点 (入力 0・64・128・192・255) を通るなめらかな曲線の変換表 (単調な 3 次補間)。</summary>
    internal static byte[] CurveLut(float[] outputs)
    {
        float[] xs = { 0, 64, 128, 192, 255 };
        int n = xs.Length;
        var d = new float[n - 1];
        var m = new float[n];
        for (int i = 0; i < n - 1; i++) d[i] = (outputs[i + 1] - outputs[i]) / (xs[i + 1] - xs[i]);
        m[0] = d[0]; m[n - 1] = d[n - 2];
        for (int i = 1; i < n - 1; i++) m[i] = d[i - 1] * d[i] <= 0 ? 0 : (d[i - 1] + d[i]) / 2;
        // 行き過ぎないように傾きを抑える (Fritsch–Carlson)
        for (int i = 0; i < n - 1; i++)
        {
            if (d[i] == 0) { m[i] = m[i + 1] = 0; continue; }
            float al = m[i] / d[i], be = m[i + 1] / d[i], s2 = al * al + be * be;
            if (s2 > 9) { float t = 3 / MathF.Sqrt(s2); m[i] = t * al * d[i]; m[i + 1] = t * be * d[i]; }
        }
        var lut = new byte[256];
        for (int v = 0; v < 256; v++)
        {
            int i = Math.Min(n - 2, v / 64);
            if (v >= 192) i = 3;
            float hgt = xs[i + 1] - xs[i], t = (v - xs[i]) / hgt, t2 = t * t, t3 = t2 * t;
            float y = (2 * t3 - 3 * t2 + 1) * outputs[i] + (t3 - 2 * t2 + t) * hgt * m[i] + (-2 * t3 + 3 * t2) * outputs[i + 1] + (t3 - t2) * hgt * m[i + 1];
            lut[v] = (byte)Math.Clamp((int)MathF.Round(y), 0, 255);
        }
        return lut;
    }

    /// <summary>トーンカーブ: 5 点の出力の明るさから曲線を作り、RGB (または 1 つの色) にかける。</summary>
    private sealed class Curves : PixelEffectBase
    {
        public override string Id => "filter.curves";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float[] outs = { a.Track("p0"), a.Track("p1"), a.Track("p2"), a.Track("p3"), a.Track("p4") };
            if (outs[0] == 0 && outs[1] == 64 && outs[2] == 128 && outs[3] == 192 && outs[4] == 255) return null;
            var lut = CurveLut(outs);
            int channel = a.Effect.GetInt("channel");
            if (channel == 0) return (px, w, h, rb) => PixelFx.ApplyLut(px, w, h, rb, lut);
            var f = new float[256];
            for (int i = 0; i < 256; i++) f[i] = lut[i] / 255f;
            float Map(float v) => f[Math.Clamp((int)(v * 255 + 0.5f), 0, 255)];
            return (px, w, h, rb) => MapColors(px, w, h, rb, 1, (ref float r, ref float g, ref float b) =>
            {
                if (channel == 1) r = Map(r); else if (channel == 2) g = Map(g); else b = Map(b);
            });
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float[] outs = { a.Track("p0"), a.Track("p1"), a.Track("p2"), a.Track("p3"), a.Track("p4") };
            if (outs[0] == 0 && outs[1] == 64 && outs[2] == 128 && outs[3] == 192 && outs[4] == 255) return s;
            var lut = CurveLut(outs);
            int channel = a.Effect.GetInt("channel");
            // 全部の色: 表のカラーフィルタ (レベル補正と同じ。GPU のまま)
            if (channel == 0) return ApplyLut(s, a, lut);
            var px = new byte[256 * 4];
            for (int i = 0; i < 256; i++) { px[i * 4] = lut[i]; px[i * 4 + 3] = 255; }
            using var table = SKImage.FromPixelCopy(new SKImageInfo(256, 1, SKColorType.Rgba8888, SKAlphaType.Unpremul), px);
            if (table == null) return null;
            using var tableShader = table.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
            return MapColorsOnGpu(s, a, CurveChannelShader, 1, u => u["channel"] = (float)channel, kids => kids["table"] = tableShader);
        }
    }

    /// <summary>色温度・色かぶり: 青 ↔ 黄、緑 ↔ 赤紫の向きに色を寄せる (色の変換なので、ほかの色の変換とまとめて処理される)。</summary>
    private sealed class WhiteBalance : IVideoEffect, IColorMatrixEffect
    {
        public string Id => "filter.whitebalance";
        public float[]? GetMatrix(EffectArgs a)
        {
            float t = Math.Clamp(a.Track("temperature") / 100f, -1, 1), m = Math.Clamp(a.Track("tint") / 100f, -1, 1);
            if (t == 0 && m == 0) return null;
            float r = 1 + 0.22f * t + 0.08f * m, g = 1 + 0.04f * t - 0.16f * m, b = 1 - 0.22f * t + 0.08f * m;
            return new float[] { r, 0, 0, 0, 0, 0, g, 0, 0, 0, 0, 0, b, 0, 0, 0, 0, 0, 1, 0 };
        }
        public Sprite Apply(Sprite s, EffectArgs a) => GetMatrix(a) is { } m ? ApplyMatrix(s, a, m) : s;
    }

    /// <summary>シャドウ・ハイライト: 暗い所だけを明るく、明るい所だけを暗くする (中間の明るさはほぼそのまま)。</summary>
    private sealed class ShadowHighlight : PixelEffectBase
    {
        public override string Id => "filter.shadowhighlight";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float sh = Math.Clamp(a.Track("shadows") / 100f, -1, 1), hi = Math.Clamp(a.Track("highlights") / 100f, -1, 1);
            if (sh == 0 && hi == 0) return null;
            return (px, w, h, rb) => MapColors(px, w, h, rb, 1, (ref float r, ref float g, ref float b) =>
            {
                float l = Luma(r, g, b);
                float ws = (1 - l) * (1 - l) * 0.7f, wh = l * l * 0.6f;
                r += sh * ws * (1 - r) - hi * wh * r;
                g += sh * ws * (1 - g) - hi * wh * g;
                b += sh * ws * (1 - b) - hi * wh * b;
            });
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float sh = Math.Clamp(a.Track("shadows") / 100f, -1, 1), hi = Math.Clamp(a.Track("highlights") / 100f, -1, 1);
            if (sh == 0 && hi == 0) return s;
            return MapColorsOnGpu(s, a, ShadowHighlightShader, 1, u => { u["sh"] = sh; u["hi"] = hi; });
        }
    }

    /// <summary>グラデーションマップ: 明るさに合わせて、暗い所・中間・明るい所の色に置き換える (2 色ならデュオトーン、3 色ならトライトーン)。</summary>
    private sealed class GradientMap : PixelEffectBase
    {
        public override string Id => "filter.gradmap";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float k = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (k <= 0) return null;
            var dark = a.Color("dark"); var mid = a.Color("mid"); var light = a.Color("light");
            bool useMid = a.Check("useMid");
            return (px, w, h, rb) => MapColors(px, w, h, rb, k, (ref float r, ref float g, ref float b) =>
            {
                float l = Luma(r, g, b);
                SKColor c0 = dark, c1 = light;
                float t = l;
                if (useMid) { if (l < 0.5f) { c1 = mid; t = l * 2; } else { c0 = mid; t = l * 2 - 1; } }
                r = (c0.Red + (c1.Red - c0.Red) * t) / 255f;
                g = (c0.Green + (c1.Green - c0.Green) * t) / 255f;
                b = (c0.Blue + (c1.Blue - c0.Blue) * t) / 255f;
            });
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float k = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (k <= 0) return s;
            var dark = a.Color("dark"); var mid = a.Color("mid"); var light = a.Color("light");
            return MapColorsOnGpu(s, a, GradientMapShader, k, u =>
            {
                u["dark"] = new float[] { dark.Red, dark.Green, dark.Blue }; u["mid"] = new float[] { mid.Red, mid.Green, mid.Blue };
                u["light"] = new float[] { light.Red, light.Green, light.Blue }; u["useMid"] = a.Check("useMid") ? 1f : 0f;
            });
        }
    }

    /// <summary>カラープリセット: よく使う色の雰囲気をまとめたもの (EffectRegistry.LookPresets)。</summary>
    private sealed class Look : PixelEffectBase
    {
        public override string Id => "filter.look";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float k = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (k <= 0) return null;
            ColorFn f = a.Effect.GetInt("preset") switch
            {
                0 => (ref float r, ref float g, ref float b) =>   // セピア
                {
                    float l = Luma(r, g, b);
                    r = l * 1.07f + 0.05f; g = l * 0.88f + 0.02f; b = l * 0.66f;
                },
                1 => (ref float r, ref float g, ref float b) =>   // ティール & オレンジ: 暗い所を青緑、明るい所を橙に
                {
                    float t = Smooth01(Luma(r, g, b));
                    r += (-0.08f + 0.2f * t); g += (0.02f + 0.0f * t); b += (0.1f - 0.24f * t);
                    Saturate(ref r, ref g, ref b, 1.1f);
                },
                2 => (ref float r, ref float g, ref float b) =>   // 褪色: 黒を持ち上げ、彩度を下げ、少し暖かく
                {
                    Saturate(ref r, ref g, ref b, 0.7f);
                    r = 0.08f + r * 0.86f + 0.02f; g = 0.08f + g * 0.84f; b = 0.07f + b * 0.8f;
                },
                3 => (ref float r, ref float g, ref float b) => { r *= 0.9f; g *= 0.98f; b = b * 1.06f + 0.03f; },   // クール
                4 => (ref float r, ref float g, ref float b) => { r = r * 1.06f + 0.03f; g *= 1.0f; b *= 0.88f; },    // ウォーム
                5 => (ref float r, ref float g, ref float b) =>   // 白黒 (高コントラスト)
                {
                    float l = Smooth01((Luma(r, g, b) - 0.5f) * 1.5f + 0.5f);
                    r = g = b = l;
                },
                6 => (ref float r, ref float g, ref float b) =>   // ビビッド
                {
                    Saturate(ref r, ref g, ref b, 1.45f);
                    r = (r - 0.5f) * 1.1f + 0.5f; g = (g - 0.5f) * 1.1f + 0.5f; b = (b - 0.5f) * 1.1f + 0.5f;
                },
                7 => (ref float r, ref float g, ref float b) =>   // ブリーチバイパス: 彩度を落としてコントラストを上げる
                {
                    Saturate(ref r, ref g, ref b, 0.45f);
                    r = Smooth01((r - 0.5f) * 1.25f + 0.5f); g = Smooth01((g - 0.5f) * 1.25f + 0.5f); b = Smooth01((b - 0.5f) * 1.25f + 0.5f);
                },
                8 => (ref float r, ref float g, ref float b) =>   // 夕焼け: 明るい所を橙、暗い所を紫に
                {
                    float t = Luma(r, g, b);
                    r = r * 1.1f + 0.06f * t + 0.03f; g = g * 0.92f; b = b * 0.78f + 0.08f * (1 - t);
                },
                _ => (ref float r, ref float g, ref float b) =>   // 月明かり: 彩度を落として青く暗く
                {
                    Saturate(ref r, ref g, ref b, 0.45f);
                    r *= 0.75f; g *= 0.85f; b = b * 1.05f + 0.04f;
                },
            };
            return (px, w, h, rb) => MapColors(px, w, h, rb, k, f);
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            float k = Math.Clamp(a.Track("strength") / 100f, 0, 1);
            if (k <= 0) return s;
            int preset = a.Effect.GetInt("preset");
            // 0〜8 以外 (負の数も) は月明かり (CPU の switch の既定と同じ)
            return MapColorsOnGpu(s, a, LookShader, k, u => u["preset"] = preset is >= 0 and <= 8 ? preset : 9f);
        }
    }
}
