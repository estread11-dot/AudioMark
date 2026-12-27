using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioMark.Core;

/// <summary>Фраза отрезка со временем от начала файла, секунды.</summary>
/// <param name="Words">Время каждого слова от начала файла, если оно известно.</param>
public sealed record TrackCue(double Start, double End, string Text, IReadOnlyList<TrackWord>? Words = null)
{
    /// <summary>
    /// Слова фразы со временем. Если точного времени нет, оно распределяется по длине слов —
    /// подсветка тогда приблизительная, но всё равно идёт по словам.
    /// </summary>
    public IReadOnlyList<TrackWord> WordsOrEstimate()
    {
        if (Words is { Count: > 0 }) return Words;
        var parts = Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<TrackWord>(parts.Length);
        double total = Math.Max(1, parts.Sum(p => p.Length + 1)), acc = 0, dur = Math.Max(0.05, End - Start);
        foreach (var p in parts)
        {
            list.Add(new TrackWord(Start + dur * acc / total, p));
            acc += p.Length + 1;
        }
        return list;
    }
}

public sealed record TrackWord(double Time, string Text);

/// <summary>Экспортированный отрезок в библиотеке плеера.</summary>
public sealed class TrackItem
{
    public string Title { get; set; } = "";
    public string Lecture { get; set; } = "";
    /// <summary>«00:47:11–00:48:25» — время в оригинальной лекции (может быть несколько диапазонов).</summary>
    public string Range { get; set; } = "";
    public double DurationSec { get; set; }
    /// <summary>Путь к звуковому файлу; для пакета — путь к ZIP, а имя файла внутри — в <see cref="ZipEntry"/>.</summary>
    public string AudioPath { get; set; } = "";
    /// <summary>Все файлы отрезка на диске (пакет или звук с текстом) — их забирает синхронизация.</summary>
    public List<string> Files { get; set; } = new();
    public string? ZipEntry { get; set; }
    /// <summary>Файл закрыт паролем, который ещё не введён: известно только имя файла.</summary>
    public bool Locked { get; set; }
    public string? YoutubeUrl { get; set; }
    /// <summary>Секунда оригинального ролика, с которой начинается отрезок; null — неизвестно или отрезок составной.</summary>
    public double? SourceStartSec { get; set; }
    public List<TrackCue> Cues { get; set; } = new();
    /// <summary>Текст без таймкодов (когда рядом нет субтитров) — по строке на реплику.</summary>
    public List<string> Lines { get; set; } = new();
    public DateTime Modified { get; set; }
    /// <summary>Постоянный номер отрезка: не меняется, когда файл переименовывают и правят. У файлов прежних версий его нет.</summary>
    public string? Id { get; set; }
    /// <summary>Дата выпуска лекции, записанная в файле; null — файл сделан прежней версией.</summary>
    public DateOnly? Released { get; set; }
    /// <summary>День в календаре плеера: дата из файла, иначе дата в названии лекции, иначе день создания файла.</summary>
    public DateOnly Day => Released ?? ReleaseDate.InText(Lecture) ?? ReleaseDate.InText(Title) ?? DateOnly.FromDateTime(Modified);
    public bool HasTimings => Cues.Count > 0;
    /// <summary>У отрезка есть точное время слов (а не только фраз).</summary>
    public bool HasWordTimings => Cues.Count > 0 && Cues.Count(c => c.Words is { Count: > 0 }) * 2 >= Cues.Count;
    public string FullText => HasTimings ? string.Join(" ", Cues.Select(c => c.Text)) : string.Join(" ", Lines);

    /// <summary>Ссылка на YouTube для момента внутри отрезка (секунды от начала файла).</summary>
    public string? LinkAt(double positionSec) =>
        SourceStartSec is double s ? YoutubeLink.At(YoutubeUrl, s + Math.Max(0, positionSec)) : YoutubeUrl;
}

/// <summary>
/// Библиотека плеера: находит в папках отрезки, экспортированные AudioMark, — пары «звук + TXT»
/// с одинаковым именем (звук и текст могут лежать в разных папках) и ZIP-пакеты с track.json.
/// </summary>
public static partial class TrackLibrary
{
    private static readonly string[] AudioExt = [".m4a", ".mp3", ".flac", ".wav"];
    private const string ReviewMark = "  [реплика на границе монтажа — проверьте текст]";

    [GeneratedRegex(@"[?&]t=(\d+)")]
    private static partial Regex TimeRx();

