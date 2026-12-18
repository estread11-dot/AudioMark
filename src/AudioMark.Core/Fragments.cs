using System.Text;

namespace AudioMark.Core;

public sealed class TextOptions
{
    public bool Txt { get; set; } = true;
    public bool Srt { get; set; }
    public bool Vtt { get; set; }
    /// <summary>Дополнительно упаковать звук, текст, субтитры и описание в один ZIP-файл.</summary>
    public bool Zip { get; set; }
    public TextOptions Clone() => (TextOptions)MemberwiseClone();
}

public static class FileNaming
{
    public const string Dash = "–"; // короткое тире между началом и концом диапазона

    public static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (char c in name)
            sb.Append(c == ':' ? '-' : Array.IndexOf(Path.GetInvalidFileNameChars(), c) >= 0 ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length > 120) s = s[..120].Trim();
        return s.Length == 0 ? "Без названия" : s;
    }

    /// <summary>«[00-47-11–00-48-25]» — диапазон ОРИГИНАЛЬНОЙ лекции; для составного фрагмента добавляется число участков.</summary>
    public static string RangeSuffix(IReadOnlyList<SourceRange> ranges, int sampleRate)
    {
        if (ranges.Count == 0) return "";
        string a = TimeFmt.FileHms((double)ranges.Min(r => r.Start) / sampleRate);
        string b = TimeFmt.FileHms((double)ranges.Max(r => r.End) / sampleRate);
        return ranges.Count == 1 ? $"[{a}{Dash}{b}]" : $"[{a}{Dash}{b}, {ranges.Count} уч.]";
    }

    public static string BaseName(string name, IReadOnlyList<SourceRange> ranges, int sampleRate) =>
        (Sanitize(name) + " " + RangeSuffix(ranges, sampleRate)).Trim();
}

public static class TextExport
{
    public static string RangeText(SourceRange r, int sampleRate) =>
        $"{TimeFmt.Hms((double)r.Start / sampleRate)}{FileNaming.Dash}{TimeFmt.Hms((double)r.End / sampleRate)}";

    public static string RangesComment(IReadOnlyList<SourceRange> ranges, int sampleRate) =>
        (ranges.Count == 1 ? "Исходный диапазон: " : "Исходные диапазоны: ") + string.Join("; ", ranges.Select(r => RangeText(r, sampleRate)));

