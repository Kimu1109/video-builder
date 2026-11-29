using SkiaSharp;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「変形」の効果の、GPU 描画のときの SkSL の処理。</summary>
public static partial class Effects
{
    private static readonly Sksl RasterShader = new(SampleSksl + """
        uniform float amp;
        uniform float k;        // 2π / 波長
        uniform float phase;
        uniform float vertical;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            if (vertical > 0) return out8(sample8r(float2(q.x, q.y - amp * sin(q.x * k + phase))));
            return out8(sample8r(float2(q.x - amp * sin(q.y * k + phase), q.y)));
        }
        """);

    /// <summary>ラスター (PixelFx.Raster と同じ)。</summary>
    internal static Sprite? RasterSprite(Sprite s, EffectArgs a, int padX, int padY, float amp, float wavelength, float phase, bool vertical, bool clamp) =>
        MultiPassOnGpu(s, a, padX, padY, RasterShader, Tile(clamp), Tile(clamp), 1, (u, _, _, _) =>
        {
            u["amp"] = amp; u["k"] = 2 * MathF.PI / MathF.Max(1, wavelength); u["phase"] = phase; u["vertical"] = vertical ? 1f : 0f;
        })
        ?? Resample(s, a, padX, padY, (src, tmp, w, h, rb) => { PixelFx.Raster(src, tmp, w, h, rb, amp, wavelength, phase, vertical, clamp); return tmp; });

    private static readonly Sksl RippleShader = new(SampleSksl + """
        uniform float2 center;
        uniform float amp;
        uniform float k;
        uniform float phase;
        uniform float decay;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float2 d = q - center;
            float r = length(d);
            if (r < 1e-3) return out8(fetch(q));
            float m = amp * sin(r * k - phase);
            if (decay > 0) m *= exp(-r / decay);
            return out8(sample8r(center + d * ((r + m) / r)));
        }
        """);

    /// <summary>波紋 (PixelFx.Ripple と同じ)。</summary>
    internal static Sprite? RippleSprite(Sprite s, EffectArgs a, int padX, int padY, float cx, float cy, float amp, float wavelength, float phase, float decay, bool clamp) =>
        MultiPassOnGpu(s, a, padX, padY, RippleShader, Tile(clamp), Tile(clamp), 1, (u, _, _, _) =>
        {
            u["center"] = new[] { cx, cy }; u["amp"] = amp; u["k"] = 2 * MathF.PI / MathF.Max(1, wavelength); u["phase"] = phase; u["decay"] = decay;
        })
        ?? Resample(s, a, padX, padY, (src, tmp, w, h, rb) => { PixelFx.Ripple(src, tmp, w, h, rb, cx, cy, amp, wavelength, phase, decay, clamp); return tmp; });

    private static readonly Sksl KaleidoShader = new(SampleSksl + """
        uniform float2 center;
        uniform float seg;
        uniform float rot;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float2 d = q - center;
            float r = length(d);
            float t = atan(d.y, d.x) - rot;
            float n = floor(t / seg);
            float an = t - n * seg;
            if (mod(n, 2) == 1) an = seg - an;   // 1 つおきに折り返す
            an += rot;
            return out8(sample8r(center + r * float2(cos(an), sin(an))));
        }
        """);

    /// <summary>万華鏡 (PixelFx.Kaleidoscope と同じ)。</summary>
    internal static Sprite? KaleidoSprite(Sprite s, EffectArgs a, int padX, int padY, float cx, float cy, int segments, float rotation, bool clamp)
    {
        segments = Math.Clamp(segments, 1, 360);
        return MultiPassOnGpu(s, a, padX, padY, KaleidoShader, Tile(clamp), Tile(clamp), 1, (u, _, _, _) =>
            {
                u["center"] = new[] { cx, cy }; u["seg"] = 2 * MathF.PI / segments; u["rot"] = rotation * MathF.PI / 180f;
            })
            ?? Resample(s, a, padX, padY, (src, tmp, w, h, rb) => { PixelFx.Kaleidoscope(src, tmp, w, h, rb, cx, cy, segments, rotation, clamp); return tmp; });
    }

