using System.Runtime.InteropServices;

namespace VideoBuilder.Media;

/// <summary>
/// Direct3D 12 の COM の呼び出し (vtable の番号で呼ぶ。Windows だけ)。D3D12VA のフレームを描画 (Direct3D 11) と共有するのに使う (設計書 22.76)。
/// </summary>
internal static unsafe class D3D12
{
    public const int DXGI_FORMAT_NV12 = 103, DXGI_FORMAT_P010 = 104;
    public const int HEAP_TYPE_DEFAULT = 1;
    public const int HEAP_FLAG_SHARED = 0x1;
    public const int RESOURCE_DIMENSION_TEXTURE2D = 3;
    public const int RESOURCE_STATE_COMMON = 0;
    public const uint GENERIC_ALL = 0x10000000;

    public static readonly Guid IID_ID3D12Resource = new("696442be-a72e-4059-bc79-5b5c98040fad");

    [StructLayout(LayoutKind.Sequential)]
    public struct HeapProperties { public int Type, CpuPageProperty, MemoryPoolPreference; public uint CreationNodeMask, VisibleNodeMask; }

    [StructLayout(LayoutKind.Sequential)]
    public struct ResourceDesc
    {
        public int Dimension;
        public ulong Alignment, Width;
        public uint Height;
        public ushort DepthOrArraySize, MipLevels;
        public int Format;
        public uint SampleCount, SampleQuality;
        public int Layout, Flags;
    }

    private static IntPtr* Vtbl(IntPtr unknown) => *(IntPtr**)unknown;

    public static void AddRef(IntPtr unknown)
    {
        if (unknown != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(unknown)[1])(unknown);
    }

    public static void Release(IntPtr unknown)
    {
        if (unknown != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Vtbl(unknown)[2])(unknown);
    }

    /// <summary>ID3D12Device::CreateCommittedResource (27)。</summary>
    public static int CreateCommittedResource(IntPtr device, in HeapProperties heap, int heapFlags, in ResourceDesc desc, int state, out IntPtr resource)
    {
        var h = heap; var d = desc; var iid = IID_ID3D12Resource;
        IntPtr r;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, HeapProperties*, int, ResourceDesc*, int, void*, Guid*, IntPtr*, int>)Vtbl(device)[27])
            (device, &h, heapFlags, &d, state, null, &iid, &r);
        resource = hr < 0 ? IntPtr.Zero : r;
        return hr;
    }

    /// <summary>ID3D12Device::CreateSharedHandle (31)。NT のハンドル (使い終えたら CloseHandle)。</summary>
    public static int CreateSharedHandle(IntPtr device, IntPtr resource, out IntPtr handle)
    {
        IntPtr h;
        int hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, void*, uint, char*, IntPtr*, int>)Vtbl(device)[31])(device, resource, null, GENERIC_ALL, null, &h);
        handle = hr < 0 ? IntPtr.Zero : h;
        return hr;
    }

    /// <summary>ID3D12Fence::GetCompletedValue (8)。</summary>
    public static ulong FenceCompletedValue(IntPtr fence) => ((delegate* unmanaged[Stdcall]<IntPtr, ulong>)Vtbl(fence)[8])(fence);

    /// <summary>ID3D12Fence::SetEventOnCompletion (9)。</summary>
    public static int FenceSetEventOnCompletion(IntPtr fence, ulong value, IntPtr evt) =>
        ((delegate* unmanaged[Stdcall]<IntPtr, ulong, IntPtr, int>)Vtbl(fence)[9])(fence, value, evt);

    /// <summary>
    /// このデバイスで、共有できる (D3D12_HEAP_FLAG_SHARED) NV12 のテクスチャを作れるか。小さなものを実際に作り、共有のハンドルも取ってみる。
    /// 作れなければ理由、作れれば null。
    /// </summary>
    public static string? SharedNv12Error(IntPtr device)
    {
        var heap = new HeapProperties { Type = HEAP_TYPE_DEFAULT };
        var desc = new ResourceDesc
        {
            Dimension = RESOURCE_DIMENSION_TEXTURE2D, Width = 64, Height = 64, DepthOrArraySize = 1, MipLevels = 1,
            Format = DXGI_FORMAT_NV12, SampleCount = 1,
        };
        int hr = CreateCommittedResource(device, heap, HEAP_FLAG_SHARED, desc, RESOURCE_STATE_COMMON, out var resource);
        if (hr < 0) return $"共有できる NV12 のテクスチャを作れません (0x{hr:X8})";
        try
        {
            hr = CreateSharedHandle(device, resource, out var handle);
            if (hr < 0) return $"共有のハンドルを作れません (0x{hr:X8})";
            CloseHandle(handle);
            return null;
        }
        finally { Release(resource); }
    }

    [DllImport("kernel32.dll")] public static extern int CloseHandle(IntPtr handle);
}
