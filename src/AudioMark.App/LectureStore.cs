using System.IO;
using System.Text.Json;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Где на этом компьютере лежат лекции, из которых нарезали отрезки. В сам файл .amtrack путь не пишется: его видели бы
/// слушатели. Поэтому редактор запоминает у себя, какой файл и какой проект относятся к лекции с таким названием.
/// </summary>
public static class LectureStore
{
    private const int Limit = 500;
    private static readonly string[] MediaExt = [".m4a", ".mp3", ".wav", ".flac", ".mp4", ".mkv", ".webm", ".opus", ".ogg", ".aac", ".m4b", ".mka"];
    private sealed record Entry(string Title, string? Media, string? Project);

    private static string FilePath => Path.Combine(AppSettings.Dir, "lectures.json");

    private static List<Entry> Load()
    {
        try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath)) ?? [] : []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    public static void Remember(Document doc) => Remember(doc.Title, doc.Audio.Info.Path, doc.ProjectPath);

    public static void Remember(string title, string media, string? project)
    {
        var all = Load();
        project ??= all.FirstOrDefault(e => e.Title == title && Same(e.Media, media))?.Project;
        all.RemoveAll(e => e.Title == title && Same(e.Media, media));
        all.Insert(0, new Entry(title, media, project));
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(all.Take(Limit), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* лекцию можно будет указать вручную */ }
    }

    private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>Существующие файлы, похожие на исходную лекцию отрезка, — от самых вероятных. Подходит ли звук, проверяет TrackFile.</summary>
    public static IEnumerable<(string Media, EffectSettings? Effects)> Candidates(string lecture, string trackPath)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Load().Where(e => e.Title == lecture))
        {
            if (e.Project is not null && FromProject(e.Project) is { } p && seen.Add(p.Media)) yield return (p.Media, p.Effects);
            else if (e.Media is not null && File.Exists(e.Media) && seen.Add(e.Media)) yield return (e.Media, null);
        }
        // лекции, открытые прежними версиями программы
        foreach (var path in App.Settings.Recent.Where(File.Exists))
        {
            if (Path.GetExtension(path).Equals(Document.ProjectExtension, StringComparison.OrdinalIgnoreCase))
            {
                if (FromProject(path) is { } p && p.Title == lecture && seen.Add(p.Media)) yield return (p.Media, p.Effects);
            }
            else if (Path.GetFileNameWithoutExtension(path) == lecture && seen.Add(path)) yield return (path, null);
        }
        // файл с тем же названием рядом с отрезком или там, где обычно лежат лекции
        string name = FileNaming.Sanitize(lecture);
        string? near = Path.GetDirectoryName(trackPath);
        foreach (var dir in new[] { near, near is null ? null : Path.GetDirectoryName(near), App.Settings.LastOpenDir, App.Settings.YoutubeDir }.OfType<string>().Where(Directory.Exists).Distinct())
            foreach (var ext in MediaExt)
                if (Path.Combine(dir, name + ext) is var file && File.Exists(file) && seen.Add(file)) yield return (file, null);
    }

    /// <summary>Звуковой файл, на который ссылается проект (он мог переехать вместе с проектом).</summary>
    public static (string Media, string Title, EffectSettings? Effects)? FromProject(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var data = ProjectData.Load(path);
            var near = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(data.SourcePath));
            string? media = File.Exists(data.SourcePath) ? data.SourcePath : File.Exists(near) ? near : null;
            return media is null ? null : (media, data.Title, data.Effects);
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }
}
