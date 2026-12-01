using VideoBuilder.Rendering;

namespace VideoBuilder.Tests;

/// <summary>CPU 描画の画素の計算 (PixelOps) の、割り算を使わない書き方が、元の割り算と同じ結果になることを確かめる。</summary>
public class PixelOpsTests
{
    /// <summary>
    /// 乗算済みアルファを戻すときの割り算 (n / a) を、逆数の表の掛け算とシフトに置き換えた。
    /// 使うところの n は c * 255 + a / 2 (c は 0〜255) までなので、0〜65535 のすべての n と、1〜255 のすべての a で確かめる。
    /// </summary>
    [Fact]
    public void Dividing_by_alpha_with_reciprocals_matches_integer_division_for_every_input()
    {
        for (int a = 1; a <= 255; a++)
            for (int n = 0; n <= 65535; n++)
            {
                int expected = n / a;
                int actual = PixelOps.DivideByAlpha(n, a);
                if (actual != expected) Assert.Fail($"{n} / {a}: {actual} (正しくは {expected})");
            }
    }

    /// <summary>
    /// 乗算済みの BGRA の画像 (幅 w、1 行は w*4 + 余白 8 バイト)。不透明が続く所・半透明・透明が混ざる。
    /// 半透明の画素は、色の成分がアルファ以下 (乗算済みとして正しい値) になるようにする。
    /// </summary>
    private static byte[] Image(int w, int h, int seed, out int rowBytes)
    {
        rowBytes = w * 4 + 8;
        var rng = new Random(seed);
        var data = new byte[rowBytes * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * rowBytes + x * 4;
                // 横に 8 画素ずつ、不透明 (多め)・半透明・透明を変える
                int kind = (x / 8 + y) % 7;
                int a = kind < 4 ? 255 : kind == 4 ? 0 : rng.Next(1, 255);
                for (int c = 0; c < 3; c++) data[i + c] = (byte)(a == 0 ? 0 : rng.Next(0, a + 1));
                data[i + 3] = (byte)a;
            }
        return data;
    }

    public static TheoryData<float[]> Matrices => new()
    {
        // 色相の回転・彩度 (混ざる)、セピア (1 を超える係数)、反転 (負の係数と平行移動)、大きな係数 (はみ出す)
        new[] { 0.6f, 0.3f, 0.1f, 0, 0.02f, 0.2f, 0.7f, 0.1f, 0, -0.01f, 0.1f, 0.2f, 0.7f, 0, 0.03f, 0, 0, 0, 1, 0 },
        new[] { 0.393f, 0.769f, 0.189f, 0, 0, 0.349f, 0.686f, 0.168f, 0, 0, 0.272f, 0.534f, 0.131f, 0, 0, 0, 0, 0, 1, 0 },
        new[] { -1f, 0, 0, 0, 1, 0, -1, 0, 0, 1, 0, 0, -1, 0, 1, 0, 0, 0, 1, 0 },
        new[] { 3.5f, -2.2f, 0.4f, 0.3f, -0.2f, -1.7f, 4.1f, 0.9f, -0.1f, 0.5f, 2.0f, 2.0f, -3.0f, 0.2f, 0.1f, 0, 0, 0, 1, 0 },
    };

    /// <summary>
    /// カラーマトリクスを SIMD (4 画素ずつ。ARM64 の NEON・x64 の SSE) で計算しても、1 画素ずつの計算と同じ値になる。
    /// 行の幅が 4 で割り切れないとき (残り)、4 画素の組に半透明・透明が混ざるとき (1 画素ずつに戻る) も。
    /// </summary>
    [Theory]
    [MemberData(nameof(Matrices))]
    public unsafe void Color_matrix_with_simd_matches_one_pixel_at_a_time(float[] m)
    {
        foreach (int w in new[] { 1, 3, 4, 37, 64 })
        {
            var a = Image(w, 23, w, out int rowBytes);
            var b = (byte[])a.Clone();
            fixed (byte* pa = a, pb = b)
            {
                PixelOps.ColorMatrix((IntPtr)pa, w, 23, rowBytes, m, simd: false);
                PixelOps.ColorMatrix((IntPtr)pb, w, 23, rowBytes, m, simd: true);
            }
            Assert.Equal(a, b);
        }
    }

