using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AudioMark.Core;

/// <summary>
/// Готовый файл отрезка (.amtrack), открытый для правки: можно подрезать начало и конец, исправить текст и название и
/// сохранить обратно. Звук не кодируется заново, а пароль, которым файл закрыт, остаётся прежним.
/// </summary>
public sealed class TrackFile : IDisposable
{
    private const string WorkPrefix = "track-";
    private readonly JsonObject _meta;
    private readonly List<(double Start, double End)> _ranges;
    private readonly string _dir, _audio;

    public string Path { get; }
    public string Title { get; }
    public string Lecture { get; }
    /// <summary>Ключ из пароля файла; null — файл без пароля.</summary>
    public TrackKey? Key { get; }
    /// <summary>Звук и текст отрезка в том же виде, в каком редактор держит лекцию.</summary>
    public Document Doc { get; }
    public string? SourceUrl { get; }
    /// <summary>Отрезок сохранён под новым именем, но прежний файл удалить не вышло.</summary>
    public bool OldFileKept { get; private set; }

    private TrackFile(string path, JsonObject meta, TrackKey? key, string dir, string audio, LoadedAudio loaded)
    {
        Path = path;
        _meta = meta;
        Key = key;
        _dir = dir;
        _audio = audio;
        Title = (string?)meta["title"] ?? System.IO.Path.GetFileNameWithoutExtension(path);
        Lecture = (string?)meta["lecture"] ?? "";
        SourceUrl = (string?)meta["sourceUrl"] ?? (string?)meta["youtubeUrl"];
        _ranges = (meta["sourceRanges"] as JsonArray)?.Select(r => ((double)r!["startSec"]!, (double)r["endSec"]!)).ToList() ?? new();
        long F(double sec) => (long)Math.Round(sec * loaded.Pcm.SampleRate);
        int id = 1;
        var cues = new List<Cue>();
        foreach (var c in meta["cues"] as JsonArray ?? new())
        {
            double start = (double)c!["startSec"]!, end = (double)c["endSec"]!;
            long a = Math.Clamp(F(start), 0, loaded.Pcm.Frames - 1), b = Math.Clamp(F(end), a + 1, loaded.Pcm.Frames);
            var words = (c["words"] as JsonArray)?.Select(w => new CueWord(Math.Clamp(F((double)w!["t"]! - start), 0, b - a - 1), (string?)w["text"] ?? "")).ToList();
            cues.Add(new Cue(id++, a, b, (string?)c["text"] ?? "", false, words is { Count: > 0 } ? words : null));
        }
        Doc = new Document(loaded, EditState.Create(loaded.Pcm.Frames, cues), Lecture.Length > 0 ? Lecture : Title)
        {
            SubtitleKind = Enum.TryParse<SubtitleKind>((string?)meta["subtitles"], out var kind) ? kind : SubtitleKind.None
        };
    }

    /// <exception cref="TrackLockedException">Файл закрыт паролем, которого программа не знает.</exception>
    public static async Task<TrackFile> OpenAsync(string path, IProgress<OpProgress>? progress, CancellationToken ct)
    {
        CleanOld();
        path = System.IO.Path.GetFullPath(path);
        var key = TrackPackage.KeyOf(path);
        var meta = JsonNode.Parse(TrackPackage.ReadMeta(path)) as JsonObject;
        if (meta is null || (string?)meta["format"] != "AudioMark.Track") throw new InvalidDataException("Это не файл отрезка AudioMark.");
        string dir = System.IO.Path.Combine(AudioCache.Root, WorkPrefix + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(dir);
        try
        {
            string audio = System.IO.Path.Combine(dir, "sound" + System.IO.Path.GetExtension((string?)meta["audio"] ?? ".m4a"));
            await Task.Run(() => TrackPackage.ExtractAudio(path, audio), ct).ConfigureAwait(false);
            var loaded = await AudioCache.LoadAsync(audio, progress, ct, dir).ConfigureAwait(false);
            try { return new TrackFile(path, meta, key, dir, audio, loaded); }
            catch { loaded.Dispose(); throw; }
        }
        catch (Exception ex)
        {
            Remove(dir);
            if (ex is InvalidOperationException or FormatException or NullReferenceException) throw new InvalidDataException("Описание отрезка повреждено.");
            throw;
        }
    }

    /// <summary>Время участка [a, b) в оригинальной лекции.</summary>
    public List<SourceRange> Ranges(long a, long b)
    {
        double from = Doc.ToSec(a), to = Doc.ToSec(b), pos = 0;
        if (a <= 0) from = 0;
        if (b >= Doc.State.Length) to = double.MaxValue;
        var list = new List<SourceRange>();
        foreach (var (start, end) in _ranges)
        {
            double s = Math.Max(from, pos), e = Math.Min(to, pos + end - start);
            if (e > s) list.Add(new SourceRange(Doc.ToFrames(start + s - pos), Doc.ToFrames(start + e - pos)));
            pos += end - start;
        }
        return list;
    }

    /// <summary>
    /// Имя файла после правки: название и время в нём меняются вместе с отрезком. Если файл назван по-своему, имя остаётся.
    /// </summary>
    public string TargetPath(string title, long a, long b)
    {
        string stem = System.IO.Path.GetFileNameWithoutExtension(Path), old = FileNaming.Sanitize(Title);
        string bare = System.Text.RegularExpressions.Regex.Replace(stem, @" \[\d\d-\d\d-\d\d–\d\d-\d\d-\d\d(, \d+ уч\.)?\]$", "");
        if (!bare.EndsWith(old, StringComparison.Ordinal)) return Path;
        var ranges = Ranges(a, b);
        string name = bare[..^old.Length] + (bare.Length < stem.Length && ranges.Count > 0 ? FileNaming.BaseName(title, ranges, Doc.SampleRate) : FileNaming.Sanitize(title));
        return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, name + TrackPackage.Extension);
    }

