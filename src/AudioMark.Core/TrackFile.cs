using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AudioMark.Core;

/// <summary>
/// Готовый файл отрезка (.amtrack), открытый для правки: можно подрезать начало и конец, исправить текст и название и
/// сохранить обратно. Звук не кодируется заново, а пароль, которым файл закрыт, остаётся прежним.
/// Если нашлась исходная лекция, видна она вся, и отрезок можно ещё и удлинить.
/// </summary>
public sealed class TrackFile : IDisposable
{
    private const string WorkPrefix = "track-";
    private readonly JsonObject _meta;
    private readonly List<(double Start, double End)> _ranges;
    private readonly string _dir, _audio;
    private readonly string? _id;

    public string Path { get; }
    public string Title { get; }
    public string Lecture { get; }
    /// <summary>Ключ из пароля файла; null — файл без пароля.</summary>
    public TrackKey? Key { get; }
    /// <summary>Звук и текст отрезка в том же виде, в каком редактор держит лекцию.</summary>
    public Document Doc { get; }
    /// <summary>Исходная лекция целиком; null — не найдена.</summary>
    public Document? Whole { get; private set; }
    /// <summary>То, что показывается и правится: лекция, а если её нет — сам отрезок.</summary>
    public Document View => Whole ?? Doc;
    /// <summary>Границы отрезка в <see cref="View"/>, как они записаны в файле.</summary>
    public (long A, long B) Saved => Whole is null ? (0, Doc.State.Length) : (Whole.ToFrames(_ranges[0].Start), Math.Min(Whole.State.Length, Whole.ToFrames(_ranges[0].End)));
    /// <summary>Отрезок собран из нескольких мест лекции: одним куском его в ней нет.</summary>
    public bool Composite => _ranges.Count != 1;
    /// <summary>Обработка звука из проекта лекции: применяется, если отрезок удлиняют.</summary>
    public EffectSettings? Effects { get; private set; }
    public DateOnly? Released { get; }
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
        // у файла прежней версии номера нет: он выводится так же, как при отправке в группу, пока название лекции и время прежние
        _id = (string?)meta["id"] ?? (TrackLibrary.FromTrackJson(meta.ToJsonString(), Title) is { } known ? Telegram.Publisher.IdOf(known) : null);
        Released = ReleaseDate.FromMeta((string?)meta["released"]) ?? ReleaseDate.InText(Lecture) ?? ReleaseDate.InText(Title) ?? DateOnly.FromDateTime(File.GetLastWriteTime(path));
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

    /// <summary>
    /// Подключает исходную лекцию. Она подходит, только если на записанном в файле месте звучит то же самое, — иначе
    /// можно было бы удлинить отрезок звуком из другой записи.
    /// </summary>
    public async Task<bool> AttachAsync(string mediaPath, EffectSettings? effects, IProgress<OpProgress>? progress, CancellationToken ct)
    {
        if (Composite || Whole is not null) return false;
        var loaded = await AudioCache.LoadAsync(mediaPath, progress, ct).ConfigureAwait(false);
        long start = (long)Math.Round(_ranges[0].Start * loaded.Pcm.SampleRate);
        if (!await Task.Run(() => SoundsSame(Doc.Pcm, loaded.Pcm, start), ct).ConfigureAwait(false)) { loaded.Dispose(); return false; }
        double k = (double)loaded.Pcm.SampleRate / Doc.SampleRate;
        long F(long frames) => (long)Math.Round(frames * k);
        long last = loaded.Pcm.Frames;
        var cues = Doc.State.Cues.Select(c => c with
        {
            Start = Math.Min(last - 1, start + F(c.Start)), End = Math.Min(last, start + F(c.End)),
            Words = c.Words?.Select(w => w with { Offset = F(w.Offset) }).ToList()
        }).Where(c => c.End > c.Start);
        Whole = new Document(loaded, EditState.Create(loaded.Pcm.Frames, cues), Doc.Title) { SubtitleKind = Doc.SubtitleKind };
        Effects = effects is { Any: true } ? effects : null;
        return true;
    }

    /// <summary>Совпадает ли громкость отрезка и лекции на этом месте (обработка и сжатие совпадению не мешают).</summary>
    private static bool SoundsSame(PcmSource clip, PcmSource whole, long start)
    {
        const double step = 0.05;
        int n = (int)Math.Min(1200, clip.Duration / step) - 1;
        if (n < 10 || start < 0 || start + (long)(n * step * whole.SampleRate) > whole.Frames) return false;
        var x = new double[n];
        var y = new double[n];
        for (int i = 0; i < n; i++)
        {
            x[i] = clip.PeakAbs((long)(i * step * clip.SampleRate), (long)((i + 1) * step * clip.SampleRate));
            y[i] = whole.PeakAbs(start + (long)(i * step * whole.SampleRate), start + (long)((i + 1) * step * whole.SampleRate));
        }
        double mx = x.Average(), my = y.Average(), xy = 0, xx = 0, yy = 0;
        for (int i = 0; i < n; i++) { xy += (x[i] - mx) * (y[i] - my); xx += (x[i] - mx) * (x[i] - mx); yy += (y[i] - my) * (y[i] - my); }
        return xy > 0.8 * Math.Sqrt(xx * yy) && xx > 0;
    }

