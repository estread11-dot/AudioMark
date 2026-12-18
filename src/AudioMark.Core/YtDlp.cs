using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioMark.Core;

public sealed record YtFormat(string Id, string Ext, string Codec, double AbrKbps, long SizeBytes, string Note)
{
    public override string ToString()
    {
        var size = SizeBytes > 0 ? $", ≈{SizeBytes / 1048576.0:0.#} МБ" : "";
        var abr = AbrKbps > 0 ? $", {AbrKbps:0} кбит/с" : "";
        return $"{Ext.ToUpperInvariant()} · {Codec}{abr}{size}{(Note.Length > 0 ? " · " + Note : "")}";
    }
}

public sealed class YtInfo
{
    public string Url { get; set; } = "";
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Uploader { get; set; } = "";
    public double Duration { get; set; }
    public List<YtFormat> AudioFormats { get; } = new();
    public string? AuthorSubLang { get; set; }
    public string? AutoSubLang { get; set; }
    public bool AutoIsTranslation { get; set; }

    public SubtitleKind BestSubtitleKind =>
        AuthorSubLang is not null ? SubtitleKind.Author :
        AutoSubLang is not null ? (AutoIsTranslation ? SubtitleKind.AutoTranslated : SubtitleKind.Auto) : SubtitleKind.None;

    public string SubtitleSummary => BestSubtitleKind switch
    {
        SubtitleKind.Author => "Русские авторские субтитры — будут загружены",
        SubtitleKind.Auto => "Авторских субтитров нет. Будут загружены АВТОМАТИЧЕСКИЕ русские субтитры (возможны ошибки распознавания)",
        SubtitleKind.AutoTranslated => "Русских субтитров нет. Доступен только АВТОМАТИЧЕСКИЙ ПЕРЕВОД на русский (возможны существенные ошибки)",
        _ => "Русские субтитры недоступны. Звук можно редактировать без текста или импортировать SRT/VTT вручную"
    };
}

public sealed record YtResult(string AudioPath, string? SubtitlePath, SubtitleKind Kind, string? Warning);

/// <summary>Добровольный импорт по ссылке через yt-dlp (только для материалов, которые разрешено скачивать).</summary>
public static partial class YtDlp
{
    [GeneratedRegex(@"AMPROG\s+([\d.]+)%\s*(\S*)")]
    private static partial Regex ProgressRx();

    private static Dictionary<string, string> Env => new() { ["PYTHONIOENCODING"] = "utf-8", ["PYTHONUTF8"] = "1", ["PATH"] = SafePath() };

    /// <summary>
    /// PATH для yt-dlp без проблемных папок. yt-dlp просматривает все папки из PATH и падает
    /// (WinError 448), если среди них есть ссылка-переход (junction), созданная другой программой,
    /// поэтому такие, а также несуществующие и недоступные папки исключаются. PATH пользователя не изменяется.
    /// </summary>
    public static string SafePath()
    {
        var keep = new List<string>();
        try { keep.Add(Path.GetDirectoryName(Tools.Ffmpeg)!); } catch (FileNotFoundException) { /* без FFmpeg */ }
        foreach (var raw in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var dir = raw.Trim().Trim('"');
            try
            {
                var di = new DirectoryInfo(dir);
                if (!di.Exists || HasReparsePoint(di)) continue;
                using var e = di.EnumerateFileSystemInfos().GetEnumerator();
                e.MoveNext(); // проверка доступности
                if (!keep.Contains(di.FullName, StringComparer.OrdinalIgnoreCase)) keep.Add(di.FullName);
            }
            catch { /* недоступная или некорректная папка — пропускаем */ }
        }
        return string.Join(Path.PathSeparator, keep);
    }

    private static bool HasReparsePoint(DirectoryInfo di)
    {
        for (var d = di; d is not null; d = d.Parent)
            if (d.Attributes.HasFlag(FileAttributes.ReparsePoint)) return true;
        return false;
    }

    private static string Exe => Tools.YtDlp ?? throw new FileNotFoundException(
        "Не найден yt-dlp.exe. Положите yt-dlp.exe в папку tools рядом с AudioMark.exe или установите yt-dlp так, чтобы он был доступен в PATH.");

    public static bool IsAvailable => Tools.YtDlp is not null;

