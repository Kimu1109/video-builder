using System.Runtime.InteropServices;

namespace VideoBuilder.Media;

/// <summary>
/// Windows のタイマーの精度と、電力の制限 (Power Throttling・EcoQoS) の切り替え。ほかの OS では何もしない。設計書 22.65。
/// <para>
/// タイマー: Windows の標準のタイマーの精度は約 15.6ms で、Thread.Sleep(10) や DispatcherTimer (8ms) も 15.6ms ごとになる。
/// 再生中だけ 1ms にする (timeBeginPeriod)。音声のバッファを積む間隔と、再生の時計 (画面の更新がないとき) が細かくなる。
/// </para>
/// <para>
/// 電力の制限: Windows は、前面にないアプリのスレッドを省電力 (EcoQoS。低いクロック・Intel の E コア) で動かすことがある。
/// 書き出しの間に別のウィンドウを使うと、書き出しが遅くなる。書き出しの間だけ、このプロセスの省電力を切る (SetProcessInformation)。
/// </para>
/// どちらも、使い始めた数を数えて、最初に入れ、最後に戻す (どのスレッドから使ってもよい)。
/// <para>
/// スレッドごとの設定 (<see cref="PlaybackThread"/>。設計書 22.79): 再生の音声・描画のスレッドを、省電力 (EcoQoS) で動かさないようにし、
/// 音声のスレッドは MMCSS (Windows のマルチメディアのスケジューラ。音声の処理を優先して動かす) に登録する。
/// 速いコアと遅いコアのある CPU (Snapdragon の一部・Intel の P コア + E コア) で、ほかのウィンドウを使っている間も、再生が遅いコアや低いクロックに回されないように。
/// </para>
/// </summary>
public static class WindowsScheduling
{
    /// <summary>使っている数を数え、最初の 1 つで enter、最後の 1 つが終わったら leave を呼ぶ。</summary>
    internal sealed class Counter(Action enter, Action leave)
    {
        private readonly object _gate = new();
        private int _users;
        public bool Active { get { lock (_gate) return _users > 0; } }

        public IDisposable Use()
        {
            lock (_gate) { if (_users++ == 0) Run(enter); }
            return new Lease(this);
        }

        private void Return()
        {
            lock (_gate) { if (--_users == 0) Run(leave); }
        }

        private sealed class Lease(Counter owner) : IDisposable
        {
            private int _disposed;
            public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Return(); }
        }
    }

    private static readonly Counter Timers = new(() => Timer(true), () => Timer(false));
    private static readonly Counter Throttles = new(() => Throttling(false), () => Throttling(true));

    /// <summary>Dispose するまで、タイマーの精度を 1ms にする (再生中に使う)。</summary>
    public static IDisposable FineTimer() => Timers.Use();

    /// <summary>Dispose するまで、このプロセスの電力の制限 (省電力での実行) を切る (書き出し・再生に使う)。</summary>
    public static IDisposable NoPowerThrottling() => Throttles.Use();

    /// <summary>
    /// 呼んだスレッドを、Dispose するまで再生のスレッドとして扱う (省電力 (EcoQoS) で動かさない)。
    /// mmcssTask を渡せば ("Audio" など)、MMCSS にも登録する (音声のスレッド向け。重い処理をするスレッドには使わない)。
    /// 同じスレッドで Dispose すること。Windows 以外・古い Windows では何もしない。
    /// </summary>
    public static IDisposable PlaybackThread(string? mmcssTask = null)
    {
        if (!OperatingSystem.IsWindows()) return NoOp.Instance;
        bool qos = false;
        IntPtr mmcss = IntPtr.Zero;
        try { qos = ThreadThrottling(allow: false); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        if (mmcssTask != null)
        {
            try { uint index = 0; mmcss = AvSetMmThreadCharacteristicsW(mmcssTask, ref index); }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
        return new ThreadLease(qos, mmcss);
    }

    private sealed class NoOp : IDisposable
    {
        public static readonly NoOp Instance = new();
        public void Dispose() { }
    }

    private sealed class ThreadLease(bool qos, IntPtr mmcss) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (mmcss != IntPtr.Zero) AvRevertMmThreadCharacteristics(mmcss);
                if (qos) ThreadThrottling(allow: true);
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
        }
    }

    private const int ThreadPowerThrottling = 3;
    private const uint THREAD_POWER_THROTTLING_CURRENT_VERSION = 1, THREAD_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    /// <summary>
    /// 呼んだスレッドの省電力での実行を切る (allow が false)、または Windows に任せる (true。元どおり)。できたら true。
    /// ControlMask に EXECUTION_SPEED を入れて StateMask を 0 にすると「省電力にしない」(HighQoS)、両方 0 で Windows に任せる。
    /// </summary>
    private static unsafe bool ThreadThrottling(bool allow)
    {
        var state = new PowerThrottlingState
        {
            Version = THREAD_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = allow ? 0 : THREAD_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = 0,
        };
        return SetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, &state, (uint)sizeof(PowerThrottlingState)) != 0;
    }

    private static void Run(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { /* 古い Windows: 何もしない */ }
    }

    private static void Timer(bool fine)
    {
        if (!OperatingSystem.IsWindows()) return;
        if (fine) timeBeginPeriod(1); else timeEndPeriod(1);
    }

    private const int ProcessPowerThrottling = 4;
    private const uint PROCESS_POWER_THROTTLING_CURRENT_VERSION = 1, PROCESS_POWER_THROTTLING_EXECUTION_SPEED = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerThrottlingState { public uint Version, ControlMask, StateMask; }

    private static unsafe void Throttling(bool allow)
    {
        if (!OperatingSystem.IsWindows()) return;
        // ControlMask に EXECUTION_SPEED を入れて StateMask を 0 にすると「省電力にしない」、両方 0 で Windows に任せる (元どおり)
        var state = new PowerThrottlingState
        {
            Version = PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask = allow ? 0 : PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask = 0,
        };
        SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, &state, (uint)sizeof(PowerThrottlingState));
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern unsafe int SetProcessInformation(IntPtr process, int infoClass, void* info, uint size);
    /// <summary>テスト用: 呼んだスレッドの省電力の設定 (ControlMask, StateMask)。読めなければ null。</summary>
    internal static unsafe (uint Control, uint State)? CurrentThreadThrottling()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var state = new PowerThrottlingState { Version = THREAD_POWER_THROTTLING_CURRENT_VERSION };
        try
        {
            if (GetThreadInformation(GetCurrentThread(), ThreadPowerThrottling, &state, (uint)sizeof(PowerThrottlingState)) == 0) return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
        return (state.ControlMask, state.StateMask);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern unsafe int GetThreadInformation(IntPtr thread, int infoClass, void* info, uint size);
    [DllImport("kernel32.dll")] private static extern unsafe int SetThreadInformation(IntPtr thread, int infoClass, void* info, uint size);
    [DllImport("avrt.dll", CharSet = CharSet.Unicode)] private static extern IntPtr AvSetMmThreadCharacteristicsW(string taskName, ref uint taskIndex);
    [DllImport("avrt.dll")] private static extern int AvRevertMmThreadCharacteristics(IntPtr handle);
}