    [Theory]
    [InlineData(0.5f)]
    [InlineData(1.7f)]
    [InlineData(6f)]
    [InlineData(-0.8f)]
    public unsafe void Unsharp_mask_with_simd_matches_one_pixel_at_a_time(float amount)
    {
        foreach (int w in new[] { 1, 3, 4, 37, 64 })
        {
            var a = Image(w, 23, w, out int rowBytes);
            var blurred = Image(w, 23, w + 100, out _);
            var b = (byte[])a.Clone();
            fixed (byte* pa = a, pb = b, pq = blurred)
            {
                PixelFx.Unsharp((IntPtr)pa, rowBytes, (IntPtr)pq, rowBytes, w, 23, amount, simd: false);
                PixelFx.Unsharp((IntPtr)pb, rowBytes, (IntPtr)pq, rowBytes, w, 23, amount, simd: true);
            }
            Assert.Equal(a, b);
        }
    }

    /// <summary>速さの目安 (1080p、不透明)。記録 (BENCH) で、SIMD と 1 画素ずつを比べる。結果は確かめない。Release のビルドで測ること。</summary>
    [Fact]
    public unsafe void Simd_pixel_ops_speed()
    {
        const int w = 1920, h = 1080;
        var image = new byte[w * h * 4];
        new Random(1).NextBytes(image);
        for (int i = 3; i < image.Length; i += 4) image[i] = 255;
        var blurred = (byte[])image.Clone();
        Array.Reverse(blurred);
        for (int i = 3; i < blurred.Length; i += 4) blurred[i] = 255;
        float[] m = { 0.6f, 0.3f, 0.1f, 0, 0.02f, 0.2f, 0.7f, 0.1f, 0, -0.01f, 0.1f, 0.2f, 0.7f, 0, 0.03f, 0, 0, 0, 1, 0 };
        double Time(Action run)
        {
            run();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 5; i++) run();
            return sw.Elapsed.TotalMilliseconds / 5;
        }
        fixed (byte* p = image, q = blurred)
        {
            IntPtr pp = (IntPtr)p, qq = (IntPtr)q;
            double ms0 = Time(() => PixelOps.ColorMatrix(pp, w, h, w * 4, m, simd: false));
            double ms1 = Time(() => PixelOps.ColorMatrix(pp, w, h, w * 4, m, simd: true));
            double us0 = Time(() => PixelFx.Unsharp(pp, w * 4, qq, w * 4, w, h, 0.6f, simd: false));
            double us1 = Time(() => PixelFx.Unsharp(pp, w * 4, qq, w * 4, w, h, 0.6f, simd: true));
#if DEBUG
            const string build = "Debug (最適化なし。SIMD の速さの参考にならない)";
#else
            const string build = "Release";
#endif
            Console.WriteLine($"BENCH simd-pixel-ops {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture} {build} cores={Environment.ProcessorCount} " +
                $"colormatrix scalar={ms0:0.00}ms simd={ms1:0.00}ms ({ms0 / ms1:0.0}x) unsharp scalar={us0:0.00}ms simd={us1:0.00}ms ({us0 / us1:0.0}x)");
        }
    }

    [Fact]
    public void Bands_are_finer_than_the_cores_but_never_thinner_than_eight_rows_or_more_than_the_rows()
    {
        Assert.Equal(64, PixelOps.BandCount(1080, 8));    // 1080p・8 コア: コア数の 8 倍
        Assert.Equal(135, PixelOps.BandCount(1080, 24));  // 24 コア: 8 行ずつ (1080 / 8)
        Assert.Equal(24, PixelOps.BandCount(100, 24));    // 行が少なくても、コアの数だけは分ける
        Assert.Equal(3, PixelOps.BandCount(3, 8));        // 行の数より多くはしない
        Assert.Equal(1, PixelOps.BandCount(1, 8));
    }

    [Fact]
    public void Unpremultiply_matches_the_rounded_division_for_every_color_and_alpha()
    {
        for (int a = 1; a <= 255; a++)
            for (int c = 0; c <= 255; c++)
                Assert.Equal((c * 255 + a / 2) / a, PixelOps.Unpremultiply(c, a));
    }
}