    public static async Task<YtInfo> FetchInfoAsync(string url, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(Exe, ["-J", "--no-playlist", "--no-warnings", "--encoding", "utf-8", url], ct, env: Env).ConfigureAwait(false);
        if (r.ExitCode != 0 || r.StdOut.Length == 0)
            throw new InvalidOperationException("yt-dlp не смог получить сведения по ссылке:\n" + ProcessRunner.LastLines(r.StdErr, 4));
        using var doc = JsonDocument.Parse(r.StdOut);
        var root = doc.RootElement;
        var info = new YtInfo
        {
            Url = url,
            Id = S(root, "id") ?? "",
            Title = S(root, "title") ?? "Без названия",
            Uploader = S(root, "uploader") ?? S(root, "channel") ?? "",
            Duration = D(root, "duration")
        };
        if (root.TryGetProperty("formats", out var formats) && formats.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in formats.EnumerateArray())
            {
                var acodec = S(f, "acodec") ?? "none";
                var vcodec = S(f, "vcodec") ?? "none";
                if (acodec == "none" || vcodec != "none") continue;
                long size = (long)D(f, "filesize");
                if (size <= 0) size = (long)D(f, "filesize_approx");
                var note = S(f, "format_note") ?? "";
                if (S(f, "language") is { Length: > 0 } lang) note = (note + " " + lang).Trim();
                int ch = (int)D(f, "audio_channels");
                if (ch > 2) note = (note + $" · {ch} кан. (объёмный)").Trim(' ', '·');
                info.AudioFormats.Add(new YtFormat(S(f, "format_id") ?? "", S(f, "ext") ?? "", acodec.Split('.')[0], D(f, "abr"), size, note));
            }
        }
        info.AudioFormats.Sort((a, b) =>
        {
            // сначала обычные (моно/стерео, без DRC) дорожки M4A, затем по убыванию битрейта
            // По умолчанию — лучшее качество M4A: обычная (моно/стерео) дорожка AAC с наибольшим битрейтом.
            static int Rank(YtFormat f) => (f.Note.Contains("объёмный") ? 8 : 0) + (f.Note.Contains("DRC") ? 4 : 0) + (f.Ext == "m4a" ? 0 : 2) + (f.Codec == "mp4a" ? 0 : 1);
            int c = Rank(a).CompareTo(Rank(b));
            return c != 0 ? c : b.AbrKbps.CompareTo(a.AbrKbps);
        });

        if (root.TryGetProperty("subtitles", out var subs) && subs.ValueKind == JsonValueKind.Object)
            info.AuthorSubLang = PickRu(subs, false);
        if (root.TryGetProperty("automatic_captions", out var auto) && auto.ValueKind == JsonValueKind.Object)
        {
            var orig = auto.EnumerateObject().Select(p => p.Name).FirstOrDefault(n => n.StartsWith("ru", StringComparison.OrdinalIgnoreCase) && n.EndsWith("-orig"));
            var videoLang = S(root, "language") ?? "";
            if (orig is not null) info.AutoSubLang = orig;
            else if (PickRu(auto, true) is { } ru)
            {
                info.AutoSubLang = ru;
                info.AutoIsTranslation = !videoLang.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
            }
        }
        return info;

        static string? PickRu(JsonElement obj, bool exactOnly)
        {
            var names = obj.EnumerateObject().Select(p => p.Name).ToList();
            return names.FirstOrDefault(n => n.Equals("ru", StringComparison.OrdinalIgnoreCase))
                   ?? (exactOnly ? null : names.FirstOrDefault(n => n.StartsWith("ru-", StringComparison.OrdinalIgnoreCase) || n.StartsWith("ru_", StringComparison.OrdinalIgnoreCase)));
        }
        static string? S(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static double D(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
    }

    public static async Task<YtResult> DownloadAsync(YtInfo info, YtFormat format, string rootDir,
        IProgress<OpProgress>? progress, CancellationToken ct)
    {
        var dir = Path.Combine(rootDir, FileNaming.Sanitize(info.Title.Length > 80 ? info.Title[..80] : info.Title) + $" [{info.Id}]");
        Directory.CreateDirectory(dir);
        var stem = FileNaming.Sanitize(info.Title.Length > 100 ? info.Title[..100] : info.Title);
        var args = new List<string>
        {
            "--no-playlist", "-f", format.Id, "--newline", "--no-warnings", "--encoding", "utf-8", "--no-mtime",
            "--ffmpeg-location", Path.GetDirectoryName(Tools.Ffmpeg)!,
            "--progress-template", "download:AMPROG %(progress._percent_str)s %(progress._eta_str)s",
            "-o", Path.Combine(dir, stem.Replace("%", "%%") + ".%(ext)s")
        };
        var kind = info.BestSubtitleKind;
        if (kind == SubtitleKind.Author) args.AddRange(["--write-subs", "--sub-langs", info.AuthorSubLang!, "--sub-format", "vtt/best"]);
        else if (kind != SubtitleKind.None) args.AddRange(["--write-auto-subs", "--sub-langs", info.AutoSubLang!, "--sub-format", "vtt/best"]);
        args.Add(info.Url);

        progress?.Report(new OpProgress(0, "Загрузка звуковой дорожки"));
        var r = await ProcessRunner.RunAsync(Exe, args, ct, onOut: line =>
        {
            var m = ProgressRx().Match(line);
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                var eta = m.Groups[2].Value;
                progress?.Report(new OpProgress(pct / 100.0, "Загрузка звуковой дорожки" + (eta.Length > 0 && eta != "NA" ? $" (осталось {eta})" : "")));
            }
        }, env: Env).ConfigureAwait(false);

        string[] subExt = [".vtt", ".srt", ".srv3", ".json3", ".ttml"];
        var files = Directory.GetFiles(dir, stem + ".*");
        var audio = files.FirstOrDefault(f => !subExt.Contains(Path.GetExtension(f).ToLowerInvariant()) && !f.EndsWith(".part") && !f.EndsWith(".ytdl"));
        if (audio is null)
            throw new InvalidOperationException("Не удалось загрузить звук:\n" + ProcessRunner.LastLines(r.StdErr, 4));
        var sub = files.FirstOrDefault(f => Path.GetExtension(f).ToLowerInvariant() is ".vtt" or ".srt");
        string? warning = null;
        if (sub is null && kind != SubtitleKind.None)
        {
            warning = "Звук загружен, но субтитры получить не удалось: " + ProcessRunner.LastLines(r.StdErr, 2);
            kind = SubtitleKind.None;
        }
        return new YtResult(audio, sub, kind, warning);
    }
}