    public static List<TrackItem> Scan(IEnumerable<string> folders)
    {
        var files = new List<string>();
        foreach (var folder in folders.Where(Directory.Exists).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try { files.AddRange(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* недоступная папка пропускается */ }
        }
        files = files.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        // текстовые спутники ищутся по имени во всех папках библиотеки: «Аудио» и «Текст» обычно разные папки
        var byStem = files.Where(f => Path.GetExtension(f).ToLowerInvariant() is ".txt" or ".vtt" or ".srt")
            .GroupBy(f => Path.GetFileNameWithoutExtension(f), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        var result = new List<TrackItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var zip in files.Where(f => TrackPackage.IsPackage(f) || Path.GetExtension(f).Equals(".zip", StringComparison.OrdinalIgnoreCase)))
        {
            if (TryReadPackage(zip) is { } t) { t.Files = [zip]; result.Add(t); seen.Add(Path.GetFileNameWithoutExtension(zip)); }
        }
        foreach (var audio in files.Where(f => AudioExt.Contains(Path.GetExtension(f).ToLowerInvariant())))
        {
            string stem = Path.GetFileNameWithoutExtension(audio);
            if (seen.Contains(stem)) continue; // тот же отрезок уже взят из пакета
            byStem.TryGetValue(stem, out var mates);
            var txt = mates?.FirstOrDefault(m => m.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
            if (txt is null) continue; // звук без текстового файла AudioMark отрезком не считается
            var item = ParseTxt(File.ReadAllText(txt), stem);
            item.AudioPath = audio;
            item.Modified = File.GetLastWriteTime(audio);
            var sub = mates!.FirstOrDefault(m => m.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase)) ?? mates!.FirstOrDefault(m => m.EndsWith(".srt", StringComparison.OrdinalIgnoreCase));
            if (sub is not null)
            {
                try { item.Cues = SubtitleParser.ParseFile(sub).Select(c => new TrackCue(c.Start, c.End, c.Text, c.Words?.Select(w => new TrackWord(w.Time, w.Text)).ToList())).ToList(); }
                catch (IOException) { /* без таймкодов текст всё равно показывается */ }
            }
            item.Files = sub is null ? [audio, txt] : [audio, txt, sub];
            result.Add(item);
            seen.Add(stem);
        }
        return result.OrderByDescending(t => t.Modified).ToList();
    }

    /// <summary>Разбор текстового файла отрезка: заголовок с названием, диапазоном и ссылкой, затем текст.</summary>
    public static TrackItem ParseTxt(string content, string fallbackTitle)
    {
        var item = new TrackItem { Title = fallbackTitle };
        var lines = content.Replace("\r\n", "\n").TrimStart('\uFEFF').Split('\n');
        int i = 0;
        var ranges = new List<string>();
        for (; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line == "Текст:") { i++; break; }
            if (Value(line, "Исходная лекция:") is { } l) item.Lecture = l;
            else if (Value(line, "Фрагмент:") is { } f) item.Title = f;
            else if (Value(line, "Дата выпуска:") is { } day) item.Released = ReleaseDate.InText(day);
            else if (Value(line, "Исходный диапазон:") is { } r) ranges.Add(r);
            else if (Value(line, "Ссылка на YouTube:") is { } u) item.YoutubeUrl = u;
            else if (Value(line, "Длительность:") is { } d && TimeFmt.TryParse(d, out double sec)) item.DurationSec = sec;
            else if (Regex.Match(line, @"^\d+\.\s+(\d\d:\d\d:\d\d–\d\d:\d\d:\d\d)(?:.*?—\s*(https?://\S+))?") is { Success: true } m)
            {
                ranges.Add(m.Groups[1].Value);
                if (item.YoutubeUrl is null && m.Groups[2].Success) item.YoutubeUrl = m.Groups[2].Value;
            }
        }
        item.Range = string.Join("; ", ranges);
        for (; i < lines.Length; i++)
        {
            string line = lines[i].Replace(ReviewMark, "").Trim();
            if (line.Length > 0 && line != "(на этом участке нет субтитров)") item.Lines.Add(line);
        }
        if (ranges.Count == 1)
        {
            // начало отрезка в оригинале: из ссылки (?t=…), иначе из диапазона
            if (item.YoutubeUrl is not null && TimeRx().Match(item.YoutubeUrl) is { Success: true } tm) item.SourceStartSec = double.Parse(tm.Groups[1].Value);
            else if (TimeFmt.TryParse(ranges[0].Split('–')[0], out double start)) item.SourceStartSec = start;
        }
        return item;

        static string? Value(string line, string prefix) => line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..].Trim() : null;
    }

    /// <summary>ZIP-пакет AudioMark: звук, текст и track.json с таймкодами реплик.</summary>
    public static TrackItem? TryReadPackage(string zipPath)
    {
        try
        {
            bool protectedFile = TrackPackage.IsPackage(zipPath);
            using var zip = protectedFile ? null : ZipFile.OpenRead(zipPath);
            string json;
            if (protectedFile) json = TrackPackage.ReadMeta(zipPath);
            else
            {
                var entry = zip!.GetEntry("track.json");
                if (entry is null) return null;
                using var reader = new StreamReader(entry.Open());
                json = reader.ReadToEnd();
            }
            var item = FromTrackJson(json, Path.GetFileNameWithoutExtension(zipPath));
            if (item is null) return null;
            if (zip is not null && zip.GetEntry(item.ZipEntry!) is null) return null;
            item.AudioPath = zipPath;
            item.Modified = File.GetLastWriteTime(zipPath);
            return item;
        }
        catch (TrackLockedException)
        {
            return LockedItem(zipPath, File.GetLastWriteTime(zipPath));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or KeyNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Отрезок, для которого нужен пароль: в списке он виден по имени файла.</summary>
    public static TrackItem LockedItem(string path, DateTime modified) =>
        new() { Title = Path.GetFileNameWithoutExtension(path), AudioPath = path, Modified = modified, Locked = true };

    /// <summary>Отрезок из описания track.json (без привязки к файлу: путь к звуку задаёт вызывающий).</summary>
    public static TrackItem? FromTrackJson(string json, string fallbackTitle)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("format", out var fmt) || fmt.GetString() != "AudioMark.Track") return null;
            string audio = root.GetProperty("audio").GetString() ?? "";
            var item = new TrackItem
            {
                Title = S(root, "title") ?? fallbackTitle,
                Lecture = S(root, "lecture") ?? "",
                Released = ReleaseDate.FromMeta(S(root, "released")),
                Id = S(root, "id"),
                DurationSec = root.TryGetProperty("durationSec", out var d) ? d.GetDouble() : 0,
                ZipEntry = audio,
                YoutubeUrl = S(root, "youtubeUrl")
            };
            if (root.TryGetProperty("sourceRanges", out var ranges))
            {
                var list = ranges.EnumerateArray().ToList();
                item.Range = string.Join("; ", list.Select(r => $"{S(r, "start")}–{S(r, "end")}"));
                if (list.Count == 1) item.SourceStartSec = list[0].GetProperty("startSec").GetDouble();
            }
            if (root.TryGetProperty("cues", out var cues))
                foreach (var c in cues.EnumerateArray())
                {
                    List<TrackWord>? words = null;
                    if (c.TryGetProperty("words", out var ws) && ws.ValueKind == JsonValueKind.Array)
                        words = ws.EnumerateArray().Select(w => new TrackWord(w.GetProperty("t").GetDouble(), S(w, "text") ?? "")).ToList();
                    item.Cues.Add(new TrackCue(c.GetProperty("startSec").GetDouble(), c.GetProperty("endSec").GetDouble(), S(c, "text") ?? "", words is { Count: > 0 } ? words : null));
                }
            return item;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return null;
        }

        static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    }

    /// <summary>Достаёт звук из пакета во временную папку плеера (один раз) и возвращает путь к файлу.</summary>
    public static string ResolveAudio(TrackItem item, string cacheDir)
    {
        if (item.Locked) throw new TrackLockedException();
        if (item.ZipEntry is null) return item.AudioPath;
        var fi = new FileInfo(item.AudioPath);
        string key = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes($"{fi.FullName}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}")), 0, 6);
        string target = Path.Combine(cacheDir, key + Path.GetExtension(item.ZipEntry));
        if (File.Exists(target)) return target;
        Directory.CreateDirectory(cacheDir);
        if (TrackPackage.IsPackage(item.AudioPath)) TrackPackage.ExtractAudio(item.AudioPath, target + ".part");
        else
        {
            using var zip = ZipFile.OpenRead(item.AudioPath);
            zip.GetEntry(item.ZipEntry)!.ExtractToFile(target + ".part", true);
        }
        File.Move(target + ".part", target, true);
        return target;
    }

    /// <summary>Поиск по названию, лекции и тексту; «ё» и «е» не различаются.</summary>
    public static bool Matches(TrackItem t, string query)
    {
        static string N(string s) => s.ToLowerInvariant().Replace('ё', 'е');
        var words = N(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return true;
        string hay = N(t.Title + " " + t.Lecture + " " + t.FullText);
        return words.All(hay.Contains);
    }
}