    /// <summary>Время участка [a, b) в оригинальной лекции. Границы — в <see cref="View"/>.</summary>
    public List<SourceRange> Ranges(long a, long b)
    {
        if (Whole is not null) return [new SourceRange(a, b)];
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
        string name = bare[..^old.Length] + (bare.Length < stem.Length && ranges.Count > 0 ? FileNaming.BaseName(title, ranges, View.SampleRate) : FileNaming.Sanitize(title));
        return System.IO.Path.Combine(System.IO.Path.GetDirectoryName(Path)!, name + TrackPackage.Extension);
    }

    /// <summary>
    /// Сохраняет участок [a, b) под новым названием вместо прежнего файла. Прежний файл исчезает только после того, как
    /// новый записан и прочитан обратно.
    /// </summary>
    public async Task<string> SaveAsync(long a, long b, string title, CancellationToken ct, DateOnly? released = null)
    {
        a = Math.Max(0, a);
        b = Math.Min(View.State.Length, b);
        if (b <= a) throw new ExportException("Пустой участок: нечего сохранять.");
        string target = TargetPath(title, a, b), part = target + ".part";
        string sound = (a, b) == Saved ? _audio : await SoundAsync(a, b, ct).ConfigureAwait(false);
        string json = BuildMeta(a, b, title, released ?? Released);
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

    /// <summary>Звук участка: укороченный отрезок вырезается из готового файла без потерь, удлинённый кодируется из лекции.</summary>
    private async Task<string> SoundAsync(long a, long b, CancellationToken ct)
    {
        if (Whole is null) return await TrimAsync(a, b, ct).ConfigureAwait(false);
        double k = (double)Doc.SampleRate / Whole.SampleRate;
        long from = (long)Math.Round((a - Saved.A) * k), to = (long)Math.Round((b - Saved.A) * k), slack = Doc.SampleRate / 50;
        if (from >= -slack && to <= Doc.State.Length + slack) return await TrimAsync(Math.Max(0, from), Math.Min(Doc.State.Length, to), ct).ConfigureAwait(false);

        // формат и качество — как у прежнего файла
        var info = Doc.Audio.Info;
        int kbps = (int)(info.BitRate / 1000);
        static int Up(int v, params int[] options) => options.FirstOrDefault(o => o >= v * 0.95, options[^1]); // измеренное чаще чуть ниже заданного
        string ext = System.IO.Path.GetExtension(_audio).ToLowerInvariant(), target = System.IO.Path.Combine(_dir, "longer" + ext);
        var enc = new EncodeSettings
        {
            Format = ext switch { ".mp3" => AudioFormat.Mp3, ".flac" => AudioFormat.Flac, ".wav" => AudioFormat.Wav, _ => AudioFormat.M4a },
            // хуже обычного для лекций качества не делаем
            AacBitrate = kbps > new EncodeSettings().EffectiveAacBitrate(info.Channels) * 1.05 ? Up(kbps, 64, 80, 96, 128, 160, 192, 256) : 0,
            Mp3Bitrate = Up(kbps, 96, 128, 160, 192, 256, 320), Mp3Vbr = -1,
            WavBits = info.BitsPerSample is 24 or 32 ? info.BitsPerSample : 16,
            Channels = Doc.Pcm.Channels < Whole.Pcm.Channels ? ChannelMode.Mono : ChannelMode.Source
        };
        await Exporter.EncodeAsync(Whole.State, Whole.Pcm, a, b, enc, Effects, target, new AudioTags(Title, Lecture, null), null, ct).ConfigureAwait(false);
        await Exporter.VerifyAsync(target, Whole.ToSec(b - a), ct).ConfigureAwait(false);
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

    private string BuildMeta(long a, long b, string title, DateOnly? released)
    {
        var ranges = Ranges(a, b);
        var made = JsonNode.Parse(TextExport.BuildTrackJson(Lecture, title, (string?)_meta["audio"] ?? "", ranges, View.SampleRate, b - a,
            EditEngine.Extract(View.State, a, b).Cues, View.SubtitleKind, SourceUrl, released, _id))!.AsObject();
        // всё, чего эта версия не знает, остаётся в файле как было
        var meta = (JsonObject)_meta.DeepClone();
        foreach (var (name, value) in made) meta[name] = value?.DeepClone();
        return meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public void Dispose()
    {
        Whole?.Dispose();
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