    private static readonly Sksl DisplaceShader = new(SampleSksl + """
        uniform float mode;      // 0 = ずらす, 1 = 拡大, 2 = 回転
        uniform float rectShape;
        uniform float2 center;
        uniform float2 radius;
        uniform float feather;
        uniform float2 param;    // (p1, p2)
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float2 d = q - center, n = d / radius;
            float dist = rectShape > 0 ? max(abs(n.x), abs(n.y)) : length(n);
            float t = clamp((1 - dist) / feather, 0, 1);
            if (t <= 0) return out8(fetch(q));
            t = t * t * (3 - 2 * t);
            float2 src;
            if (mode == 0) src = q - param * t;
            else if (mode == 1) src = center + d / max(0.01, 1 + param.x / 100 * t);
            else {
                float an = -param.x * 3.14159265358979 / 180 * t, cs = cos(an), sn = sin(an);
                src = center + float2(d.x * cs - d.y * sn, d.x * sn + d.y * cs);
            }
            return out8(sample8r(src));
        }
        """);

    /// <summary>ずらし (PixelFx.Displace と同じ)。</summary>
    internal static Sprite? DisplaceSprite(Sprite s, EffectArgs a, int padX, int padY, int mode, bool rect, float cx, float cy, float rx, float ry, float feather, float p1, float p2, bool clamp)
    {
        float frx = MathF.Max(0.5f, rx), fry = MathF.Max(0.5f, ry), ff = Math.Clamp(feather, 0.001f, 1);
        return MultiPassOnGpu(s, a, padX, padY, DisplaceShader, Tile(clamp), Tile(clamp), 1, (u, _, _, _) =>
            {
                u["mode"] = (float)mode; u["rectShape"] = rect ? 1f : 0f; u["center"] = new[] { cx, cy };
                u["radius"] = new[] { frx, fry }; u["feather"] = ff; u["param"] = new[] { p1, p2 };
            })
            ?? Resample(s, a, padX, padY, (src, tmp, w, h, rb) => { PixelFx.Displace(src, tmp, w, h, rb, mode, rect, cx, cy, rx, ry, feather, p1, p2, clamp); return tmp; });
    }

    private static readonly Sksl PolarShader = new(SampleSksl + """
        uniform float2 size;
        uniform float radius;
        uniform float hole;
        uniform float rot;      // 回転 (1 = 1 周)
        uniform float swirl;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float2 c = (size - 1) / 2;
            float2 d = q - c;
            float r = length(d);
            // 円の縁と穴の縁は 1 ピクセルでなめらかにする
            float cover = clamp(radius - r + 0.5, 0, 1) * clamp(r - hole + 0.5, 0, 1);
            if (cover <= 0) return half4(0);
            float rr = clamp((r - hole) / (radius - hole), 0, 1);
            float u = atan(d.x, -d.y) / (2 * 3.14159265358979) + rot + swirl * rr;   // 0 = 真上、時計回り
            // 横は繰り返し、縦は端 (子のタイル)。PixelFx.SampleWrapX と同じく、縦は絵の中に収める
            float4 v = sample8r(float2(u * size.x - 0.5, clamp((1 - rr) * (size.y - 1), 0, size.y - 1)));
            if (cover >= 1) return out8(v);
            return out8(lerp8(float4(0), v, floor(cover * 256)));
        }
        """);

