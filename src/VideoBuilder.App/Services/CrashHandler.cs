using Avalonia.Threading;

namespace VideoBuilder.App.Services;

/// <summary>
/// 予期しない例外を受け止める。
/// - 画面のスレッドの例外 (async void のメソッドから漏れたものも含む): 記録し、編集中の内容を自動保存のフォルダに保存してから、
///   エラーを知らせて操作を続けられるようにする。短い間に何度も起きるときは、続けても直らないので落とす。
/// - ほかのスレッドの例外 (アプリは必ず終了する): 記録し、間に合えば編集中の内容を保存する。
/// - 待たれずに失敗したタスク: 記録するだけ。
/// 記録は <see cref="LogFile"/> に追記する。
/// </summary>
public static class CrashHandler
{
    /// <summary>この回数を超えて <see cref="Window"/> の間に起きたら、受け止めずに落とす。</summary>
    internal const int MaxErrorsInWindow = 5;
    internal static readonly TimeSpan Window = TimeSpan.FromSeconds(10);

    private static int _installed;
    private static bool _showing;
    private static readonly Queue<DateTime> Recent = new();
    private static readonly object LogGate = new();

    public static string LogFile => Path.Combine(AppPaths.DataDir, "crash.log");

    /// <summary>エラーを知らせる (テストで差し替える)。</summary>
    internal static Func<string, Task> ShowError = EditorCommands.ShowErrorAsync;

    /// <summary>編集中の内容を保存して、そのパスを返す (テストで差し替える)。</summary>
    internal static Func<string?> SaveRecoveryCopy = EditorCommands.SaveRecoveryCopy;

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) == 1) return;
        Dispatcher.UIThread.UnhandledException += (_, e) => e.Handled = HandleUiException(e.Exception, DateTime.UtcNow);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => HandleFatal(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Log("待たれずに失敗したタスク", e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>画面のスレッドの例外を処理する。続けてよければ true (受け止めた)。</summary>
    internal static bool HandleUiException(Exception ex, DateTime now)
    {
        Log("画面のスレッド", ex);
        var saved = TrySave();
        lock (Recent)
        {
            Recent.Enqueue(now);
            while (Recent.Count > 0 && now - Recent.Peek() > Window) Recent.Dequeue();
            // 同じエラーが繰り返されている。受け止め続けると操作できないまま止まるので、落とす (保存は済んでいる)
            if (Recent.Count > MaxErrorsInWindow) return false;
        }
        if (!_showing)
        {
            _showing = true;
            Dispatcher.UIThread.Post(async () =>
            {
                try { await ShowError(Message(ex, saved)); }
                catch (Exception inner) { Log("エラーの表示", inner); }
                finally { _showing = false; }
            });
        }
        return true;
    }

    /// <summary>ほかのスレッドの例外 (このあとアプリは終了する)。</summary>
    internal static void HandleFatal(Exception? ex)
    {
        Log("終了するエラー", ex);
        try
        {
            if (Dispatcher.UIThread.CheckAccess()) TrySave();
            // 画面のスレッドが動いていれば、そちらで保存する。止まっていれば待たない
            else Dispatcher.UIThread.InvokeAsync(() => TrySave()).Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception inner) { Log("終了時の保存", inner); }
    }

    internal static string Message(Exception ex, string? saved)
    {
        string detail = L.Name($"{ex.GetType().Name}: {ex.Message}"), log = L.Name(LogFile);
        return saved != null
            ? $"予期しないエラーが起きました。編集中の内容を {L.Name(saved)} に保存しました (「自動保存から復元...」で開けます)。\n念のため、保存してからアプリを再起動してください。\n\n{detail}\n記録: {log}"
            : $"予期しないエラーが起きました。\n念のため、保存してからアプリを再起動してください。\n\n{detail}\n記録: {log}";
    }

    private static string? TrySave()
    {
        try { return SaveRecoveryCopy(); }
        catch (Exception e) { Log("編集中の内容の保存", e); return null; }
    }

    internal static void Log(string where, Exception? ex)
    {
        try
        {
            var text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {where} (video-builder {AppInfo.Display})\n{ex}\n\n";
            System.Diagnostics.Trace.WriteLine(text);
            lock (LogGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                // 大きくなりすぎたら、古いものを消して始め直す
                var info = new FileInfo(LogFile);
                if (info.Exists && info.Length > 1024 * 1024) info.Delete();
                File.AppendAllText(LogFile, text);
            }
        }
        catch { /* 記録に失敗しても、例外の処理は続ける */ }
    }

    /// <summary>テスト用: 数えた回数を消す。</summary>
    internal static void ResetForTests()
    {
        lock (Recent) Recent.Clear();
        _showing = false;
    }
}
