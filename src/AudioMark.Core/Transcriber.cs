using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AudioMark.Core;

/// <summary>Движок распознавания речи.</summary>
public sealed record SpeechEngine(string Key, string Title, string Folder, string[] RequiredFiles);

/// <summary>Распознанное слово; время — от начала оригинальной записи, мс.</summary>
public sealed record SpokenWord(long StartMs, long EndMs, string Text);

/// <summary>
/// Распознавание речи локальными моделями NVIDIA Parakeet v3 и GigaAM v3 (sherpa-onnx, на видеокарте NVIDIA).
/// Работает отдельный процесс AudioMark.Transcriber.exe: после его выхода видеопамять освобождается полностью.
/// Звук никуда не отправляется. Расшифровывается ОРИГИНАЛЬНАЯ запись; на смонтированную шкалу текст
/// переносится так же, как импортируемые субтитры.
/// </summary>
public static class Transcriber
{
    public const string ExeName = "AudioMark.Transcriber.exe";

    public static readonly SpeechEngine[] Engines =
    [
        new("parakeet", "NVIDIA Parakeet TDT 0.6B v3 — быстро (≈ минута на час записи), с пунктуацией", "parakeet-tdt-0.6b-v3",
            ["encoder.onnx", "encoder.weights", "decoder.onnx", "joiner.onnx", "tokens.txt"]),
        new("gigaam", "GigaAM v3 (Сбер) — точнее в именах и числах, в 5–6 раз медленнее", "gigaam-v3",
            ["encoder.int8.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt"]),
    ];

    private static readonly string[] RuntimeFiles =
        ["sherpa-onnx-c-api.dll", "onnxruntime.dll", "onnxruntime_providers_cuda.dll", "onnxruntime_providers_shared.dll", "cudnn64_9.dll", "silero_vad.onnx"];
    private static readonly string[] CublasFiles = ["cublas64_13.dll", "cublasLt64_13.dll"];

