using SkiaSharp;
using VideoBuilder.Media;
using VideoBuilder.Rendering;

namespace VideoBuilder.Tests;

/// <summary>
/// Windows: Direct3D 11 のフレームを GPU 上のまま描画 (ANGLE) と受け渡す仕組み (設計書 22.65)。CI では WARP で確かめる。
/// FFmpeg を使わずに、デコーダ・エンコーダの代わりのテクスチャを直接作って確かめる (CI の windows-gpu には FFmpeg がないため)。
/// </summary>
public unsafe class GpuD3D11FramesTests
{
    private const int W = 64, H = 36;

    /// <summary>NV12 の Y・U・V の模様 (Y は位置で、U・V は列で変わる)。</summary>
    private static (byte[] Y, byte[] UV) Pattern(int w, int h, int seed)
    {
        var y = new byte[w * h];
        var uv = new byte[w * (h / 2)];
        for (int r = 0; r < h; r++)
            for (int x = 0; x < w; x++) y[r * w + x] = (byte)(16 + (x * 3 + r * 5 + seed) % 220);
        for (int r = 0; r < h / 2; r++)
            for (int x = 0; x < w / 2; x++)
            {
                uv[r * w + x * 2] = (byte)(40 + (x * 7 + r + seed) % 180);
                uv[r * w + x * 2 + 1] = (byte)(200 - (x * 5 + r * 3 + seed) % 150);
            }
        return (y, uv);
    }

    /// <summary>GL のテクスチャ (w x h) を RGBA で読み戻す。</summary>
    private static byte[] ReadTexture(GlFunctions gl, uint texture, int w, int h)
    {
        var result = new byte[w * h * 4];
        uint fbo;
        gl.GenFramebuffers(1, &fbo);
        try
        {
            gl.BindFramebuffer(GlFunctions.FRAMEBUFFER, fbo);
            gl.FramebufferTexture2D(GlFunctions.FRAMEBUFFER, GlFunctions.COLOR_ATTACHMENT0, GlFunctions.TEXTURE_2D, texture, 0);
            Assert.Equal(GlFunctions.FRAMEBUFFER_COMPLETE, gl.CheckFramebufferStatus(GlFunctions.FRAMEBUFFER));
            gl.PixelStorei(GlFunctions.PACK_ALIGNMENT, 1);
            gl.PixelStorei(GlFunctions.PACK_ROW_LENGTH, 0);
            fixed (byte* p = result) gl.ReadPixels(0, 0, w, h, GlFunctions.RGBA, GlFunctions.UNSIGNED_BYTE, p);
        }
        finally
        {
            gl.BindFramebuffer(GlFunctions.FRAMEBUFFER, 0);
            gl.DeleteFramebuffers(1, &fbo);
        }
        return result;
    }

    /// <summary>
    /// 読み取りにしか使えないテクスチャ (共有の NV12 の面など。描画先にはできない) を、シェーダで RGBA8 に写してから読み戻す。
    /// </summary>
    private static byte[] SampleTexture(GpuContext gpu, uint texture, int w, int h)
    {
        var gl = gpu.Gl!;
        const string vs = "void main() { vec2 p = vec2(float(gl_VertexID & 1), float(gl_VertexID >> 1)); gl_Position = vec4(p * 2.0 - 1.0, 0.0, 1.0); }";
        const string fs = "precision highp float; uniform sampler2D t; out vec4 color; void main() { color = texelFetch(t, ivec2(gl_FragCoord.xy), 0); }";
        uint program = gl.Program(gl.ShaderVersion + "\n" + vs, gl.ShaderVersion + "\n" + fs, out var error);
        Assert.True(program != 0, error);
        uint output = gl.GenTexture(), vao, fbo;
        gl.GenVertexArrays(1, &vao);
        gl.GenFramebuffers(1, &fbo);
        try
        {
            gl.BindTexture(GlFunctions.TEXTURE_2D, output);
            gl.TexImage2D(GlFunctions.TEXTURE_2D, 0, (int)GlFunctions.RGBA8, w, h, 0, GlFunctions.RGBA, GlFunctions.UNSIGNED_BYTE, null);
            gl.BindFramebuffer(GlFunctions.FRAMEBUFFER, fbo);
            gl.FramebufferTexture2D(GlFunctions.FRAMEBUFFER, GlFunctions.COLOR_ATTACHMENT0, GlFunctions.TEXTURE_2D, output, 0);
            Assert.Equal(GlFunctions.FRAMEBUFFER_COMPLETE, gl.CheckFramebufferStatus(GlFunctions.FRAMEBUFFER));
            gl.Viewport(0, 0, w, h);
            gl.Disable(GlFunctions.BLEND);
            gl.UseProgram(program);
            gl.Uniform1i(gl.Uniform(program, "t"), 0);
            gl.ActiveTexture(GlFunctions.TEXTURE0);
            gl.BindTexture(GlFunctions.TEXTURE_2D, texture);
            gl.BindVertexArray(vao);
            gl.DrawArrays(GlFunctions.TRIANGLE_STRIP, 0, 4);
            gl.BindVertexArray(0);
            gl.BindFramebuffer(GlFunctions.FRAMEBUFFER, 0);
            return ReadTexture(gl, output, w, h);
        }
        finally
        {
            gl.DeleteFramebuffers(1, &fbo);
            gl.DeleteVertexArrays(1, &vao);
            gl.DeleteTexture(output);
            gl.DeleteProgram(program);
            gpu.Context.ResetContext();
        }
    }

