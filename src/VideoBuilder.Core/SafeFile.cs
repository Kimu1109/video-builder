namespace VideoBuilder.Core;

/// <summary>
/// ファイルを安全に書き換える: 一時ファイル (path.tmp) に書き、ディスクへ書き出してから、元のファイルと置き換える。
/// 書いている途中で失敗しても、停電や OS の異常終了が起きても、元のファイルは壊れない
/// (置き換えの前にディスクへ書き出しておかないと、置き換えだけが先に記録されて、中身が空のファイルが残ることがある)。
/// </summary>
public static class SafeFile
{
    /// <summary>
    /// write で path の中身を書く。write に渡すストリームは閉じなくてよい (閉じるときは leaveOpen で包む)。
    /// 失敗したときは一時ファイルを消し、元のファイルはそのまま残す。
    /// </summary>
    public static void Write(string path, Action<Stream> write)
    {
        var tmp = path + ".tmp";
        try
        {
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                write(fs);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* 消せなくても、元の失敗を伝える */ }
            throw;
        }
    }
}