    /// <summary>
    /// Сохраняет участок [a, b) под новым названием вместо прежнего файла. Прежний файл исчезает только после того, как
    /// новый записан и прочитан обратно.
    /// </summary>
    public async Task<string> SaveAsync(long a, long b, string title, CancellationToken ct)
    {
        a = Math.Max(0, a);
        b = Math.Min(Doc.State.Length, b);
        if (b <= a) throw new ExportException("Пустой участок: нечего сохранять.");
        string target = TargetPath(title, a, b), part = target + ".part";
        bool whole = a == 0 && b == Doc.State.Length;
        string sound = whole ? _audio : await TrimAsync(a, b, ct).ConfigureAwait(false);
        string json = BuildMeta(a, b, title);
        try
        {
            await Task.Run(() =>
            {
                TrackPackage.Write(part, json, sound, Key);
                if (TrackPackage.ReadMeta(part) != json) throw new ExportException("Файл отрезка записан с ошибкой.");
                File.Move(part, target, true);
            }, ct).ConfigureAwait(false);
        }
        catch { Exporter.TryDelete(part); throw; }
        if (!target.Equals(Path, StringComparison.OrdinalIgnoreCase))
        {
            try { File.Delete(Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { OldFileKept = true; }
        }
        return target;
    }

    /// <summary>Отрезает лишнее. M4A и MP3 режутся по готовым кускам (точность 0,03 с), без повторного сжатия.</summary>
    private async Task<string> TrimAsync(long a, long b, CancellationToken ct)
    {
        string ext = System.IO.Path.GetExtension(_audio).ToLowerInvariant(), target = System.IO.Path.Combine(_dir, "trimmed" + ext);
        double length = Doc.ToSec(b - a);
        if (ext is ".flac" or ".wav")
        {
            var enc = new EncodeSettings { Format = ext == ".flac" ? AudioFormat.Flac : AudioFormat.Wav, WavBits = Doc.Audio.Info.BitsPerSample is 24 or 32 ? Doc.Audio.Info.BitsPerSample : 16 };
            await Exporter.EncodeAsync(Doc.State, Doc.Pcm, a, b, enc, null, target, null, null, ct).ConfigureAwait(false);
        }
        else
        {
            static string S(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
            var r = await ProcessRunner.RunAsync(Tools.Ffmpeg, ["-y", "-nostdin", "-v", "error", "-ss", S(Doc.ToSec(a)), "-i", _audio, "-t", S(length), "-map", "0:a:0", "-c", "copy",
                .. ext == ".mp3" ? new[] { "-f", "mp3" } : ["-movflags", "+faststart", "-f", "ipod"], target], ct).ConfigureAwait(false);
            if (r.ExitCode != 0) throw new ExportException("Не удалось подрезать звук: " + ProcessRunner.LastLines(r.StdErr));
        }
        await Exporter.VerifyAsync(target, length, ct).ConfigureAwait(false);
        return target;
    }

    private string BuildMeta(long a, long b, string title)
    {
        var ranges = Ranges(a, b);
        var made = JsonNode.Parse(TextExport.BuildTrackJson(Lecture, title, (string?)_meta["audio"] ?? "", ranges, Doc.SampleRate, b - a,
            EditEngine.Extract(Doc.State, a, b).Cues, Doc.SubtitleKind, SourceUrl))!.AsObject();
        // всё, чего эта версия не знает, остаётся в файле как было
        var meta = (JsonObject)_meta.DeepClone();
        foreach (var (name, value) in made) meta[name] = value?.DeepClone();
        return meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public void Dispose()
    {
        Doc.Dispose();
        Remove(_dir);
    }

    private static void Remove(string dir)
    {
        try { Directory.Delete(dir, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* уберётся при следующем открытии */ }
    }

    /// <summary>Расшифрованный звук не должен залёживаться: остатки прерванной работы убираются.</summary>
    private static void CleanOld()
    {
        if (!Directory.Exists(AudioCache.Root)) return;
        foreach (var d in Directory.GetDirectories(AudioCache.Root, WorkPrefix + "*"))
            if (Directory.GetCreationTimeUtc(d) < DateTime.UtcNow.AddDays(-1)) Remove(d);
    }
}