    /// <summary>
    /// Машиночитаемое описание трека для будущего плеера: название, исходные диапазоны и реплики
    /// с таймкодами от начала файла (по ним плеер может подсвечивать текст во время звучания).
    /// </summary>
    public static string BuildTrackJson(string lectureTitle, string trackName, string audioFile, IReadOnlyList<SourceRange> ranges,
        int sampleRate, long durationFrames, IEnumerable<Cue> cues, SubtitleKind kind)
    {
        double Sec(long f) => Math.Round((double)f / sampleRate, 3);
        var obj = new
        {
            format = "AudioMark.Track",
            version = 1,
            title = trackName,
            lecture = lectureTitle,
            audio = audioFile,
            durationSec = Sec(durationFrames),
            subtitles = kind.ToString(),
            sourceRanges = ranges.Select(r => new { startSec = Sec(r.Start), endSec = Sec(r.End), start = TimeFmt.Hms((double)r.Start / sampleRate), end = TimeFmt.Hms((double)r.End / sampleRate) }),
            cues = cues.Select(c => new { startSec = Sec(c.Start), endSec = Sec(c.End), text = c.Text })
        };
        return System.Text.Json.JsonSerializer.Serialize(obj, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    public static string BuildTxt(string lectureTitle, string fragmentName, IReadOnlyList<SourceRange> ranges, int sampleRate,
        long durationFrames, IEnumerable<Cue> cues, SubtitleKind kind)
    {
        var sb = new StringBuilder();
        sb.Append("Исходная лекция: ").Append(lectureTitle).Append("\r\n");
        sb.Append("Фрагмент: ").Append(fragmentName).Append("\r\n");
        if (ranges.Count == 1)
            sb.Append("Исходный диапазон: ").Append(RangeText(ranges[0], sampleRate)).Append("\r\n");
        else
        {
            sb.Append($"Исходные диапазоны (фрагмент собран из {ranges.Count} несмежных участков лекции):\r\n");
            for (int i = 0; i < ranges.Count; i++)
                sb.Append($"  {i + 1}. {RangeText(ranges[i], sampleRate)} (длительность {TimeFmt.Hms((double)ranges[i].Length / sampleRate)})\r\n");
        }
        sb.Append("Длительность: ").Append(TimeFmt.Hms((double)durationFrames / sampleRate)).Append("\r\n");
        if (kind is SubtitleKind.Auto) sb.Append("Субтитры: автоматические (возможны ошибки распознавания)\r\n");
        if (kind is SubtitleKind.AutoTranslated) sb.Append("Субтитры: автоматический перевод (возможны ошибки)\r\n");
        sb.Append("\r\nТекст:\r\n");
        var list = cues.ToList();
        if (list.Count == 0) sb.Append("(на этом участке нет субтитров)\r\n");
        foreach (var c in list)
        {
            sb.Append(c.Text);
            if (c.NeedsReview) sb.Append("  [реплика на границе монтажа — проверьте текст]");
            sb.Append("\r\n");
        }
        return sb.ToString();
    }
}

public sealed class SavePlan
{
    public required string DisplayName { get; init; }
    public required string BaseName { get; init; }
    public required string AudioPath { get; init; }
    public required List<(string Path, string Content)> TextFiles { get; init; }
    public required long Start { get; init; }
    public required long End { get; init; }
    public required AudioTags Tags { get; init; }
    /// <summary>Путь к ZIP-пакету (звук + текст + субтитры + track.json) или null.</summary>
    public string? ZipPath { get; init; }
    public List<(string Name, string Content)> ZipEntries { get; init; } = new();
    public IEnumerable<string> AllPaths => TextFiles.Select(t => t.Path).Prepend(AudioPath).Concat(ZipPath is null ? [] : new[] { ZipPath });
    public List<string> ExistingFiles() => AllPaths.Where(File.Exists).ToList();
}

/// <summary>Сохранение пары «аудио + текст» с одинаковой основой имени и привязкой к времени оригинала.</summary>
public static class FragmentSaver
{
    public static SavePlan Plan(EditState state, int sampleRate, long a, long b, string name, string lectureTitle,
        string audioDir, string textDir, EncodeSettings enc, TextOptions text, SubtitleKind kind,
        int? trackNumber = null, int? trackTotal = null, string? filePrefix = null, bool includeRange = true)
    {
        a = Math.Max(0, a);
        b = Math.Min(state.Length, b);
        var ranges = EditEngine.SourceRanges(state, a, b);
        string baseName = (filePrefix ?? "") + (includeRange ? FileNaming.BaseName(name, ranges, sampleRate) : FileNaming.Sanitize(name));
        var clip = EditEngine.Extract(state, a, b);
        var files = new List<(string, string)>();
        if (text.Txt)
            files.Add((Path.Combine(textDir, baseName + ".txt"),
                TextExport.BuildTxt(lectureTitle, name, ranges, sampleRate, b - a, clip.Cues, kind)));
        if (text.Srt) files.Add((Path.Combine(textDir, baseName + ".srt"), SubtitleWriter.Srt(clip.Cues, sampleRate)));
        if (text.Vtt) files.Add((Path.Combine(textDir, baseName + ".vtt"), SubtitleWriter.Vtt(clip.Cues, sampleRate)));
        var zipEntries = new List<(string, string)>();
        if (text.Zip)
        {
            zipEntries.Add((baseName + ".txt", TextExport.BuildTxt(lectureTitle, name, ranges, sampleRate, b - a, clip.Cues, kind)));
            zipEntries.Add((baseName + ".vtt", SubtitleWriter.Vtt(clip.Cues, sampleRate)));
            zipEntries.Add(("track.json", TextExport.BuildTrackJson(lectureTitle, name, baseName + enc.Extension, ranges, sampleRate, b - a, clip.Cues, kind)));
        }
        return new SavePlan
        {
            ZipPath = text.Zip ? Path.Combine(audioDir, baseName + ".zip") : null,
            ZipEntries = zipEntries,
            DisplayName = name,
            BaseName = baseName,
            AudioPath = Path.Combine(audioDir, baseName + enc.Extension),
            TextFiles = files,
            Start = a,
            End = b,
            Tags = new AudioTags(name, lectureTitle, TextExport.RangesComment(ranges, sampleRate), trackNumber, trackTotal)
        };
    }

    /// <summary>
    /// Записывает аудио и текст. Успехом считается только полная пара: если что-то не записалось или операция
    /// отменена, все созданные файлы удаляются и выбрасывается исключение.
    /// </summary>
    public static async Task SaveAsync(SavePlan plan, EditState state, PcmSource pcm, EncodeSettings enc, EffectSettings? fx,
        IProgress<double>? progress, CancellationToken ct)
    {
        var created = new List<string>();
        try
        {
            created.Add(plan.AudioPath);
            await Exporter.EncodeAsync(state, pcm, plan.Start, plan.End, enc, fx, plan.AudioPath, plan.Tags,
                progress is null ? null : new Progress2(progress, 0.97), ct).ConfigureAwait(false);
            await Exporter.VerifyAsync(plan.AudioPath, (double)(plan.End - plan.Start) / pcm.SampleRate, ct).ConfigureAwait(false);

            foreach (var (path, content) in plan.TextFiles)
            {
                ct.ThrowIfCancellationRequested();
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var part = path + ".part";
                created.Add(part);
                created.Add(path);
                var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray();
                await File.WriteAllBytesAsync(part, bytes, ct).ConfigureAwait(false);
                File.Move(part, path, true);
                if (new FileInfo(path).Length != bytes.Length)
                    throw new ExportException("Текстовый файл записан не полностью: " + path);
            }
            if (plan.ZipPath is not null)
            {
                ct.ThrowIfCancellationRequested();
                var part = plan.ZipPath + ".part";
                created.Add(part);
                created.Add(plan.ZipPath);
                await Task.Run(() =>
                {
                    using var fs = File.Create(part);
                    using var zip = new System.IO.Compression.ZipArchive(fs, System.IO.Compression.ZipArchiveMode.Create);
                    System.IO.Compression.ZipFileExtensions.CreateEntryFromFile(zip, plan.AudioPath, Path.GetFileName(plan.AudioPath), System.IO.Compression.CompressionLevel.NoCompression);
                    foreach (var (name, content) in plan.ZipEntries)
                    {
                        using var es = zip.CreateEntry(name, System.IO.Compression.CompressionLevel.Optimal).Open();
                        var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(content)).ToArray();
                        es.Write(name.EndsWith(".json") ? Encoding.UTF8.GetBytes(content) : bytes);
                    }
                }, ct).ConfigureAwait(false);
                File.Move(part, plan.ZipPath, true);
            }
            progress?.Report(1);
        }
        catch (Exception ex)
        {
            foreach (var p in created) Exporter.TryDelete(p);
            Exporter.TryDelete(plan.AudioPath + ".part");
            if (ex is OperationCanceledException or ExportException) throw;
            throw new ExportException(ex.Message);
        }
    }

    private sealed class Progress2(IProgress<double> inner, double scale) : IProgress<double>
    {
        public void Report(double value) => inner.Report(value * scale);
    }
}
