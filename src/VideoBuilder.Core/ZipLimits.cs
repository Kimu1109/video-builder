using System.IO.Compression;
using System.Text;

namespace VideoBuilder.Core;

/// <summary>
/// ZIP の中身を、大きさの上限を決めて読む (プロジェクト・テンプレート・dotLottie)。
/// 小さなファイルが展開すると何 GB にもなる ZIP (ZIP 爆弾) を開いても、メモリやディスクを使い切らないようにする。
/// 項目に書かれた大きさ (Length) は偽れるので、実際に展開した量でも確かめる。
/// </summary>
public static class ZipLimits
{
    /// <summary>JSON (project.json・content.json・dotLottie のアニメーション)。大きなプロジェクトでも数十 MB。</summary>
    public const long Json = 256L * 1024 * 1024;
    /// <summary>テンプレートの meta.json と dotLottie の manifest.json。</summary>
    public const long Meta = 1024 * 1024;
    /// <summary>画像 (テンプレートのサムネイル・プレビュー、dotLottie の画像 1 つ)。</summary>
    public const long Image = 64L * 1024 * 1024;
    /// <summary>dotLottie の画像の合計。</summary>
    public const long ImagesTotal = 256L * 1024 * 1024;
    /// <summary>テンプレートに同梱した素材 1 つ (ディスクに取り出す)。</summary>
    public const long Asset = 4L * 1024 * 1024 * 1024;

    /// <summary>entry を開く。max バイトを超えて展開されたら InvalidDataException。</summary>
    public static Stream Open(ZipArchiveEntry entry, long max)
    {
        if (entry.Length > max) throw TooLarge(entry, max);
        return new LimitedStream(entry.Open(), entry, max);
    }

    /// <summary>entry を UTF-8 の文字列として読む。</summary>
    public static string ReadText(ZipArchiveEntry entry, long max)
    {
        using var r = new StreamReader(Open(entry, max), Encoding.UTF8);
        return r.ReadToEnd();
    }

    /// <summary>entry をバイト列として読む。</summary>
    public static byte[] ReadBytes(ZipArchiveEntry entry, long max)
    {
        using var s = Open(entry, max);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static InvalidDataException TooLarge(ZipArchiveEntry entry, long max) =>
        new($"ZIP の中の {entry.FullName} が大きすぎます ({max / (1024 * 1024)}MB まで)");

    /// <summary>読んだ量を数え、上限を超えたら例外にする読み取り専用のストリーム。</summary>
    private sealed class LimitedStream(Stream inner, ZipArchiveEntry entry, long max) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Count(inner.Read(buffer));

        private int Count(int n)
        {
            _read += n;
            if (_read > max) throw TooLarge(entry, max);
            return n;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
