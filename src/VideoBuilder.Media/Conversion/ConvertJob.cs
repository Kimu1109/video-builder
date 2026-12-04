using System.Diagnostics;
using System.Globalization;

namespace VideoBuilder.Media.Conversion;

/// <summary>変換の進み具合。</summary>
/// <param name="Fraction">0〜1 (2 パスのときは両方を合わせたもの)。</param>
/// <param name="Speed">再生速度に対する速さ (2.0 なら 2 倍速)。分からなければ 0。</param>
/// <param name="Pass">今のパス (1 から)。</param>
public readonly record struct ConvertProgress(double Fraction, double Speed, int Pass, int PassCount);

/// <summary>ffmpeg コマンドを動かして、1 つのファイルを変換する。</summary>
public static class ConvertJob
{
    // 動いている ffmpeg。アプリが終わるときに止める (変換の途中で終了しても、ffmpeg だけが残って動き続けないように)
    private static readonly HashSet<Process> Running = new();

    static ConvertJob()
    {
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            lock (Running)
                foreach (var p in Running)
                    try { p.Kill(true); } catch { }
        };
    }

    /// <summary>
    /// 変換する。失敗したら ConvertException (ffmpeg のエラーの最後の数行を付ける)、取り消したら OperationCanceledException。
    /// どちらのときも、書きかけのファイルは消す。
    /// </summary>
    public static async Task RunAsync(string ffmpegPath, ConvertPlan plan, IProgress<ConvertProgress>? progress, CancellationToken token)
    {
        string? workDir = null;
        try
        {
            if (plan.UsesPassLog)
            {
                // 2 パスの記録ファイルを置く作業フォルダ (x265 の指定は ":" で区切るので、作業フォルダからの相対の名前で渡す)
                workDir = Path.Combine(Path.GetTempPath(), "video-builder-convert-" + Guid.NewGuid().ToString("N")[..8]);
                Directory.CreateDirectory(workDir);
            }
            for (int i = 0; i < plan.Passes.Count; i++)
            {
                int pass = i;
                var report = progress == null ? null : new Progress<(double Fraction, double Speed)>(v =>
                    progress.Report(new ConvertProgress((pass + v.Fraction) / plan.Passes.Count, v.Speed, pass + 1, plan.Passes.Count)));
                await RunPassAsync(ffmpegPath, plan.Passes[i], plan.Duration, workDir, report, token);
            }
            token.ThrowIfCancellationRequested();
            if (!File.Exists(plan.TempOutput)) throw new ConvertException("出力ファイルができませんでした");
            File.Move(plan.TempOutput, plan.Output, overwrite: true);
            progress?.Report(new ConvertProgress(1, 0, plan.Passes.Count, plan.Passes.Count));
        }
        catch
        {
            TryDelete(plan.TempOutput);
            throw;
        }
        finally
        {
            if (workDir != null) try { Directory.Delete(workDir, true); } catch { }
        }
    }

    private static async Task RunPassAsync(string ffmpegPath, IReadOnlyList<string> args, double duration, string? workDir, IProgress<(double, double)>? progress, CancellationToken token)
    {
        var psi = FFmpegTools.StartInfo(ffmpegPath, args);
        if (workDir != null) psi.WorkingDirectory = workDir;
        using var process = new Process { StartInfo = psi };
        try { process.Start(); }
        catch (Exception ex) { throw new ConvertException($"ffmpeg を起動できません: {ex.Message}"); }
        lock (Running) Running.Add(process);
        try { await WaitAsync(process, duration, progress, token); }
        finally { lock (Running) Running.Remove(process); }
    }

    private static async Task WaitAsync(Process process, double duration, IProgress<(double, double)>? progress, CancellationToken token)
    {
        process.StandardInput.Close();

        // エラーの表示用に、標準エラーの最後の数行を残す
        var errors = new Queue<string>();
        var stderr = Task.Run(async () =>
        {
            string? line;
            while ((line = await process.StandardError.ReadLineAsync()) != null)
            {
                if (line.Trim().Length == 0) continue;
                lock (errors) { errors.Enqueue(line.Trim()); while (errors.Count > 8) errors.Dequeue(); }
            }
        });
        var stdout = Task.Run(async () =>
        {
            var parser = new ProgressParser(duration);
            string? line;
            while ((line = await process.StandardOutput.ReadLineAsync()) != null)
                if (parser.Feed(line) is { } p) progress?.Report(p);
        });

        using (token.Register(() => { try { process.Kill(true); } catch { } }))
        {
            await process.WaitForExitAsync(CancellationToken.None);
            await Task.WhenAll(stdout, stderr);
        }
        token.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            string detail;
            lock (errors) detail = string.Join("\n", errors);
            throw new ConvertException(detail.Length > 0 ? detail : $"ffmpeg が失敗しました (終了コード {process.ExitCode})");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}

/// <summary>ffmpeg の -progress pipe:1 の出力 (key=value が 1 行ずつ、progress=continue で 1 回分) を読む。</summary>
internal sealed class ProgressParser(double duration)
{
    private double _time, _speed;

    /// <summary>1 行を読む。1 回分がそろったら (割合, 速さ) を返す。</summary>
    public (double Fraction, double Speed)? Feed(string line)
    {
        int eq = line.IndexOf('=');
        if (eq <= 0) return null;
        var key = line[..eq].Trim();
        var value = line[(eq + 1)..].Trim();
        switch (key)
        {
            // out_time_us・out_time_ms はどちらもマイクロ秒 (ffmpeg の歴史的な事情)
            case "out_time_us" or "out_time_ms":
                if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var us) && us >= 0) _time = us / 1_000_000.0;
                break;
            case "speed":
                _speed = double.TryParse(value.TrimEnd('x'), NumberStyles.Float, CultureInfo.InvariantCulture, out var sp) ? sp : 0;
                break;
            case "progress":
                double fraction = value == "end" ? 1 : duration > 0 ? Math.Clamp(_time / duration, 0, 1) : 0;
                return (fraction, _speed);
        }
        return null;
    }
}
