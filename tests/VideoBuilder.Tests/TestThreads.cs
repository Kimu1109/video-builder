using System.Runtime.ExceptionServices;

namespace VideoBuilder.Tests;

internal static class TestThreads
{
    /// <summary>
    /// action を別のスレッドで実行し、終わるまで待つ。例外はそのまま投げ直す。
    /// テストのスレッドの GPU コンテキストを、await のあとに別のスレッドで使ってしまわないよう、async にせずに待つ
    /// (出力は別スレッドで自分用の GPU コンテキストを作る、を確かめるテストで使う)。
    /// </summary>
    public static void RunOnOtherThread(Action action)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); }
        });
        thread.Start();
        thread.Join();
        error?.Throw();
    }
}
