using System.Globalization;
using System.Runtime.InteropServices;
using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>効果に共通の処理: 描き直し・ピクセルの読み書き・余白付きの処理・乱数など。</summary>
public static partial class Effects
{
    internal static SKImageInfo Info(int w, int h) => new(Math.Max(1, w), Math.Max(1, h), SKColorType.Bgra8888, SKAlphaType.Premul);

    /// <summary>余白を足した新しい画像に描き直す。draw には元画像を置く位置 (左上) が渡される。</summary>
    internal static Sprite Redraw(Sprite s, EffectArgs a, int padL, int padT, int padR, int padB, Action<SKCanvas, float, float> draw)
    {
        // 極端なサイズでメモリを使い切らないようにする
        int w = Math.Min(s.Width + padL + padR, 16384), h = Math.Min(s.Height + padT + padB, 16384);
        if (a.Context.Gpu == null)
        {
            // CPU 描画: 横帯に分けて複数スレッドで描く
            var parallel = a.Context.Own(PixelOps.DrawParallel(w, h, c => draw(c, padL, padT)));
            return new Sprite(parallel, s.Cx + padL, s.Cy + padT);
        }
        using var surface = a.Context.CreateSurface(w, h);
        if (surface == null) return s;
        surface.Canvas.Clear(SKColors.Transparent);
        draw(surface.Canvas, padL, padT);
        var img = a.Context.Own(surface.Snapshot());
        return new Sprite(img, s.Cx + padL, s.Cy + padT);
    }

    internal static Sprite WithPaint(Sprite s, EffectArgs a, SKPaint paint, int pad = 0) =>
        Redraw(s, a, pad, pad, pad, pad, (c, x, y) => c.DrawImage(s.Image, x, y, paint));

    /// <summary>
    /// CPU 描画のとき: 画像を複製して、ピクセルを直接書き換える (PixelOps は複数スレッドで動く)。
    /// GPU 描画中や形式が合わないときは null を返すので、呼び出し側は Skia の描画で処理する。
    /// </summary>
    /// <param name="alsoOnGpu">GPU 描画中でも、画像を読み戻してこの処理を使う (CPU と同じ絵にしたい効果用)。</param>
    internal static Sprite? WithPixels(Sprite s, EffectArgs a, Action<IntPtr, int, int, int> op, bool alsoOnGpu = false)
    {
        if (a.Context.Gpu != null && !alsoOnGpu) return null;
        if (CopyPixels(s) is not { } copy) return null;
        op(copy.Buffer, s.Width, s.Height, copy.RowBytes);
        var img = a.Context.Own(PixelPool.ToImage(copy.Buffer, Info(s.Width, s.Height), copy.RowBytes));
        return new Sprite(img, s.Cx, s.Cy);
    }

    /// <summary>
    /// 効果が GPU の絵を CPU に読み戻した回数 (計測・テスト用)。読み戻しは GPU が描き終えるのを待つので遅い。
    /// SkSL で GPU のまま処理する効果 (設計書 22.54) では増えない。
    /// </summary>
    public static long GpuReadbacks => Interlocked.Read(ref _gpuReadbacks);
    private static long _gpuReadbacks;

    /// <summary>GPU の絵 (テクスチャ) を読み戻すなら数える。</summary>
    internal static void CountReadback(SKImage image)
    {
        if (image.IsTextureBacked) Interlocked.Increment(ref _gpuReadbacks);
    }

    /// <summary>画像の中身を、使い回しのバッファ (BGRA) に写す。失敗したら null。</summary>
    internal static (IntPtr Buffer, int RowBytes)? CopyPixels(Sprite s)
    {
        CountReadback(s.Image);
        var info = Info(s.Width, s.Height);
        int rowBytes = info.Width * 4;
        long bytes = (long)rowBytes * info.Height;
        var buffer = PixelPool.Rent(bytes);
        if (s.Image.ReadPixels(info, buffer, rowBytes, 0, 0)) return (buffer, rowBytes);
        PixelPool.Return(buffer, bytes);
        return null;
    }

    /// <summary>
    /// 周りに余白 (padX, padY) を付けて写したバッファと、同じ大きさの作業用バッファを op に渡す。
    /// op は結果が入っている方のバッファを返す。絵を読めなければ null。
    /// </summary>
    internal static unsafe Sprite? Resample(Sprite s, EffectArgs a, int padX, int padY, Func<IntPtr, IntPtr, int, int, int, IntPtr> op)
    {
        padX = Math.Max(0, padX); padY = Math.Max(0, padY);
        int w = s.Width + padX * 2, h = s.Height + padY * 2;
        if (w > 16384 || h > 16384) { padX = padY = 0; w = s.Width; h = s.Height; }
        int rowBytes = w * 4;
        long bytes = (long)rowBytes * h;
        var src = PixelPool.Rent(bytes);
        var tmp = PixelPool.Rent(bytes);
        if (padX > 0 || padY > 0) NativeMemory.Clear((void*)src, (nuint)bytes);
        CountReadback(s.Image);
        if (!s.Image.ReadPixels(Info(s.Width, s.Height), src + padY * rowBytes + padX * 4, rowBytes, 0, 0))
        {
            PixelPool.Return(src, bytes); PixelPool.Return(tmp, bytes);
            return null;
        }
        IntPtr result;
        try { result = op(src, tmp, w, h, rowBytes); }
        catch { PixelPool.Return(src, bytes); PixelPool.Return(tmp, bytes); throw; }
        PixelPool.Return(result == src ? tmp : src, bytes);
        var img = a.Context.Own(PixelPool.ToImage(result, Info(w, h), rowBytes));
        return new Sprite(img, s.Cx + padX, s.Cy + padY);
    }

