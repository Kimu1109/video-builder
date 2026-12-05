using System.IO.Compression;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace VideoBuilder.Core;

/// <summary>
/// プロジェクトファイル (.vbproj) の読み書き。ZIP の中に project.json と meta.json を入れる。
/// </summary>
public static class ProjectSerializer
{
    public const string Extension = ".vbproj";

    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // 字下げなしで書く (大きなプロジェクトで、保存の時間とファイルの大きさが 3〜4 割減る)
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static string ToJson(Project project) => JsonSerializer.Serialize(project, Options);

    public static Project FromJson(string json)
    {
        var p = JsonSerializer.Deserialize<Project>(json, Options) ?? throw new InvalidDataException("project.json が空です");
        if (p.FormatVersion > Project.CurrentFormatVersion)
            throw new InvalidDataException($"このプロジェクトは新しいバージョン (形式 {p.FormatVersion}) で作られています");
        if (p.Scenes.Count == 0) p.Scenes.Add(new Scene());
        foreach (var s in p.Scenes)
        foreach (var o in s.Objects)
        foreach (var e in o.Effects)
        {
            // 新しいバージョンで増えたパラメータを、既定値で補う
            if (EffectRegistry.Exists(e.DefinitionId))
            {
                foreach (var d in e.Definition.Params)
                {
                    if (d.Kind == ParamKind.Track) { if (!e.Tracks.ContainsKey(d.Key)) e.Tracks[d.Key] = new AnimatedValue(d.Default, o.Sections); }
                    // 選択・チェックなども補う (新しく作ったオブジェクトと同じ内容になり、ストーリーボードとの比較がずれない)
                    else if (!e.Values.ContainsKey(d.Key))
                        e.Values[d.Key] = d.Kind is ParamKind.Check or ParamKind.Choice ? ((int)d.Default).ToString(System.Globalization.CultureInfo.InvariantCulture) : d.DefaultText;
                }
            }
            foreach (var v in e.Tracks.Values) v.EnsureSections(o.Sections);
        }
        return p;
    }

    /// <summary>オブジェクトの並びを JSON にする (エイリアス用)。</summary>
    public static string ObjectsToJson(IEnumerable<TimelineObject> objects) => JsonSerializer.Serialize(objects.ToList(), Options);

    public static List<TimelineObject> ObjectsFromJson(string json)
    {
        var list = JsonSerializer.Deserialize<List<TimelineObject>>(json, Options) ?? new List<TimelineObject>();
        // プロジェクトと同じ補正をかけるため、仮のプロジェクトに入れて読み直す
        var p = new Project();
        p.Root.Objects.AddRange(list);
        return FromJson(ToJson(p)).Root.Objects;
    }

    public static void Save(Project project, string path)
    {
        // 渡されたプロジェクトは書き換えない (編集中のものや、画面と共有している複製が渡される)。
        // 素材の相対パスの表は、保存するものにだけ入れる
        var toSave = project.WithMediaPaths(ProjectMedia.RelativePaths(project, path));
        SafeFile.Write(path, fs =>
        {
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create, leaveOpen: true);
            WriteEntry(zip, "project.json", ToJson(toSave));
            WriteEntry(zip, "meta.json", JsonSerializer.Serialize(new { app = "video-builder", formatVersion = project.FormatVersion, savedAt = DateTime.UtcNow }, Options));
        });
    }

    public static Project Load(string path)
    {
        using var fs = File.OpenRead(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);
        var entry = zip.GetEntry("project.json") ?? throw new InvalidDataException("project.json が見つかりません");
        using var reader = new StreamReader(entry.Open());
        var project = FromJson(reader.ReadToEnd());
        ProjectMedia.ResolveMovedFiles(project, path);
        return project;
    }

    private static void WriteEntry(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(entry.Open());
        w.Write(content);
    }
}
