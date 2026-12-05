using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using VideoBuilder.App.Services;
using VideoBuilder.Core;
using Xunit;

namespace VideoBuilder.App.Tests;

/// <summary>予期しない例外を受け止めて、編集中の内容を保存し、知らせる (CrashHandler)。</summary>
public class CrashHandlerTests
{
    private static void Pump() => Dispatcher.UIThread.RunJobs();

    /// <summary>表示と保存を差し替えて f を実行する。</summary>
    private static void WithStubs(Func<string?> save, List<string> shown, Action f)
    {
        var (oldShow, oldSave) = (CrashHandler.ShowError, CrashHandler.SaveRecoveryCopy);
        CrashHandler.ResetForTests();
        CrashHandler.ShowError = m => { shown.Add(m); return Task.CompletedTask; };
        CrashHandler.SaveRecoveryCopy = save;
        try { f(); }
        finally
        {
            (CrashHandler.ShowError, CrashHandler.SaveRecoveryCopy) = (oldShow, oldSave);
            CrashHandler.ResetForTests();
        }
    }

    [AvaloniaFact]
    public void Ui_exception_is_handled_after_saving_the_work_and_telling_the_user()
    {
        var shown = new List<string>();
        int saves = 0;
        WithStubs(() => { saves++; return "/tmp/untitled_recovered.vbproj"; }, shown, () =>
        {
            Assert.True(CrashHandler.HandleUiException(new InvalidOperationException("boom-1"), DateTime.UtcNow));
            Pump();
        });
        Assert.Equal(1, saves);
        var message = L.StripNames(Assert.Single(shown));
        Assert.Contains("/tmp/untitled_recovered.vbproj", message);
        Assert.Contains("InvalidOperationException: boom-1", message);
        Assert.Contains(CrashHandler.LogFile, message);
        Assert.Contains("boom-1", File.ReadAllText(CrashHandler.LogFile));
    }

    [AvaloniaFact]
    public void Messages_are_translated_without_translating_the_paths()
    {
        bool wasEnglish = L.English;
        try
        {
            L.Initialize(Language.English);
            var saved = L.StripNames(L.T(CrashHandler.Message(new Exception("boom"), "/tmp/a_recovered.vbproj")));
            Assert.StartsWith("An unexpected error occurred. Your work was saved to /tmp/a_recovered.vbproj", saved);
            Assert.Contains("Exception: boom", saved);
            var notSaved = L.StripNames(L.T(CrashHandler.Message(new Exception("boom"), null)));
            Assert.StartsWith("An unexpected error occurred.", notSaved);
            Assert.Contains("Log: " + CrashHandler.LogFile, notSaved);
            Assert.Equal("Could not add the files.\nx", L.T("ファイルを追加できませんでした。\nx"));
        }
        finally { L.Initialize(wasEnglish ? Language.English : Language.Japanese); }
    }

    [AvaloniaFact]
    public void Failing_to_save_still_tells_the_user()
    {
        var shown = new List<string>();
        WithStubs(() => throw new IOException("disk full"), shown, () =>
        {
            Assert.True(CrashHandler.HandleUiException(new InvalidOperationException("boom-2"), DateTime.UtcNow));
            Pump();
        });
        var message = L.StripNames(Assert.Single(shown));
        Assert.Contains("boom-2", message);
        Assert.DoesNotContain("に保存しました", message);
        Assert.Contains("disk full", File.ReadAllText(CrashHandler.LogFile));
    }

    [AvaloniaFact]
    public void Exceptions_repeating_in_a_short_time_are_not_swallowed()
    {
        var shown = new List<string>();
        var results = new List<bool>();
        WithStubs(() => null, shown, () =>
        {
            var t0 = DateTime.UtcNow;
            for (int i = 0; i <= CrashHandler.MaxErrorsInWindow; i++)
                results.Add(CrashHandler.HandleUiException(new Exception("loop"), t0.AddMilliseconds(i * 100)));
            Pump();
        });
        Assert.All(results.Take(CrashHandler.MaxErrorsInWindow), Assert.True);
        Assert.False(results[^1]);          // 同じことが繰り返されているので、落とす
        Assert.Single(shown);               // ダイアログは重ねて出さない

        // 間が空いていれば、何度起きても受け止める
        results.Clear();
        WithStubs(() => null, shown, () =>
        {
            var t0 = DateTime.UtcNow;
            for (int i = 0; i < CrashHandler.MaxErrorsInWindow * 2; i++)
                results.Add(CrashHandler.HandleUiException(new Exception("rare"), t0 + CrashHandler.Window * i));
        });
        Assert.All(results, Assert.True);
    }

    [AvaloniaFact]
    public void Recovery_copy_is_saved_only_when_there_are_changes()
    {
        var s = Svc.Session;
        s.NewProject(new ProjectSettings());
        Assert.Null(EditorCommands.SaveRecoveryCopy());     // 変更がなければ保存しない

        s.AddObject(EffectRegistry.Shape, 0, 0, 30);
        var path = EditorCommands.SaveRecoveryCopy();
        Assert.NotNull(path);
        Assert.StartsWith(AppPaths.AutoSaveDir, path);
        Assert.Single(ProjectSerializer.Load(path).Root.Objects);
        // 同じ状態なら、もう一度は保存しない
        Assert.Equal(path, EditorCommands.SaveRecoveryCopy());
        s.NewProject(new ProjectSettings());
    }
}