    /// <summary>
    /// プレビュー (CPU 描画) で、大きくぼかすときは縦横半分の絵で計算して、元の大きさに戻す。計算するピクセルが 1/4 になる。
    /// 大きくぼかした絵は細部が残らないので、見た目はほとんど変わらない。出力では使わない (null を返す)。
    /// run には半分の絵と、大きさの倍率 (0.5) が渡される。
    /// </summary>
    private static Sprite? AtHalfForPreview(Sprite s, EffectArgs a, bool large, Func<Sprite, float, Sprite?> run)
    {
        if (!a.IsDraft || a.Context.Gpu != null || !large || s.Width < 64 || s.Height < 64) return null;
        using var small = PixelOps.Halve(s.Image, s.Width, s.Height);
        if (run(new Sprite(small, s.Cx / 2, s.Cy / 2), 0.5f) is not { } r) return null;
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Low, BlendMode = SKBlendMode.Src };
        var up = a.Context.Own(PixelOps.DrawParallel(r.Width * 2, r.Height * 2, c => { c.Scale(2); c.DrawImage(r.Image, 0, 0, paint); }));
        return new Sprite(up, r.Cx * 2, r.Cy * 2);
    }

    /// <summary>オブジェクトの先頭 (イン) と末尾 (アウト) からの進み具合 (0〜1)。1 なら効果はかかっていない。</summary>
    private static double InOutProgress(EffectArgs a)
    {
        var p = a.Context.Project;
        double t = p.FrameToSeconds(a.Context.Frame - a.Object.Start);
        double rest = p.FrameToSeconds(a.Object.End + 1 - a.Context.Frame);
        double fin = a.Track("in"), fout = a.Track("out");
        double progress = 1;
        if (fin > 0) progress = Math.Min(progress, t / fin);
        if (fout > 0) progress = Math.Min(progress, rest / fout);
        return Math.Clamp(progress, 0, 1);
    }

    /// <summary>オブジェクトごとに決まる乱数の種 (同じオブジェクトなら、いつ描いても同じ)。</summary>
    internal static uint StableSeed(TimelineObject? o)
    {
        uint h = 2166136261;
        if (o?.Id is { } id) foreach (char c in id) h = (h ^ c) * 16777619;
        return h;
    }

    /// <summary>絵を w × h に引き伸ばした新しい絵 (GPU 描画中は GPU 上で描く)。</summary>
    internal static SKImage Resized(Sprite s, EffectArgs a, int w, int h)
    {
        using var paint = new SKPaint { FilterQuality = SKFilterQuality.Medium };
        if (a.Context.Gpu == null) return a.Context.Own(PixelOps.DrawParallel(w, h, c => c.DrawImage(s.Image, SKRect.Create(w, h), paint)));
        using var surface = a.Context.CreateSurface(w, h);
        if (surface == null) return s.Image;
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.DrawImage(s.Image, SKRect.Create(w, h), paint);
        return a.Context.Own(surface.Snapshot());
    }

    /// <summary>0〜1 の乱数 (i 番目・種 seed・用途 salt)。</summary>
    internal static float Rand01(uint i, uint seed, uint salt) => PixelFx.Hash(i, salt, seed) / (float)uint.MaxValue;

    /// <summary>ピクセルを書き換える効果の共通部分 (CPU / GPU どちらでも同じ処理)。</summary>
    private abstract class PixelEffectBase : IVideoEffect, IPixelEffect
    {
        public abstract string Id { get; }
        public virtual EffectFlags Flags => EffectFlags.Deterministic;
        /// <summary>何もしないなら null を返す。</summary>
        protected abstract Action<IntPtr, int, int, int>? Op(EffectArgs a);
        public void Process(PixelBuffer b, EffectArgs a) => Op(a)?.Invoke(b.Pointer, b.Width, b.Height, b.RowBytes);

        /// <summary>
        /// GPU 描画のとき、SkSL で GPU のまま処理した絵を返す (読み戻さない。設計書 22.54)。
        /// GPU で処理しない効果・使えないときは null (読み戻して Op で処理する)。何もしない設定なら s を返すこと。
        /// </summary>
        protected virtual Sprite? OnGpu(Sprite s, EffectArgs a) => null;

        public Sprite Apply(Sprite s, EffectArgs a)
        {
            if (a.Context.Gpu != null && !GpuShadersDisabled && OnGpu(s, a) is { } onGpu) return onGpu;
            return Op(a) is { } op ? WithPixels(s, a, op, alsoOnGpu: true) ?? s : s;
        }
    }

    private static float Luma(float r, float g, float b) => 0.2126f * r + 0.7152f * g + 0.0722f * b;

    /// <summary>src を読みながら dst に書く処理を、余白なしで行う (CPU / GPU どちらでも同じ処理)。</summary>
    private static Sprite Remap(Sprite s, EffectArgs a, Func<IntPtr, IntPtr, int, int, int, IntPtr> op, int pad = 0) =>
        Resample(s, a, pad, pad, op) ?? s;

    /// <summary>なめらかな値の乱数 (格子の乱数を補間したもの、0〜1)。</summary>
    private static float ValueNoise(float x, float y, uint seed)
    {
        float fx = MathF.Floor(x), fy = MathF.Floor(y);
        int ix = (int)fx, iy = (int)fy;
        float tx = x - fx, ty = y - fy;
        tx = tx * tx * (3 - 2 * tx); ty = ty * ty * (3 - 2 * ty);
        float N(int i, int j) => PixelFx.Hash((uint)i, (uint)j, seed) / (float)uint.MaxValue;
        float a = N(ix, iy), b = N(ix + 1, iy), c = N(ix, iy + 1), d = N(ix + 1, iy + 1);
        return a + (b - a) * tx + (c - a + (d - c - b + a) * tx) * ty;
    }
}