    private static GpuContext? OpenGpu()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var gpu = GpuContext.TryCreate(out var error);
        Assert.True(gpu != null || !GpuSelectionTests.GpuRequired, error);
        return gpu;
    }

    [Fact]
    public void Gpu_d3d11_decoded_frames_are_imported_through_a_shared_texture()
    {
        using var gpu = OpenGpu();
        if (gpu == null || !OperatingSystem.IsWindows()) return;
        gpu.MakeCurrent();
        var gl = gpu.Gl!;
        using var import = D3D11FrameImport.Create(gpu, out var error);
        Assert.True(import != null, error);

        // デコーダの代わり: 別の Direct3D 11 のデバイス (同じ GPU) に、2 枚の配列の NV12 (高さは置き場のように 16 の倍数) を作る
        IntPtr adapter = gpu.Adapter != null ? DxgiAdapters.Open(gpu.Adapter.Luid) : IntPtr.Zero;
        IntPtr device;
        try { device = DxgiAdapters.CreateDevice(adapter, out error); }
        finally { DxgiAdapters.Release(adapter); }
        Assert.True(device != IntPtr.Zero, error);
        IntPtr context = D3D11.GetImmediateContext(device), source = IntPtr.Zero;
        try
        {
            const int padded = 48;
            var slices = new[] { Pattern(W, padded, 0), Pattern(W, padded, 11) };
            var data = slices.Select(s => s.Y.Concat(s.UV).ToArray()).ToArray();
            fixed (byte* p0 = data[0], p1 = data[1])
            {
                var initial = stackalloc D3D11.SubresourceData[2];
                initial[0] = new D3D11.SubresourceData { SysMem = p0, SysMemPitch = W };
                initial[1] = new D3D11.SubresourceData { SysMem = p1, SysMemPitch = W };
                var desc = new D3D11.Texture2DDesc
                {
                    Width = W, Height = padded, MipLevels = 1, ArraySize = 2, Format = D3D11.DXGI_FORMAT_NV12, SampleCount = 1,
                    Usage = D3D11.USAGE_DEFAULT, BindFlags = D3D11.BIND_SHADER_RESOURCE,
                };
                int hr = D3D11.CreateTexture2D(device, desc, initial, out source);
                Assert.True(hr >= 0, $"NV12 のテクスチャを作れません (0x{hr:X8})");
            }
            var access = new D3D11DeviceAccess(device, context, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            // 共有のテクスチャ (3 枚) を何周か使っても、鍵の受け渡しが止まらず、毎回そのフレームの中身になる
            for (int round = 0; round < 7; round++)
            {
                int slice = round % 2;
                var slot = import!.Import(access, source, slice, W, H, p010: false, out error);
                Assert.True(slot != null, error);
                try
                {
                    var (y, uv) = slices[slice];
                    var ry = SampleTexture(gpu, slot!.Textures[0], W, H);
                    for (int r = 0; r < H; r++)
                        for (int x = 0; x < W; x++)
                            Assert.True(ry[(r * W + x) * 4] == y[r * W + x], $"Y ({x}, {r}) 周 {round}: {ry[(r * W + x) * 4]} != {y[r * W + x]}");
                    var ruv = SampleTexture(gpu, slot.Textures[1], W / 2, H / 2);
                    for (int r = 0; r < H / 2; r++)
                        for (int x = 0; x < W / 2; x++)
                        {
                            Assert.Equal(uv[r * W + x * 2], ruv[(r * (W / 2) + x) * 4]);
                            Assert.Equal(uv[r * W + x * 2 + 1], ruv[(r * (W / 2) + x) * 4 + 1]);
                        }
                }
                finally { import.Done(slot!); }
            }
        }
        finally
        {
            gpu.MakeCurrent();
            import?.Dispose();
            D3D11.Release(source);
            D3D11.Release(context);
            DxgiAdapters.Release(device);
            gpu.Context.ResetContext();
        }
    }

    [System.Runtime.InteropServices.DllImport("d3d12.dll")]
    private static extern int D3D12CreateDevice(IntPtr adapter, int minimumFeatureLevel, Guid* riid, IntPtr* device);

    /// <summary>Direct3D 11 のデバイスの DXGI のアダプタ (IDXGIDevice::GetAdapter)。使い終えたら Release。</summary>
    private static IntPtr AdapterOf(IntPtr d3d11Device)
    {
        if (D3D11.QueryInterface(d3d11Device, new Guid("54ec77fa-1377-44e6-8c32-88fd5f44c84c"), out var dxgiDevice) < 0) return IntPtr.Zero;
        try
        {
            IntPtr adapter;
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, int>)(*(IntPtr**)dxgiDevice)[7])(dxgiDevice, &adapter);
            return hr < 0 ? IntPtr.Zero : adapter;
        }
        finally { D3D11.Release(dxgiDevice); }
    }

    /// <summary>
    /// 開いた共有の NV12 のテクスチャ (opened。tw x th) に、描画のデバイスで模様 (左上に fw x fh のフレーム、余白は 255) を書き込み、
    /// 写さずに取り込んで RGBA にした絵が、フレームの大きさちょうどの面のテクスチャから作った絵と画素まで同じことを確かめる。
    /// </summary>
    private static void AssertSharedNv12ImportsLikeExactPlanes(GpuContext gpu, D3D11FrameImport import, YuvTextures yuv, IntPtr opened)
    {
        var gl = gpu.Gl!;
        const int fw = 62, fh = 34, tw = 80, th = 48;
        var frame = Pattern(fw, fh, 9);
        var data = new byte[tw * th + tw * (th / 2)];
        Array.Fill(data, (byte)255);
        for (int r = 0; r < fh; r++) Array.Copy(frame.Y, r * fw, data, r * tw, fw);
        for (int r = 0; r < fh / 2; r++) Array.Copy(frame.UV, r * fw, data, tw * th + r * tw, fw);
        var textures = new uint[2];
        var images = new IntPtr[2];
        uint refY = 0, refUv = 0;
        IntPtr pattern = IntPtr.Zero, context = IntPtr.Zero;
        try
        {
            fixed (byte* p = data)
            {
                var initial = new D3D11.SubresourceData { SysMem = p, SysMemPitch = tw };
                var d11 = new D3D11.Texture2DDesc
                {
                    Width = tw, Height = th, MipLevels = 1, ArraySize = 1, Format = D3D11.DXGI_FORMAT_NV12, SampleCount = 1, Usage = D3D11.USAGE_DEFAULT,
                    BindFlags = D3D11.BIND_SHADER_RESOURCE,
                };
                int hr = D3D11.CreateTexture2D(gpu.D3DDevice, d11, &initial, out pattern);
                Assert.True(hr >= 0, $"NV12 のテクスチャを作れません (0x{hr:X8})");
            }
            context = D3D11.GetImmediateContext(gpu.D3DDevice);
            D3D11.CopySubresourceRegion(context, opened, 0, pattern, 0, null);
            D3D11.Flush(context);

            Assert.True(import.ImportDirect(opened, 0, textures, images, out var error), error);
            using var direct = yuv.ConvertNv12PlanesForTest(textures[0], textures[1], fw, fh, 1, (tw, th));
            Assert.NotNull(direct);

            gl.PixelStorei(GlFunctions.UNPACK_ALIGNMENT, 1);
            refY = gl.GenTexture();
            gl.BindTexture(GlFunctions.TEXTURE_2D, refY);
            fixed (byte* p = frame.Y) gl.TexImage2D(GlFunctions.TEXTURE_2D, 0, (int)GlFunctions.R8, fw, fh, 0, GlFunctions.RED, GlFunctions.UNSIGNED_BYTE, p);
            refUv = gl.GenTexture();
            gl.BindTexture(GlFunctions.TEXTURE_2D, refUv);
            fixed (byte* p = frame.UV) gl.TexImage2D(GlFunctions.TEXTURE_2D, 0, (int)GlFunctions.RG8, fw / 2, fh / 2, 0, GlFunctions.RG, GlFunctions.UNSIGNED_BYTE, p);
            foreach (var t in new[] { refY, refUv })
            {
                gl.BindTexture(GlFunctions.TEXTURE_2D, t);
                gl.TexParameteri(GlFunctions.TEXTURE_2D, GlFunctions.TEXTURE_MIN_FILTER, GlFunctions.NEAREST);
                gl.TexParameteri(GlFunctions.TEXTURE_2D, GlFunctions.TEXTURE_MAG_FILTER, GlFunctions.NEAREST);
            }
            gl.BindTexture(GlFunctions.TEXTURE_2D, 0);
            gpu.Context.ResetContext();
            using var expected = yuv.ConvertNv12PlanesForTest(refY, refUv, fw, fh, 1);
            Assert.NotNull(expected);

            using var a = new SKBitmap(new SKImageInfo(fw, fh, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var b = new SKBitmap(new SKImageInfo(fw, fh, SKColorType.Rgba8888, SKAlphaType.Premul));
            Assert.True(direct!.ReadPixels(a.Info, a.GetPixels(), a.RowBytes, 0, 0));
            Assert.True(expected!.ReadPixels(b.Info, b.GetPixels(), b.RowBytes, 0, 0));
            var got = a.Bytes;
            var want = b.Bytes;
            for (int i = 0; i < want.Length; i++)
                Assert.True(got[i] == want[i], $"画素 ({i / 4 % fw}, {i / 4 / fw}) の {i % 4}: {got[i]} != {want[i]}");
        }
        finally
        {
            gpu.MakeCurrent();
            import.DestroyImages(images);
            foreach (var t in textures.Concat(new[] { refY, refUv })) if (t != 0) gl.DeleteTexture(t);
            D3D11.Release(pattern);
            D3D11.Release(context);
            gpu.Context.ResetContext();
        }
    }

    /// <summary>
    /// D3D12VA のフレームを開く仕組み (設計書 22.76) のうち、Direct3D 12 に関係しないところ: NT のハンドルで共有したテクスチャを
    /// 描画のデバイスで開き (OpenD3D12。同じものは 2 回目から開き直さない)、写さずに取り込んで RGBA にする。
    /// 元のテクスチャを持っているのがこちらだけになったら手放すこと (デコーダが手放した置き場を持ち続けない)。
    /// CI の WARP では Direct3D 12 と 11 の間で共有できないので、共有のハンドルは Direct3D 11 で作る。
    /// </summary>
    [Fact]
    public void Gpu_shared_frames_are_opened_once_on_the_drawing_device_and_imported_without_copying()
    {
        using var gpu = OpenGpu();
        if (gpu == null || !OperatingSystem.IsWindows()) return;
        gpu.MakeCurrent();
        using var import = D3D11FrameImport.Create(gpu, out var error);
        Assert.True(import != null, error);
        using var yuv = YuvTextures.Create(gpu, out error);
        Assert.True(yuv != null, error);

        // デコーダの置き場の代わり: NT のハンドルで共有できる NV12 (D3D11_RESOURCE_MISC_SHARED | SHARED_NTHANDLE)
        var desc = new D3D11.Texture2DDesc
        {
            Width = 80, Height = 48, MipLevels = 1, ArraySize = 1, Format = D3D11.DXGI_FORMAT_NV12, SampleCount = 1, Usage = D3D11.USAGE_DEFAULT,
            BindFlags = D3D11.BIND_SHADER_RESOURCE, MiscFlags = 0x2 | 0x800,
        };
        int hr = D3D11.CreateTexture2D(gpu.D3DDevice, desc, null, out var source);
        Assert.True(hr >= 0, $"共有できる NV12 のテクスチャを作れません (0x{hr:X8})");
        try
        {
            int handles = 0;
            (IntPtr, string?) Handle()
            {
                handles++;
                // IDXGIResource1::CreateSharedHandle (13)
                if (D3D11.QueryInterface(source, new Guid("30961379-4609-4a41-998e-54fe567ee0c1"), out var resource1) < 0) return (IntPtr.Zero, "IDXGIResource1 がありません");
                try
                {
                    IntPtr h;
                    int r = ((delegate* unmanaged[Stdcall]<IntPtr, void*, uint, char*, IntPtr*, int>)(*(IntPtr**)resource1)[13])(resource1, null, 0x10000000, null, &h);
                    return r < 0 ? (IntPtr.Zero, $"共有のハンドルを作れません (0x{r:X8})") : (h, null);
                }
                finally { D3D11.Release(resource1); }
            }
            var opened = import!.OpenD3D12(source, Handle, out error);
            Assert.True(opened != IntPtr.Zero, error);
            Assert.Equal(opened, import.OpenD3D12(source, Handle, out _));
            Assert.Equal(1, handles);
            Assert.Equal(1, import.D3D12OpenedCount);
            AssertSharedNv12ImportsLikeExactPlanes(gpu, import, yuv!, opened);
            // 開いている間は元のテクスチャの参照を持ち、手放すと元に戻る
            Assert.Equal(2u, D3D11.RefCount(source));
        }
        finally
        {
            gpu.MakeCurrent();
            import?.Dispose();
            gpu.Context.ResetContext();
        }
        Assert.Equal(1u, D3D11.RefCount(source));
        D3D11.Release(source);
    }

    /// <summary>
    /// D3D12VA のフレーム (設計書 22.76) の代わり: 描画と同じアダプタの Direct3D 12 のデバイスに、共有できる大きめの NV12 のテクスチャを作り、
    /// 描画のデバイスで開いて模様を書き込み、写さずに取り込んで RGBA にする。
    /// この環境の Direct3D 12 と 11 の間で、共有のテクスチャをまったく受け渡せない (CI の WARP がそう。RGBA のテクスチャも開けない) ときは確かめない。
    /// </summary>
    [Fact]
    public void Gpu_d3d12_frames_are_opened_on_the_drawing_device_and_imported_without_copying()
    {
        using var gpu = OpenGpu();
        if (gpu == null || !OperatingSystem.IsWindows()) return;
        gpu.MakeCurrent();
        IntPtr adapter = AdapterOf(gpu.D3DDevice), d3d12 = IntPtr.Zero, resource = IntPtr.Zero;
        var iid = new Guid("189819f1-1db6-4b57-be54-1821339b85f7");   // ID3D12Device
        int created;
        try { IntPtr dev; created = D3D12CreateDevice(adapter, 0xb000 /* 11_0 */, &iid, &dev); d3d12 = created < 0 ? IntPtr.Zero : dev; }
        catch (DllNotFoundException) { created = -1; }
        finally { D3D11.Release(adapter); }
        if (created < 0)
        {
            Console.WriteLine($"d3d12: デバイスを作れないので確かめない (0x{created:X8})");
            return;
        }
        using var import = D3D11FrameImport.Create(gpu, out var error);
        Assert.True(import != null, error);
        using var yuv = YuvTextures.Create(gpu, out error);
        Assert.True(yuv != null, error);
        try
        {
            Assert.Null(D3D12.SharedNv12Error(d3d12));
            var heap = new D3D12.HeapProperties { Type = D3D12.HEAP_TYPE_DEFAULT };
            var desc = new D3D12.ResourceDesc
            {
                Dimension = D3D12.RESOURCE_DIMENSION_TEXTURE2D, Width = 80, Height = 48, DepthOrArraySize = 1, MipLevels = 1,
                Format = D3D12.DXGI_FORMAT_NV12, SampleCount = 1,
            };
            int hr = D3D12.CreateCommittedResource(d3d12, heap, D3D12.HEAP_FLAG_SHARED, desc, D3D12.RESOURCE_STATE_COMMON, out resource);
            Assert.True(hr >= 0, $"共有できる NV12 のテクスチャを作れません (0x{hr:X8})");
            var opened = import!.OpenD3D12(resource, () => (D3D12.CreateSharedHandle(d3d12, resource, out var h) < 0 ? IntPtr.Zero : h, "共有のハンドルを作れません"), out error);
            if (opened == IntPtr.Zero && !CanShareAnyTexture(gpu.D3DDevice, d3d12))
            {
                Console.WriteLine($"d3d12: この環境では Direct3D 12 と 11 の間で共有のテクスチャを受け渡せない (RGBA も開けない) ので確かめない: {error}");
                return;
            }
            Assert.True(opened != IntPtr.Zero, error);
            AssertSharedNv12ImportsLikeExactPlanes(gpu, import, yuv!, opened);
        }
        finally
        {
            gpu.MakeCurrent();
            import?.Dispose();
            D3D12.Release(resource);
            D3D12.Release(d3d12);
            gpu.Context.ResetContext();
        }
    }

    /// <summary>Direct3D 12 の共有の RGBA のテクスチャを、Direct3D 11 のデバイスで開けるか (この環境で、そもそも受け渡せるか)。</summary>
    private static bool CanShareAnyTexture(IntPtr d3d11, IntPtr d3d12)
    {
        var heap = new D3D12.HeapProperties { Type = D3D12.HEAP_TYPE_DEFAULT };
        var desc = new D3D12.ResourceDesc
        {
            Dimension = D3D12.RESOURCE_DIMENSION_TEXTURE2D, Width = 64, Height = 64, DepthOrArraySize = 1, MipLevels = 1,
            Format = 87 /* B8G8R8A8_UNORM */, SampleCount = 1,
        };
        if (D3D12.CreateCommittedResource(d3d12, heap, D3D12.HEAP_FLAG_SHARED, desc, D3D12.RESOURCE_STATE_COMMON, out var resource) < 0) return false;
        try
        {
            if (D3D12.CreateSharedHandle(d3d12, resource, out var handle) < 0) return false;
            int hr = D3D11.OpenSharedTexture1(d3d11, handle, out var texture);
            D3D11.CloseHandle(handle);
            D3D11.Release(texture);
            return hr >= 0;
        }
        finally { D3D12.Release(resource); }
    }

    /// <summary>
    /// 描画と同じデバイスでデコードしたフレーム (設計書 22.74) の代わり: 描画のデバイスに、置き場のように大きめ (16 の倍数) の
    /// NV12 のテクスチャの配列 (シェーダから読める) を作り、写さずに取り込んで RGBA にする。
    /// フレームの大きさのテクスチャを変換したものと、画素まで同じになること (置き場の余白を読まないこと)。
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Gpu_d3d11_frames_decoded_on_the_drawing_device_are_imported_without_copying(int mode)
    {
        using var gpu = OpenGpu();
        if (gpu == null || !OperatingSystem.IsWindows()) return;
        gpu.MakeCurrent();
        var gl = gpu.Gl!;
        Console.WriteLine($"decoder output readable: {D3D11.DecoderOutputReadableError(gpu.D3DDevice) ?? "yes"}");
        using var import = D3D11FrameImport.Create(gpu, out var error);
        Assert.True(import != null, error);
        using var yuv = YuvTextures.Create(gpu, out error);
        Assert.True(yuv != null, error);

        // フレームは 62 x 34 (偶数だが 16 の倍数ではない)、置き場は 80 x 48。余白には目立つ値を入れておく
        const int fw = 62, fh = 34, tw = 80, th = 48;
        var frame = Pattern(fw, fh, 5);
        var slices = new byte[2][];
        for (int s = 0; s < 2; s++)
        {
            var data = new byte[tw * th + tw * (th / 2)];
            Array.Fill(data, (byte)(s == 0 ? 0 : 255));
            for (int r = 0; r < fh; r++) Array.Copy(frame.Y, r * fw, data, r * tw, fw);
            for (int r = 0; r < fh / 2; r++) Array.Copy(frame.UV, r * fw, data, tw * th + r * tw, fw);
            slices[s] = data;
        }
        IntPtr source = IntPtr.Zero;
        uint refY = 0, refUv = 0;
        var textures = new uint[2];
        var images = new IntPtr[2];
        try
        {
            fixed (byte* p0 = slices[0], p1 = slices[1])
            {
                var initial = stackalloc D3D11.SubresourceData[2];
                initial[0] = new D3D11.SubresourceData { SysMem = p0, SysMemPitch = tw };
                initial[1] = new D3D11.SubresourceData { SysMem = p1, SysMemPitch = tw };
                var desc = new D3D11.Texture2DDesc
                {
                    Width = tw, Height = th, MipLevels = 1, ArraySize = 2, Format = D3D11.DXGI_FORMAT_NV12, SampleCount = 1,
                    Usage = D3D11.USAGE_DEFAULT, BindFlags = D3D11.BIND_SHADER_RESOURCE,
                };
                int hr = D3D11.CreateTexture2D(gpu.D3DDevice, desc, initial, out source);
                Assert.True(hr >= 0, $"NV12 のテクスチャを作れません (0x{hr:X8})");
            }
            // 2 枚目 (余白が 255) を取り込む: 配列の位置も指定どおりに読むこと
            Assert.True(import!.ImportDirect(source, 1, textures, images, out error), error);
            // まず取り込んだ面の中身 (補間なしで読む): フレームの部分が元の値と同じこと
            var ry = SampleTexture(gpu, textures[0], fw, fh);
            for (int r = 0; r < fh; r++)
                for (int x = 0; x < fw; x++)
                    Assert.True(ry[(r * fw + x) * 4] == frame.Y[r * fw + x], $"Y ({x}, {r}): {ry[(r * fw + x) * 4]} != {frame.Y[r * fw + x]}");
            var ruv = SampleTexture(gpu, textures[1], fw / 2, fh / 2);
            for (int r = 0; r < fh / 2; r++)
                for (int x = 0; x < fw / 2; x++)
                {
                    Assert.True(ruv[(r * (fw / 2) + x) * 4] == frame.UV[r * fw + x * 2], $"U ({x}, {r})");
                    Assert.True(ruv[(r * (fw / 2) + x) * 4 + 1] == frame.UV[r * fw + x * 2 + 1], $"V ({x}, {r})");
                }
            using var direct = yuv!.ConvertNv12PlanesForTest(textures[0], textures[1], fw, fh, mode, (tw, th));
            Assert.NotNull(direct);

            // 比べる相手: フレームの大きさちょうどの面のテクスチャ (これまでの経路と同じ)
            gl.PixelStorei(GlFunctions.UNPACK_ALIGNMENT, 1);
            refY = gl.GenTexture();
            gl.BindTexture(GlFunctions.TEXTURE_2D, refY);
            fixed (byte* p = frame.Y) gl.TexImage2D(GlFunctions.TEXTURE_2D, 0, (int)GlFunctions.R8, fw, fh, 0, GlFunctions.RED, GlFunctions.UNSIGNED_BYTE, p);
            refUv = gl.GenTexture();
            gl.BindTexture(GlFunctions.TEXTURE_2D, refUv);
            fixed (byte* p = frame.UV) gl.TexImage2D(GlFunctions.TEXTURE_2D, 0, (int)GlFunctions.RG8, fw / 2, fh / 2, 0, GlFunctions.RG, GlFunctions.UNSIGNED_BYTE, p);
            foreach (var t in new[] { refY, refUv })
            {
                gl.BindTexture(GlFunctions.TEXTURE_2D, t);
                gl.TexParameteri(GlFunctions.TEXTURE_2D, GlFunctions.TEXTURE_MIN_FILTER, GlFunctions.NEAREST);
                gl.TexParameteri(GlFunctions.TEXTURE_2D, GlFunctions.TEXTURE_MAG_FILTER, GlFunctions.NEAREST);
            }
            gl.BindTexture(GlFunctions.TEXTURE_2D, 0);
            gpu.Context.ResetContext();
            using var expected = yuv.ConvertNv12PlanesForTest(refY, refUv, fw, fh, mode);
            Assert.NotNull(expected);

            using var a = new SKBitmap(new SKImageInfo(fw, fh, SKColorType.Rgba8888, SKAlphaType.Premul));
            using var b = new SKBitmap(new SKImageInfo(fw, fh, SKColorType.Rgba8888, SKAlphaType.Premul));
            Assert.True(direct!.ReadPixels(a.Info, a.GetPixels(), a.RowBytes, 0, 0));
            Assert.True(expected!.ReadPixels(b.Info, b.GetPixels(), b.RowBytes, 0, 0));
            var got = a.Bytes;
            var want = b.Bytes;
            string Head(byte[] px) => string.Join(" ", Enumerable.Range(0, 4).Select(i => $"({px[i * 4]},{px[i * 4 + 1]},{px[i * 4 + 2]})"));
            for (int i = 0; i < want.Length; i++)
                Assert.True(got[i] == want[i], $"画素 ({i / 4 % fw}, {i / 4 / fw}) の {i % 4}: {got[i]} != {want[i]} (先頭の 4 画素: {Head(got)} / {Head(want)})");
        }
        finally
        {
            gpu.MakeCurrent();
            import?.DestroyImages(images);
            foreach (var t in textures.Concat(new[] { refY, refUv })) if (t != 0) gl.DeleteTexture(t);
            D3D11.Release(source);
            gpu.Context.ResetContext();
        }
    }

    [Fact]
    public void Gpu_draws_nv12_directly_into_d3d11_encoder_frames()
    {
        using var gpu = OpenGpu();
        if (gpu == null || !OperatingSystem.IsWindows()) return;
        gpu.MakeCurrent();
        var gl = gpu.Gl!;
        var egl = D3D11Egl.Create(gpu, out var error);
        Assert.True(egl != null, error);
        using var yuv = GpuYuvExport.Create(gpu, W, H, YuvLayout.Nv12, bt709: false, out error);
        Assert.True(yuv != null, error);

        // 描く絵 (RGBA8 のテクスチャ)
        var rgba = new byte[W * H * 4];
        for (int i = 0; i < W * H; i++)
        {
            rgba[i * 4] = (byte)(i * 7); rgba[i * 4 + 1] = (byte)(255 - i * 3); rgba[i * 4 + 2] = (byte)(i * 13 / 5); rgba[i * 4 + 3] = 255;
        }
        uint src = gl.GenTexture();
        gl.BindTexture(GlFunctions.TEXTURE_2D, src);
        gl.PixelStorei(GlFunctions.UNPACK_ALIGNMENT, 1);
        fixed (byte* p = rgba) gl.TexImage2D(GlFunctions.TEXTURE_2D, 0, (int)GlFunctions.RGBA8, W, H, 0, GlFunctions.RGBA, GlFunctions.UNSIGNED_BYTE, p);

        // 期待値: これまでの経路 (RGBA8 に 4 バイトずつ詰めた NV12)
        yuv!.Convert(src);
        var planes = yuv.PlaneTextures;
        var packedY = ReadTexture(gl, planes[0].Texture, W / 4, H);
        var packedUV = ReadTexture(gl, planes[1].Texture, W / 4, H / 2);

        // エンコーダの置き場の代わり: 描画のデバイスに、描画先にできる NV12 の配列 (2 枚) を作り、2 枚目へ直接描く
        IntPtr frame = IntPtr.Zero, staging = IntPtr.Zero, context = D3D11.GetImmediateContext(gpu.D3DDevice);
        var images = new IntPtr[2];
        var textures = new uint[2];
        var fbos = new uint[2];
        try
        {
            var desc = new D3D11.Texture2DDesc
            {
                Width = W, Height = H, MipLevels = 1, ArraySize = 2, Format = D3D11.DXGI_FORMAT_NV12, SampleCount = 1,
                Usage = D3D11.USAGE_DEFAULT, BindFlags = D3D11.BIND_RENDER_TARGET | D3D11.BIND_SHADER_RESOURCE,
            };
            int hr = D3D11.CreateTexture2D(gpu.D3DDevice, desc, null, out frame);
            Assert.True(hr >= 0, $"描画先にできる NV12 のテクスチャを作れません (0x{hr:X8})");
            for (int i = 0; i < 2; i++)
            {
                images[i] = egl!.Import(frame, i, slice: 1);
                Assert.True(images[i] != IntPtr.Zero, $"面 {i} を EGL に取り込めません (0x{EglApi.GetError():X4})");
                textures[i] = gl.GenTexture();
                gl.BindTexture(GlFunctions.TEXTURE_2D, textures[i]);
                egl.BindToTexture(images[i]);
                uint fbo;
                gl.GenFramebuffers(1, &fbo);
                fbos[i] = fbo;
                gl.BindFramebuffer(GlFunctions.FRAMEBUFFER, fbo);
                gl.FramebufferTexture2D(GlFunctions.FRAMEBUFFER, GlFunctions.COLOR_ATTACHMENT0, GlFunctions.TEXTURE_2D, textures[i], 0);
                Assert.Equal(GlFunctions.FRAMEBUFFER_COMPLETE, gl.CheckFramebufferStatus(GlFunctions.FRAMEBUFFER));
                gl.BindFramebuffer(GlFunctions.FRAMEBUFFER, 0);
            }
            yuv.ConvertTo(src, fbos[0], fbos[1]);
            gl.Flush();

            // Direct3D 11 で読み戻す (同じデバイスの即時のコンテキストなので、ANGLE の描画のあとに写る)
            desc.ArraySize = 1; desc.Usage = D3D11.USAGE_STAGING; desc.BindFlags = 0; desc.CpuAccessFlags = D3D11.CPU_ACCESS_READ;
            hr = D3D11.CreateTexture2D(gpu.D3DDevice, desc, null, out staging);
            Assert.True(hr >= 0, $"読み戻し用の NV12 を作れません (0x{hr:X8})");
            D3D11.CopySubresourceRegion(context, staging, 0, frame, 1, null);
            hr = D3D11.Map(context, staging, 0, 1 /* D3D11_MAP_READ */, out var mapped);
            Assert.True(hr >= 0, $"Map に失敗 (0x{hr:X8})");
            try
            {
                var bytes = (byte*)mapped.Data;
                int pitch = (int)mapped.RowPitch;
                for (int r = 0; r < H; r++)
                    for (int x = 0; x < W; x++)
                        Assert.True(Math.Abs(bytes[r * pitch + x] - packedY[r * W + x]) <= 1, $"Y ({x}, {r}): {bytes[r * pitch + x]} != {packedY[r * W + x]}");
                var uvRows = bytes + pitch * H;
                for (int r = 0; r < H / 2; r++)
                    for (int x = 0; x < W; x++)
                        Assert.True(Math.Abs(uvRows[r * pitch + x] - packedUV[r * W + x]) <= 1, $"UV ({x}, {r}): {uvRows[r * pitch + x]} != {packedUV[r * W + x]}");
            }
            finally { D3D11.Unmap(context, staging, 0); }
        }
        finally
        {
            gpu.MakeCurrent();
            for (int i = 0; i < 2; i++)
            {
                uint fbo = fbos[i];
                if (fbo != 0) gl.DeleteFramebuffers(1, &fbo);
                gl.DeleteTexture(textures[i]);
                egl?.Destroy(images[i]);
            }
            gl.DeleteTexture(src);
            D3D11.Release(staging);
            D3D11.Release(frame);
            D3D11.Release(context);
            gpu.Context.ResetContext();
        }
    }

    [Fact]
    public void Windows_scheduling_switches_on_for_the_first_user_and_back_after_the_last()
    {
        var calls = new List<string>();
        var counter = new WindowsScheduling.Counter(() => calls.Add("on"), () => calls.Add("off"));
        var a = counter.Use();
        var b = counter.Use();
        Assert.True(counter.Active);
        a.Dispose();
        a.Dispose();   // 2 回呼んでも 1 回分
        Assert.True(counter.Active);
        b.Dispose();
        Assert.False(counter.Active);
        Assert.Equal(new[] { "on", "off" }, calls);
        // 実際の切り替え (Windows 以外では何もしない) も、入れて戻せる
        using (WindowsScheduling.NoPowerThrottling()) using (WindowsScheduling.FineTimer()) { }
    }

    /// <summary>
    /// 再生のスレッド (設計書 22.79): 呼んだスレッドを省電力 (EcoQoS) で動かさないようにし (HighQoS)、Dispose で Windows に任せる (元どおり) に戻す。
    /// MMCSS ("Audio") に登録できなくても止まらない。Windows 以外では何もしない。2 回 Dispose してもよい。
    /// </summary>
    [Fact]
    public void Gpu_playback_threads_opt_out_of_power_throttling_until_disposed()
    {
        (uint, uint)? during = null, after = null;
        var thread = new Thread(() =>
        {
            var lease = WindowsScheduling.PlaybackThread("Audio");
            during = WindowsScheduling.CurrentThreadThrottling();
            lease.Dispose();
            lease.Dispose();
            after = WindowsScheduling.CurrentThreadThrottling();
        });
        thread.Start();
        thread.Join();
        if (!OperatingSystem.IsWindows()) { Assert.Null(during); return; }
        Console.WriteLine($"thread power throttling: during={during} after={after}");
        // 読めない古い Windows では確かめない。Windows 11・Windows Server 2022 (ビルド 20348) 以降 (CI のランナー) では読めること
        if (Environment.OSVersion.Version.Build >= 20348) Assert.NotNull(during);
        if (during == null) return;
        Assert.Equal((1u, 0u), during);   // EXECUTION_SPEED を自分で決めて、省電力にしない
        Assert.Equal((0u, 0u), after);    // Windows に任せる
    }
}