    /// <summary>極座標変換 (PixelFx.Polar と同じ)。</summary>
    internal static Sprite? PolarSprite(Sprite s, EffectArgs a, float radius, float hole, float rotation, float swirl)
    {
        float r = MathF.Max(1, radius), hl = Math.Clamp(hole, 0, r - 1);
        return MultiPassOnGpu(s, a, 0, 0, PolarShader, SKShaderTileMode.Repeat, SKShaderTileMode.Clamp, 1, (u, _, w, h) =>
            {
                u["size"] = new[] { (float)w, h }; u["radius"] = r; u["hole"] = hl; u["rot"] = rotation / 360f; u["swirl"] = swirl;
            })
            ?? Resample(s, a, 0, 0, (src, tmp, w, h, rb) => { PixelFx.Polar(src, tmp, w, h, rb, radius, hole, rotation, swirl); return tmp; });
    }

    // ---------------- 半径方向のゆがみ・ミラータイル・マップでずらす ----------------

    private static readonly Sksl RadialWarpShader = new(SampleSksl + """
        uniform float2 center;
        uniform float radius;
        uniform float mode;     // 0 = 渦巻き (ねじるだけ), 1 = 膨張・収縮 (d^power), 2 = 魚眼 (d (1 - k + k d²))
        uniform float param;    // 渦巻きの角度・膨張の power・魚眼の k
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float2 o = q - center;
            float r = length(o);
            if (r >= radius || r < 1e-4) return out8(fetch(q));
            float d = r / radius;
            float sd = mode == 1 ? pow(d, param) : mode == 2 ? d * (1 - param + param * d * d) : d;
            float2 so = o * (sd / d);
            if (mode == 0) {
                float an = param * (1 - d) * (1 - d), cs = cos(an), sn = sin(an);
                so = float2(so.x * cs - so.y * sn, so.x * sn + so.y * cs);
            }
            return out8(sample8r(center + so));
        }
        """);

    /// <summary>半径方向のゆがみ (EffectsFilters.RadialWarp と同じ。絵の外は透明)。GPU 描画でない・使えないときは null。</summary>
    internal static Sprite? RadialWarpOnGpu(Sprite s, EffectArgs a, float cx, float cy, float radius, int mode, float param) =>
        MultiPassOnGpu(s, a, 0, 0, RadialWarpShader, SKShaderTileMode.Decal, SKShaderTileMode.Decal, 1, (u, _, _, _) =>
        {
            u["center"] = new[] { cx, cy }; u["radius"] = radius; u["mode"] = (float)mode; u["param"] = param;
        });

    private static readonly Sksl MirrorTileShader = new(SampleSksl + """
        uniform float2 count;
        uniform float mirror;
        uniform float2 size;
        half4 main(float2 p) {
            float2 uv = p / size * count;
            float2 t = floor(uv);
            float2 f = uv - t;
            if (mirror > 0) {
                if (mod(t.x, 2) == 1) f.x = 1 - f.x;
                if (mod(t.y, 2) == 1) f.y = 1 - f.y;
            }
            return out8(sample8r(f * size - 0.5));
        }
        """);

    /// <summary>ミラータイル (EffectsFilters.MirrorTile と同じ。絵の外は端のピクセル)。</summary>
    internal static Sprite? MirrorTileOnGpu(Sprite s, EffectArgs a, int nx, int ny, bool mirror) =>
        MultiPassOnGpu(s, a, 0, 0, MirrorTileShader, SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, 1, (u, _, w, h) =>
        {
            u["count"] = new float[] { nx, ny }; u["mirror"] = mirror ? 1f : 0f; u["size"] = new float[] { w, h };
        });

    private static readonly Sksl DisplaceMapShader = new(SampleSksl + """
        uniform shader map;
        uniform float2 amount;   // (mx, my)
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float4 m = floor(float4(map.eval(p)) * 255 + 0.5);
            if (m.a == 0) return out8(fetch(q));
            // 乗算済みを戻して、128 からの差をずれにする (地図が半透明なら、そのぶん弱める)
            float r = min(255, m.r * 255 / m.a), g = min(255, m.g * 255 / m.a);
            float k = m.a / 255;
            return out8(sample8r(float2(q.x - (r - 128) / 128 * amount.x * k, q.y - (g - 128) / 128 * amount.y * k)));
        }
        """);

