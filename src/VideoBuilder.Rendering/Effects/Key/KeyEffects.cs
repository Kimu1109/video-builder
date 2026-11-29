using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>「キー (透過)」の効果: クロマキー・カラーキー・ルミナンスキー。</summary>
public static partial class Effects
{
    private static void RegisterKey()
    {
        Register(new ChromaKey());
        Register(new ColorKey());
        Register(new LumaKey());
    }

    private sealed class ChromaKey : IVideoEffect, IPixelEffect
    {
        public string Id => "filter.chromakey";

        public void Process(PixelBuffer b, EffectArgs a)
        {
            var key = a.Color("color");
            key.ToHsv(out float kh, out float ks, out _);
            float hueRange = a.Track("hue") / 256f * 180f, satRange = a.Track("saturation") / 256f * 100f, edge = Math.Max(0.001f, a.Track("edge") / 100f);
            if (a.IsDraft) PixelOps.ChromaKeyFast(b.Pointer, b.Width, b.Height, b.RowBytes, kh, ks, hueRange, satRange, edge);
            else PixelOps.ChromaKey(b.Pointer, b.Width, b.Height, b.RowBytes, kh, ks, hueRange, satRange, edge);
        }

        // GPU 描画では SkSL のシェーダーで処理する (SkiaSharp 3。設計書 22.54)。CPU 描画・SkSL を使えないときは C# の処理
        public unsafe Sprite Apply(Sprite s, EffectArgs a)
        {
            var key = a.Color("color");
            key.ToHsv(out float kh, out float ks, out _);
            float hueRange = a.Track("hue") / 256f * 180f;     // 度
            float satRange = a.Track("saturation") / 256f * 100f;
            float edge = Math.Max(0.001f, a.Track("edge") / 100f);
            if (ChromaKeyOnGpu(s, a, kh, ks, hueRange, satRange, edge) is { } onGpu) return onGpu;

            if (CopyPixels(s) is not { } copy) return s;
            if (a.Context.Draft) PixelOps.ChromaKeyFast(copy.Buffer, s.Width, s.Height, copy.RowBytes, kh, ks, hueRange, satRange, edge);
            else PixelOps.ChromaKey(copy.Buffer, s.Width, s.Height, copy.RowBytes, kh, ks, hueRange, satRange, edge);
            var img = a.Context.Own(PixelPool.ToImage(copy.Buffer, Info(s.Width, s.Height), copy.RowBytes));
            return new Sprite(img, s.Cx, s.Cy);
        }
    }

    /// <summary>カラーキー: 指定の色に近い所 (明るさの差と色の差がそれぞれ範囲内) を透明にする。</summary>
    private sealed class ColorKey : PixelEffectBase
    {
        public override string Id => "filter.colorkey";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            var c = a.Color("color");
            float luma = a.Track("luma"), chroma = a.Track("chroma"), edge = Math.Max(0.001f, a.Track("edge") / 100f);
            return (px, w, h, rb) => PixelFx.ColorKey(px, w, h, rb, c.Red, c.Green, c.Blue, luma, chroma, edge);
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a)
        {
            var c = a.Color("color");
            return ApplyGpuShader(s, a, ColorKeyShader, u =>
            {
                u["key"] = new float[] { c.Red, c.Green, c.Blue };
                u["lumaRange"] = a.Track("luma"); u["chromaRange"] = a.Track("chroma"); u["edge"] = Math.Max(0.001f, a.Track("edge") / 100f);
            });
        }
    }

    /// <summary>ルミナンスキー: 暗い所 (または明るい所) を透明にする。</summary>
    private sealed class LumaKey : PixelEffectBase
    {
        public override string Id => "filter.lumakey";
        protected override Action<IntPtr, int, int, int>? Op(EffectArgs a)
        {
            float level = a.Track("level"), soft = a.Track("soft");
            bool bright = a.Effect.GetInt("type") == 1;
            return (px, w, h, rb) => PixelFx.LumaKey(px, w, h, rb, level, soft, bright);
        }

        protected override Sprite? OnGpu(Sprite s, EffectArgs a) =>
            ApplyGpuShader(s, a, LumaKeyShader, u =>
            {
                u["level"] = a.Track("level"); u["soft"] = MathF.Max(0.5f, a.Track("soft")); u["bright"] = a.Effect.GetInt("type") == 1 ? 1f : 0f;
            });
    }
}
