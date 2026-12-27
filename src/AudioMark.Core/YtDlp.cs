using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioMark.Core;

public sealed record YtFormat(string Id, string Ext, string Codec, double AbrKbps, long SizeBytes, string Note, string Language = "", bool Original = false)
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
    public DateOnly? Uploaded { get; set; }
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

/// <summary>Ссылка на ролик YouTube с отметкой времени: https://youtu.be/ИД?t=секунды.</summary>
public static partial class YoutubeLink
{
    [GeneratedRegex(@"(?:youtu\.be/|[?&]v=|/shorts/|/live/|/embed/)([A-Za-z0-9_-]{11})(?![A-Za-z0-9_-])")]
    private static partial Regex IdRx();

    /// <summary>Идентификатор ролика из любой формы ссылки YouTube; null — это не ссылка YouTube.</summary>
    public static string? VideoId(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !(url.Contains("youtube.com", StringComparison.OrdinalIgnoreCase) || url.Contains("youtu.be", StringComparison.OrdinalIgnoreCase))) return null;
        var m = IdRx().Match(url);
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>Ссылка, открывающая ролик с указанной секунды оригинальной записи. Секунды округляются вниз, чтобы не срезать начало фразы.</summary>
    public static string? At(string? url, double seconds)
    {
        if (VideoId(url) is not { } id) return null;
        long t = (long)Math.Floor(Math.Max(0, seconds));
        return t > 0 ? $"https://youtu.be/{id}?t={t}" : $"https://youtu.be/{id}";
    }
}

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

    /// <summary>Подсказка к типичным сетевым отказам YouTube.</summary>
    private static string NetworkHint(string stderr)
    {
        bool Has(string t) => stderr.Contains(t, StringComparison.OrdinalIgnoreCase);
        bool auth = CookiesBrowser is not null || CookiesFile is not null;
        if (Has("Could not copy") || Has("database is locked") || Has("DPAPI") || Has("Failed to decrypt") || Has("could not find") && Has("cookies"))
            return "\n\nНе удалось прочитать вход из браузера. Полностью закройте браузер (включая значок в области уведомлений) и повторите. " +
                   "Браузеры на основе Chromium (Brave, Chrome, Edge) в новых версиях защищают свои данные от чтения другими программами — " +
                   "если после закрытия браузера ошибка остаётся, выберите способ «Файл cookies.txt».";
        if (Has("members-only") || Has("Join this channel") || Has("members only"))
            return auth
                ? "\n\nРолик доступен только спонсорам канала, а сохранённый вход доступа не дал. Нажмите «Сменить аккаунт или выйти…» и войдите в тот аккаунт YouTube, у которого есть спонсорство этого канала."
                : "\n\nРолик доступен только спонсорам канала. Выберите выше «Вход в YouTube» → «Аккаунт Google — вход в окне программы» и войдите в аккаунт, у которого есть спонсорство.";
        if (Has("Sign in to confirm") || Has("Private video") || Has("age-restricted") || Has("confirm your age"))
            return auth ? "\n\nYouTube требует вход, а сохранённый вход не подошёл. Нажмите «Сменить аккаунт или выйти…» и войдите заново."
                        : "\n\nYouTube требует вход в аккаунт. Выберите выше «Вход в YouTube» → «Аккаунт Google — вход в окне программы». Если включён VPN, YouTube тоже может требовать вход — попробуйте отключить его.";
        if (Has("429") || Has("403"))
            return "\n\nВозможно, включён VPN: YouTube часто ограничивает адреса VPN-сервисов. Отключите VPN и повторите.";
        return "";
    }

    /// <summary>Вход в YouTube через браузер: имя для yt-dlp (brave, chrome, edge, firefox, opera, vivaldi) или null.</summary>
    public static string? CookiesBrowser { get; set; }

    /// <summary>Вход в YouTube через файл cookies.txt (формат Netscape) или null.</summary>
    public static string? CookiesFile { get; set; }

    /// <summary>
    /// Добавляет к вызову yt-dlp сведения о входе. Данные входа читает сам yt-dlp на этом компьютере
    /// и использует только для запросов к YouTube; AudioMark их не читает, не хранит и никуда не передаёт.
    /// </summary>
    private static List<string> Auth(IEnumerable<string> args)
    {
        var list = new List<string>();
        if (CookiesFile is { Length: > 0 } f && File.Exists(f)) list.AddRange(["--cookies", f]);
        else if (CookiesBrowser is { Length: > 0 } b) list.AddRange(["--cookies-from-browser", b]);
        list.AddRange(args);
        return list;
    }

    public static bool IsAvailable => Tools.YtDlp is not null;

    public static async Task<YtInfo> FetchInfoAsync(string url, CancellationToken ct)
    {
        var r = await ProcessRunner.RunAsync(Exe, Auth(["-J", "--no-playlist", "--no-warnings", "--encoding", "utf-8", url]), ct, env: Env).ConfigureAwait(false);
        if (r.ExitCode != 0 || r.StdOut.Length == 0)
            throw new InvalidOperationException("yt-dlp не смог получить сведения по ссылке:\n" + ProcessRunner.LastLines(r.StdErr, 4) + NetworkHint(r.StdErr));
        using var doc = JsonDocument.Parse(r.StdOut);
        var root = doc.RootElement;
        var info = new YtInfo
        {
            Url = url,
            Id = S(root, "id") ?? "",
            Title = S(root, "title") ?? "Без названия",
            Uploader = S(root, "uploader") ?? S(root, "channel") ?? "",
            Duration = D(root, "duration"),
            Uploaded = DateOnly.TryParseExact(S(root, "release_date") ?? S(root, "upload_date"), "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day) ? day : null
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
                bool original = note.Contains("original", StringComparison.OrdinalIgnoreCase);
                info.AudioFormats.Add(new YtFormat(S(f, "format_id") ?? "", S(f, "ext") ?? "", acodec.Split('.')[0], D(f, "abr"), size, note, S(f, "language") ?? "", original));
            }
        }
        // Оставляем только то, что нужно для лекций: звук в MP4A (M4A), оригинальную (не дублированную) дорожку,
        // обычное стерео/моно без сжатия динамики. Каждый фильтр применяется, только если после него что-то остаётся.
        void Keep(Func<YtFormat, bool> pred)
        {
            if (info.AudioFormats.Any(pred) && !info.AudioFormats.All(pred)) info.AudioFormats.RemoveAll(f => !pred(f));
        }
        Keep(f => f.Ext == "m4a" && f.Codec == "mp4a");
        if (info.AudioFormats.Any(f => f.Original)) Keep(f => f.Original);
        else Keep(f => f.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
        Keep(f => !f.Note.Contains("объёмный"));
        Keep(f => !f.Note.Contains("DRC"));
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

    private static readonly string[] AudioExtensions = [".m4a", ".webm", ".opus", ".mp4", ".mp3", ".ogg", ".aac", ".mka", ".mkv", ".flac", ".wav"];

    /// <summary>
    /// Выбирает скачанную звуковую дорожку среди файлов папки загрузки. Рядом могут лежать проект (.amproj),
    /// расшифровки, ссылка и экспортированные файлы — они звуком не считаются.
    /// </summary>
    public static string? PickAudio(IEnumerable<string> files) =>
        files.Where(f => AudioExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
             .OrderBy(f => Array.IndexOf(AudioExtensions, Path.GetExtension(f).ToLowerInvariant()))
             .FirstOrDefault();

    /// <summary>
    /// Выбирает субтитры, скачанные с YouTube (имя.ru.vtt, имя.ru-orig.vtt…). Собственные расшифровки программы
    /// (имя.parakeet.srt, имя.gigaam.srt) субтитрами YouTube не считаются.
    /// </summary>
    public static string? PickSubtitle(IEnumerable<string> files) =>
        files.FirstOrDefault(f =>
        {
            if (Path.GetExtension(f).ToLowerInvariant() is not (".vtt" or ".srt")) return false;
            string inner = Path.GetExtension(Path.GetFileNameWithoutExtension(f)).ToLowerInvariant();
            return inner is not (".parakeet" or ".gigaam" or ".whisper");
        });

    /// <summary>Ссылка, по которой был загружен файл (сохраняется рядом со звуком), или null.</summary>
    public static string? SavedUrlFor(string audioPath) => SavedLine(audioPath, 0);

    /// <summary>День выхода ролика на YouTube, записанный при загрузке.</summary>
    public static DateOnly? SavedDateFor(string audioPath) => ReleaseDate.FromMeta(SavedLine(audioPath, 1));

    private static string? SavedLine(string audioPath, int index)
    {
        try
        {
            var p = Path.Combine(Path.GetDirectoryName(audioPath)!, Path.GetFileNameWithoutExtension(audioPath) + ".url.txt");
            return File.Exists(p) && File.ReadAllLines(p) is { } lines && lines.Length > index ? lines[index].Trim() : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Загружает только субтитры (без звука) в папку dir под именем stem. До трёх попыток с паузами.
    /// Возвращает путь к файлу или предупреждение с причиной; ограничения YouTube не обходятся.
    /// </summary>
    public static async Task<(string? Path, SubtitleKind Kind, string? Warning)> DownloadSubtitlesAsync(YtInfo info, string dir, string stem,
        IProgress<OpProgress>? progress, CancellationToken ct)
    {
        string? FindSub() => PickSubtitle(Directory.GetFiles(dir, stem + ".*"));
        var kind = info.BestSubtitleKind;
        string? sub = FindSub();
        if (sub is not null || kind == SubtitleKind.None) return (sub, sub is null ? SubtitleKind.None : kind, null);
        bool author = kind == SubtitleKind.Author;
        var langs = new List<string> { author ? info.AuthorSubLang! : info.AutoSubLang! };
        if (!author && langs[0] != "ru") langs.Add("ru");
        string lastErr = "";
        int attempt = 0;
        foreach (var (lang, delay) in new[] { (langs[0], 0), (langs[0], 8), (langs[^1], 15) })
        {
            attempt++;
            progress?.Report(new OpProgress(0.95 + attempt * 0.015, attempt == 1 ? "Загрузка субтитров" : $"Загрузка субтитров: попытка {attempt} из 3"));
            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), ct).ConfigureAwait(false);
            var args = new List<string>
            {
                "--no-playlist", "--no-warnings", "--encoding", "utf-8", "--skip-download",
                author ? "--write-subs" : "--write-auto-subs", "--sub-langs", lang, "--sub-format", "vtt/best", "--sleep-subtitles", "1",
                "-o", System.IO.Path.Combine(dir, stem.Replace("%", "%%") + ".%(ext)s"), info.Url
            };
            var rs = await ProcessRunner.RunAsync(Exe, Auth(args), ct, env: Env).ConfigureAwait(false);
            sub = FindSub();
            if (sub is not null) return (sub, kind, null);
            lastErr = ProcessRunner.LastLines(rs.StdErr, 2);
        }
        bool limited = lastErr.Contains("429");
        string warning = "Субтитры получить не удалось" +
            (limited ? ": YouTube отклонил запрос субтитров (ошибка 429 «слишком много запросов»).\n\nСамая частая причина — включённый VPN: YouTube ограничивает адреса VPN-сервисов. Отключите VPN (или смените сервер) и повторите. Если VPN не используется, подождите некоторое время." : ".") +
            "\n\nЗвук при этом доступен. Чтобы получить текст позже, выберите «Субтитры → Загрузить субтитры по ссылке…» — ссылка сохранена, звук заново не скачивается. " +
            "Готовый SRT/VTT можно подключить через «Субтитры → Импортировать субтитры SRT/VTT»." +
            (lastErr.Length > 0 ? "\n\nСообщение yt-dlp: " + lastErr : "");
        return (null, SubtitleKind.None, warning);
    }

    public static async Task<YtResult> DownloadAsync(YtInfo info, YtFormat format, string rootDir,
        IProgress<OpProgress>? progress, CancellationToken ct, bool withSubtitles = true)
    {
        var dir = Path.Combine(rootDir, FileNaming.Sanitize(info.Title.Length > 80 ? info.Title[..80] : info.Title) + $" [{info.Id}]");
        Directory.CreateDirectory(dir);
        var stem = FileNaming.Sanitize(info.Title.Length > 100 ? info.Title[..100] : info.Title);
        var common = new List<string>
        {
            "--no-playlist", "--newline", "--no-warnings", "--encoding", "utf-8", "--no-mtime",
            "--ffmpeg-location", Path.GetDirectoryName(Tools.Ffmpeg)!,
            "-o", Path.Combine(dir, stem.Replace("%", "%%") + ".%(ext)s")
        };
        string? FindAudio() => PickAudio(Directory.GetFiles(dir, stem + ".*"));
        // Шаг 1: только звук. Сбой при получении субтитров не должен мешать загрузке звука.
        progress?.Report(new OpProgress(0, "Загрузка звуковой дорожки"));
        var audioArgs = new List<string>(common) { "-f", format.Id, "--progress-template", "download:AMPROG %(progress._percent_str)s %(progress._eta_str)s", info.Url };
        var r = await ProcessRunner.RunAsync(Exe, Auth(audioArgs), ct, onOut: line =>
        {
            var m = ProgressRx().Match(line);
            if (m.Success && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct))
            {
                var eta = m.Groups[2].Value;
                progress?.Report(new OpProgress(pct / 100.0 * 0.95, "Загрузка звуковой дорожки" + (eta.Length > 0 && eta != "NA" ? $" (осталось {eta})" : "")));
            }
        }, env: Env).ConfigureAwait(false);
        var audio = FindAudio();
        if (audio is null)
            throw new InvalidOperationException("Не удалось загрузить звук:\n" + ProcessRunner.LastLines(r.StdErr, 4) + NetworkHint(r.StdErr));

        try { await File.WriteAllTextAsync(Path.Combine(dir, stem + ".url.txt"), info.Uploaded is null ? info.Url : info.Url + "\n" + ReleaseDate.ToMeta(info.Uploaded), ct).ConfigureAwait(false); } catch (IOException) { /* не критично */ }

        if (!withSubtitles)
        {
            // субтитры YouTube не нужны: текст отрезков распознаётся в самой программе
            progress?.Report(new OpProgress(1, "Готово"));
            return new YtResult(audio, null, SubtitleKind.None, null);
        }
        // Шаг 2: субтитры отдельно, с повторами (YouTube нередко отвечает «429 Too Many Requests»).
        var (sub, kind, warning) = await DownloadSubtitlesAsync(info, dir, stem, progress, ct).ConfigureAwait(false);
        progress?.Report(new OpProgress(1, "Готово"));
        return new YtResult(audio, sub, kind, warning);
    }
}