    /// <summary>マップの絵の色でずらす (PixelFx.DisplaceByMap と同じ)。map は絵と同じ大きさ。</summary>
    internal static Sprite? DisplaceByMapOnGpu(Sprite s, EffectArgs a, SKImage map, float mx, float my, bool clamp)
    {
        using var mapShader = map.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        return MultiPassOnGpu(s, a, 0, 0, DisplaceMapShader, Tile(clamp), Tile(clamp), 1, (u, _, _, _) => u["amount"] = new[] { mx, my },
            kids => kids["map"] = mapShader);
    }

    // ---------------- 球体 ----------------

    private static readonly Sksl SphereShader = new(SampleSksl + """
        uniform float2 src;      // 元の絵の大きさ
        uniform float size;      // 描く先 (正方形) の一辺
        uniform float3 m0;       // 画面の向き → 球の向きの回転 (行)
        uniform float3 m1;
        uniform float3 m2;
        uniform float shade;
        half4 main(float2 p) {
            float2 q = p - 0.5;
            float R = size / 2, c = (size - 1) / 2;
            float nx = (q.x - c) / R, ny = (q.y - c) / R;
            float d2 = nx * nx + ny * ny;
            float edge = clamp((1 - sqrt(d2)) * R + 0.5, 0, 1);
            if (edge <= 0) return half4(0);
            float nz = sqrt(max(0, 1 - d2));   // 手前向き
            float px = m0.x * nx + m0.y * ny + m0.z * nz;
            float py = m1.x * nx + m1.y * ny + m1.z * nz;
            float pz = m2.x * nx + m2.y * ny + m2.z * nz;
            float u = atan(px, pz) / (2 * 3.14159265) + 0.5;
            float v = asin(clamp(py, -1, 1)) / 3.14159265 + 0.5;
            // PixelFx.SampleWrapX と同じ (横は回り込み、縦は端)
            float x = u * src.x - 0.5, y = clamp(v * (src.y - 1), 0, src.y - 1);
            x -= floor(x / src.x) * src.x;
            float fx = floor(x), fy = floor(y);
            float x0 = fx >= src.x ? 0 : fx;
            float x1 = x0 + 1 >= src.x ? 0 : x0 + 1, y1 = min(src.y - 1, fy + 1);
            float tx = floor((x - fx) * 256 + 0.5), ty = floor((y - fy) * 256 + 0.5);
            float4 col = lerp8(lerp8(fetch(float2(x0, fy)), fetch(float2(x1, fy)), tx), lerp8(fetch(float2(x0, y1)), fetch(float2(x1, y1)), tx), ty);
            float light = 1 - shade * (1 - nz);
            // 色だけを暗くする (乗算済みなので、色をアルファ以下に保ったまま)
            if (light < 1) col.rgb = lerp8(float4(0), col, floor(clamp(light, 0, 1) * 256)).rgb;
            float a = floor(edge * 256);
            return out8(a >= 256 ? col : lerp8(float4(0), col, a));
        }
        """);

    /// <summary>球体 (PixelFx.Sphere と同じ)。結果は一辺 d の正方形。m は 3x3 の回転 (行優先)。GPU 描画でない・使えないときは null。</summary>
    internal static Sprite? SphereOnGpu(Sprite s, EffectArgs a, int d, float[] m, float shade)
    {
        if (a.Context.Gpu == null || GpuShadersDisabled || SphereShader.Effect is not { } effect) return null;
        using var image = s.Image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp);
        var img = RunOnGpu(a, d, d, effect, u =>
        {
            u["src"] = new float[] { s.Width, s.Height }; u["size"] = (float)d;
            u["m0"] = new[] { m[0], m[1], m[2] }; u["m1"] = new[] { m[3], m[4], m[5] }; u["m2"] = new[] { m[6], m[7], m[8] }; u["shade"] = shade;
        }, kids => kids["image"] = image);
        return img == null ? null : new Sprite(a.Context.Own(img), d / 2f, d / 2f);
    }
}
