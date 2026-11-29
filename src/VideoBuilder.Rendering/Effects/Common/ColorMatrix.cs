using SkiaSharp;
using VideoBuilder.Core;
using VideoBuilder.Plugins;

namespace VideoBuilder.Rendering;

/// <summary>色の行列 (5×4) と、チャンネルごとの変換表 (LUT) をかける処理。</summary>
public static partial class Effects
{
    /// <summary>カラーマトリクスをかける。CPU 描画では PixelOps、GPU 描画では Skia のカラーフィルタを使う。</summary>
    internal static Sprite ApplyMatrix(Sprite s, EffectArgs a, float[] m)
    {
        if (PixelOps.CanApply(m) && WithPixels(s, a, (px, w, h, rb) => PixelOps.ColorMatrix(px, w, h, rb, m)) is { } fast) return fast;
        using var cf = SKColorFilter.CreateColorMatrix(m);
        using var paint = new SKPaint { ColorFilter = cf };
        return WithPaint(s, a, paint);
    }

    /// <summary>
    /// RGB に同じ変換表 (256 個) をかける (アルファはそのまま)。CPU 描画では PixelFx.ApplyLut、
    /// GPU 描画では Skia の表のカラーフィルタ (アルファを外してから表を引き、掛け戻す。ApplyLut と同じ考え方) を使い、
    /// 読み戻さずに GPU のまま処理する。
    /// </summary>
    internal static Sprite ApplyLut(Sprite s, EffectArgs a, byte[] lut)
    {
        if (WithPixels(s, a, (px, w, h, rb) => PixelFx.ApplyLut(px, w, h, rb, lut)) is { } fast) return fast;
        using var cf = SKColorFilter.CreateTable(IdentityTable, lut, lut, lut);
        using var paint = new SKPaint { ColorFilter = cf };
        return WithPaint(s, a, paint);
    }

    private static readonly byte[] IdentityTable = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();

    // 4x5 のカラーマトリクス (平行移動は 0..1)
    internal static float[] Identity() => new float[] { 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0 };

    /// <summary>a を適用したあとに b を適用する行列。</summary>
    internal static float[] Concat(float[] b, float[] a)
    {
        var r = new float[20];
        for (int row = 0; row < 4; row++)
        {
            for (int col = 0; col < 5; col++)
            {
                float v = 0;
                for (int k = 0; k < 4; k++) v += b[row * 5 + k] * a[k * 5 + col];
                if (col == 4) v += b[row * 5 + 4];
                r[row * 5 + col] = v;
            }
        }
        return r;
    }

    internal static float[] Saturation(float s)
    {
        const float lr = 0.2126f, lg = 0.7152f, lb = 0.0722f;
        return new float[]
        {
            lr * (1 - s) + s, lg * (1 - s), lb * (1 - s), 0, 0,
            lr * (1 - s), lg * (1 - s) + s, lb * (1 - s), 0, 0,
            lr * (1 - s), lg * (1 - s), lb * (1 - s) + s, 0, 0,
            0, 0, 0, 1, 0,
        };
    }

    internal static float[] HueRotate(float degrees)
    {
        float rad = degrees * MathF.PI / 180f, c = MathF.Cos(rad), s = MathF.Sin(rad);
        const float lr = 0.213f, lg = 0.715f, lb = 0.072f;
        return new float[]
        {
            lr + c * (1 - lr) + s * -lr, lg + c * -lg + s * -lg, lb + c * -lb + s * (1 - lb), 0, 0,
            lr + c * -lr + s * 0.143f, lg + c * (1 - lg) + s * 0.140f, lb + c * -lb + s * -0.283f, 0, 0,
            lr + c * -lr + s * -(1 - lr), lg + c * -lg + s * lg, lb + c * (1 - lb) + s * lb, 0, 0,
            0, 0, 0, 1, 0,
        };
    }
}