    /// <summary>Папки, где ищутся модели и библиотеки: своя и общая с программой TubeAnswers (если она установлена).</summary>
    public static IEnumerable<string> SpeechFolders
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            yield return Path.Combine(local, "AudioMark", "speech");
            yield return Path.Combine(local, "TubeAnswers", "Models");
        }
    }

    private static bool HasAll(string dir, IEnumerable<string> files) => Directory.Exists(dir) && files.All(f => File.Exists(Path.Combine(dir, f)));

    public static string? RuntimeDir => SpeechFolders.Select(f => Path.Combine(f, "runtime")).FirstOrDefault(d => HasAll(d, RuntimeFiles));
    public static string? ModelDir(SpeechEngine e) => SpeechFolders.Select(f => Path.Combine(f, e.Folder)).FirstOrDefault(d => HasAll(d, e.RequiredFiles));
    public static bool IsInstalled(SpeechEngine e) => ModelDir(e) is not null;

    /// <summary>Папка с cuBLAS 13: runtime или установленный CUDA Toolkit 13.</summary>
    public static string? CublasDir
    {
        get
        {
            if (RuntimeDir is { } rt && HasAll(rt, CublasFiles)) return rt;
            var roots = new List<string>();
            foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
                if (e.Key is string k && e.Value is string v && (k.StartsWith("CUDA_PATH_V13", StringComparison.OrdinalIgnoreCase) || k.Equals("CUDA_PATH", StringComparison.OrdinalIgnoreCase)))
                    roots.Add(v);
            var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA GPU Computing Toolkit", "CUDA");
            if (Directory.Exists(pf)) roots.AddRange(Directory.GetDirectories(pf, "v13.*").OrderDescending());
            foreach (var root in roots)
                foreach (var bin in new[] { Path.Combine(root, "bin", "x64"), Path.Combine(root, "bin") })
                    if (HasAll(bin, CublasFiles)) return bin;
            return null;
        }
    }

    /// <summary>Явный путь к модулю распознавания (для тестов).</summary>
    public static string? ExeOverride { get; set; }

    public static string? ExePath
    {
        get
        {
            if (ExeOverride is not null && File.Exists(ExeOverride)) return ExeOverride;
            var b = AppContext.BaseDirectory;
            return new[] { Path.Combine(b, "transcriber", ExeName), Path.Combine(b, ExeName) }.FirstOrDefault(File.Exists);
        }
    }

    /// <summary>Чего не хватает для распознавания (пустой список — всё на месте).</summary>
    public static List<string> Missing(SpeechEngine e)
    {
        var m = new List<string>();
        if (ExePath is null) m.Add("модуль распознавания " + ExeName);
        if (RuntimeDir is null) m.Add("библиотеки распознавания (sherpa-onnx с CUDA, cuDNN, поиск пауз)");
        else if (CublasDir is null) m.Add("библиотека NVIDIA cuBLAS 13");
        if (!IsInstalled(e)) m.Add("модель " + e.Folder);
        return m;
    }

    /// <summary>Слова → фразы-реплики: конец предложения, пауза или предельная длина (правила взяты из TubeAnswers).</summary>
    public static List<RawCue> BuildCues(IReadOnlyList<SpokenWord> words, long pauseMs = 700, int maxChars = 90, int minWordsBeforeSentenceBreak = 3)
    {
        var cues = new List<RawCue>();
        var current = new List<SpokenWord>();
        int length = 0;
        void Flush()
        {
            if (current.Count == 0) return;
            double s = current[0].StartMs / 1000.0, e = Math.Max(current[^1].EndMs, current[0].StartMs + 200) / 1000.0;
            cues.Add(new RawCue(s, e, string.Join(' ', current.Select(w => w.Text)), current.Select(w => new RawWord(w.StartMs / 1000.0, w.Text)).ToList()));
            current = new List<SpokenWord>();
            length = 0;
        }
        static bool EndsSentence(string word)
        {
            var t = word.TrimEnd('»', '"', ')', '”');
            return t.EndsWith('.') || t.EndsWith('?') || t.EndsWith('!') || t.EndsWith('…');
        }
        foreach (var w in words)
        {
            if (w.Text.Length == 0) continue;
            if (current.Count > 0 && (w.StartMs - current[^1].EndMs >= pauseMs || length + 1 + w.Text.Length > maxChars)) Flush();
            current.Add(w);
            length += (length > 0 ? 1 : 0) + w.Text.Length;
            if (current.Count >= minWordsBeforeSentenceBreak && EndsSentence(w.Text)) Flush();
        }
        Flush();
        // реплики не должны перекрываться
        for (int i = 0; i + 1 < cues.Count; i++)
            if (cues[i].End > cues[i + 1].Start) cues[i] = cues[i] with { End = Math.Max(cues[i].Start + 0.05, cues[i + 1].Start) };
        return cues;
    }

    public static List<SpokenWord> ReadWords(string jsonPath)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
        var words = new List<SpokenWord>();
        foreach (var seg in doc.RootElement.GetProperty("segments").EnumerateArray())
            foreach (var w in seg.GetProperty("words").EnumerateArray())
                words.Add(new SpokenWord(w.GetProperty("startMs").GetInt64(), w.GetProperty("endMs").GetInt64(), (w.GetProperty("text").GetString() ?? "").Trim()));
        return words;
    }

    /// <summary>Расшифровывает звуковую дорожку исходного файла в VTT. Возвращает число фраз.</summary>
    public static async Task<int> TranscribeAsync(MediaInfo source, SpeechEngine engine, string outSrtPath, string workDir,
        IProgress<OpProgress>? progress, CancellationToken ct)
    {
        var cues = await RecognizeAsync(source.Path, source.AudioStreamOrdinal, engine, workDir, progress, ct).ConfigureAwait(false);
        // VTT с временем каждого слова: по нему работают точная обрезка реплик и появление слов в плеере
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outSrtPath))!);
        await File.WriteAllTextAsync(outSrtPath, SubtitleWriter.VttRaw(cues), new UTF8Encoding(true), ct).ConfigureAwait(false);
        progress?.Report(new OpProgress(1, "Расшифровка готова"));
        return cues.Count;
    }

    /// <summary>Распознаёт речь в звуковом файле: фразы со временем каждого слова (секунды от начала файла).</summary>
    public static async Task<List<RawCue>> RecognizeAsync(string audioPath, int audioStream, SpeechEngine engine, string workDir,
        IProgress<OpProgress>? progress, CancellationToken ct)
    {
        var missing = Missing(engine);
        if (missing.Count > 0) throw new InvalidOperationException("Для распознавания не хватает: " + string.Join("; ", missing) + ".");
        Directory.CreateDirectory(workDir);
        string tag = Guid.NewGuid().ToString("N")[..8];
        string wav = Path.Combine(workDir, $"speech-{tag}.wav"), json = Path.Combine(workDir, $"speech-{tag}.json");
        try
        {
            progress?.Report(new OpProgress(0.01, "Подготовка звука для распознавания"));
            var ff = await ProcessRunner.RunAsync(Tools.Ffmpeg,
                ["-y", "-nostdin", "-v", "error", "-i", audioPath, "-map", $"0:a:{audioStream}", "-vn", "-ac", "1", "-ar", "16000", "-c:a", "pcm_s16le", "-f", "wav", wav], ct).ConfigureAwait(false);
            if (ff.ExitCode != 0 || !File.Exists(wav)) throw new InvalidOperationException("Не удалось подготовить звук: " + ProcessRunner.LastLines(ff.StdErr));

            string? error = null;
            string stage = "Распознавание";
            var r = await ProcessRunner.RunAsync(ExePath!,
                ["--engine", engine.Key, "--model", ModelDir(engine)!, "--runtime", RuntimeDir!, "--cublas", CublasDir!, "--input", wav, "--output", json], ct,
                onOut: line =>
                {
                    if (line.StartsWith("STAGE ")) { stage = line[6..].TrimEnd('…', '.'); progress?.Report(new OpProgress(0.03, stage)); }
                    else if (line.StartsWith("ERROR ")) error = line[6..];
                    else if (line.StartsWith("PROGRESS "))
                    {
                        var p = line[9..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (p.Length == 2 && long.TryParse(p[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out long done) &&
                            long.TryParse(p[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long total) && total > 0)
                            progress?.Report(new OpProgress(0.03 + 0.96 * done / total, $"Распознавание речи: {TimeFmt.Hms(done / 1000.0)} из {TimeFmt.Hms(total / 1000.0)}"));
                    }
                }).ConfigureAwait(false);
            if (r.ExitCode != 0 || !File.Exists(json))
                throw new InvalidOperationException("Распознавание не удалось: " + (error ?? ProcessRunner.LastLines(r.StdErr, 4)));

            var cues = BuildCues(ReadWords(json));
            if (cues.Count == 0) throw new InvalidOperationException("В записи не распознано ни одной фразы.");
            return cues;
        }
        finally
        {
            try { if (File.Exists(wav)) File.Delete(wav); } catch (IOException) { /* не критично */ }
            try { if (File.Exists(json)) File.Delete(json); } catch (IOException) { /* не критично */ }
        }
    }
}
