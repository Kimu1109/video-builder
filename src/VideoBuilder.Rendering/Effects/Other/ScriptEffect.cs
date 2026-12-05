using System.Collections.Concurrent;
using MoonSharp.Interpreter;
using VideoBuilder.Core;

namespace VideoBuilder.Rendering;

/// <summary>
/// スクリプト制御: Lua でオブジェクトの位置・回転・拡大率・不透明度を毎フレーム書き換える。
/// AviUtl のスクリプトと同じ名前 (obj.ox, obj.time など) の一部を使える。ファイルや OS には触れない。
/// </summary>
public sealed class ScriptEffect : IVideoEffect
{
    public string Id => "filter.script";

    /// <summary>1 回の実行で許す命令数。無限ループで描画が止まらないようにする。</summary>
    private const int InstructionLimit = 2_000_000;

    /// <summary>
    /// 1 回の実行で確保してよいメモリ (このスレッドで確保した量の合計)。命令数の上限まで動かしても、
    /// 普通のスクリプトは 100MB に届かない (数値の計算でも MoonSharp が少しずつ確保する)。
    /// </summary>
    internal const long MemoryLimit = 256L * 1024 * 1024;

    /// <summary>
    /// メモリの使用量を確かめる間隔 (命令数)。文字列の連結 (s = s .. s) は 1 回で 2 倍になるので、
    /// 間隔を短くしないと、確かめる前に何 GB も確保されてしまう。短くしても、遅くなるのは 2〜3 割ほど。
    /// </summary>
    private const int CheckInterval = 8;

    /// <summary>string.rep で作れる文字列の長さ。1 回の呼び出しで巨大な文字列を作れないようにする。</summary>
    internal const int MaxRepLength = 16 * 1024 * 1024;

    private sealed class Compiled
    {
        public Script Script = null!;
        public DynValue? Function;
        public Table Obj = null!;
        public string? Error;
    }

    // 描画スレッドごとにコンパイル結果を持つ (プレビューと出力が同時に動いても競合しない)
    [ThreadStatic] private static Dictionary<string, Compiled>? _cache;

    private static readonly ConcurrentDictionary<string, string> Errors = new();

    /// <summary>
    /// 覚えておくエラーの数。オブジェクトを消しても、ここからは消えないので、増え続けないよう上限を決める。
    /// 超えたら全部忘れる (エラーのあるスクリプトは、描くたびに記録し直すので、表示が消えたままにはならない)。
    /// </summary>
    internal const int MaxErrors = 256;

    internal static int ErrorCount => Errors.Count;

    private static void SetError(string objectId, string message)
    {
        if (Errors.Count >= MaxErrors && !Errors.ContainsKey(objectId)) Errors.Clear();
        Errors[objectId] = message;
    }

    /// <summary>オブジェクトのスクリプトで直近に起きたエラー。なければ null。</summary>
    public static string? ErrorOf(string objectId) => Errors.GetValueOrDefault(objectId);

    public Sprite Apply(Sprite s, EffectArgs a)
    {
        if (a.IsFrameBuffer) return s;
        string code = a.Effect.GetString("code");
        if (string.IsNullOrWhiteSpace(code)) { Errors.TryRemove(a.Object.Id, out _); return s; }

        _cache ??= new Dictionary<string, Compiled>();
        if (!_cache.TryGetValue(code, out var c))
        {
            if (_cache.Count > 64) _cache.Clear();
            c = new Compiled { Script = new Script(CoreModules.Preset_HardSandbox) };
            c.Script.Globals.Get("string").Table["rep"] = DynValue.NewCallback(Rep, "rep");
            c.Obj = new Table(c.Script);
            c.Script.Globals["obj"] = c.Obj;
            try { c.Function = c.Script.LoadString(code, null, "script"); }
            catch (InterpreterException ex) { c.Error = ex.DecoratedMessage ?? ex.Message; }
            _cache[code] = c;
        }
        if (c.Function == null) { SetError(a.Object.Id, c.Error ?? "スクリプトを読み込めません"); return s; }

        var ctx = a.Context;
        var p = ctx.Project;
        var o = a.Object;
        var obj = c.Obj;
        var draw = o.Draw;
        double D(string key) => draw?.Eval(key, a.Bounds, ctx.Frame) ?? 0;
        var m = ctx.Modifiers;
        obj["ox"] = m.Ox; obj["oy"] = m.Oy; obj["oz"] = m.Oz;
        obj["rx"] = m.Rx; obj["ry"] = m.Ry; obj["rz"] = m.Rz;
        obj["zoom"] = m.Zoom; obj["alpha"] = m.Alpha;
        obj["x"] = D("x"); obj["y"] = D("y"); obj["z"] = D("z");
        obj["w"] = s.Width; obj["h"] = s.Height;
        obj["frame"] = ctx.Frame - o.Start;
        obj["totalframe"] = o.Length;
        obj["time"] = p.FrameToSeconds(ctx.Frame - o.Start);
        obj["totaltime"] = p.FrameToSeconds(o.Length);
        obj["framerate"] = p.Settings.Fps.Value;
        obj["layer"] = o.Layer + 1;
        obj["screen_w"] = p.Settings.Width; obj["screen_h"] = p.Settings.Height;
        int frame = ctx.Frame;
        obj["rand"] = (Func<double, double, double?, double?, double>)((min, max, seed, f) =>
        {
            // 同じ引数なら同じ値を返す (プレビューと出力で結果が変わらないように)
            unchecked
            {
                uint h = (uint)((long)(seed ?? o.Layer + 1) * 73856093 ^ (long)(f ?? frame) * 19349663);
                h ^= h >> 16; h *= 0x7feb352d; h ^= h >> 15; h *= 0x846ca68b; h ^= h >> 16;
                if (max < min) (min, max) = (max, min);
                return Math.Floor(min + h / (double)uint.MaxValue * (max - min + 1 - 1e-9));
            }
        });

        try
        {
            var co = c.Script.CreateCoroutine(c.Function);
            co.Coroutine.AutoYieldCounter = CheckInterval;
            long allocatedBefore = GC.GetAllocatedBytesForCurrentThread();
            int executed = 0;
            while (true)
            {
                co.Coroutine.Resume();
                if (GC.GetAllocatedBytesForCurrentThread() - allocatedBefore > MemoryLimit)
                {
                    Disable(c, $"メモリを使いすぎるため中断しました ({MemoryLimit / (1024 * 1024)}MB まで)");
                    SetError(o.Id, c.Error!);
                    return s;
                }
                if (co.Coroutine.State != CoroutineState.ForceSuspended) break;
                executed += CheckInterval;
                if (executed >= InstructionLimit)
                {
                    SetError(o.Id, "処理が長すぎるため中断しました (無限ループになっていませんか?)");
                    return s;
                }
            }
            float F(string key, float fallback)
            {
                var v = obj.Get(key);
                return v.Type == DataType.Number && !double.IsNaN(v.Number) && !double.IsInfinity(v.Number) ? (float)v.Number : fallback;
            }
            ctx.Modifiers = new DrawModifiers
            {
                Ox = F("ox", m.Ox), Oy = F("oy", m.Oy), Oz = F("oz", m.Oz),
                Rx = F("rx", m.Rx), Ry = F("ry", m.Ry), Rz = F("rz", m.Rz),
                Zoom = F("zoom", m.Zoom), Alpha = Math.Clamp(F("alpha", m.Alpha), 0, 1),
            };
            Errors.TryRemove(o.Id, out _);
        }
        catch (InterpreterException ex) { SetError(o.Id, ex.DecoratedMessage ?? ex.Message); }
        catch (OutOfMemoryException)
        {
            // 作ろうとした文字列が長すぎた (.NET の上限を超えた) など
            Disable(c, "メモリを使いすぎるため中断しました");
            SetError(o.Id, c.Error!);
        }
        catch (Exception ex) { SetError(o.Id, ex.Message); }
        return s;
    }

    /// <summary>
    /// メモリを使いすぎたスクリプトを、もう実行しないようにする。グローバル変数に残った大きな値を手放すため、
    /// Lua の状態ごと捨てる。コンパイル結果の置き場所には残すので、毎フレーム実行し直すことはない (コードを直せば作り直す)。
    /// </summary>
    private static void Disable(Compiled c, string error)
    {
        c.Function = null;
        c.Error = error;
        c.Script = null!;
        c.Obj = null!;
    }

    /// <summary>string.rep (s, n [, sep])。結果が <see cref="MaxRepLength"/> 文字を超えるときはエラーにする。</summary>
    private static DynValue Rep(ScriptExecutionContext ctx, CallbackArguments args)
    {
        string text = args.AsStringUsingMeta(ctx, 0, "rep");
        double n = args.AsType(1, "rep", DataType.Number, false).Number;
        string sep = args.Count > 2 && !args[2].IsNil() ? args.AsStringUsingMeta(ctx, 2, "rep") : "";
        if (double.IsNaN(n) || n < 1) return DynValue.NewString("");
        double length = text.Length * Math.Floor(n) + sep.Length * (Math.Floor(n) - 1);
        if (length > MaxRepLength)
            throw new ScriptRuntimeException($"string.rep: 結果が長すぎます ({MaxRepLength} 文字まで)");
        int count = (int)n;
        if (sep.Length == 0) return DynValue.NewString(count == 1 ? text : string.Concat(Enumerable.Repeat(text, count)));
        return DynValue.NewString(string.Join(sep, Enumerable.Repeat(text, count)));
    }
}
