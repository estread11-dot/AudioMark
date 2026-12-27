using System.Collections.Immutable;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioMark.Core;

public sealed class ProjectData
{
    public int Version { get; set; } = 1;
    public string Title { get; set; } = "";
    public string SourcePath { get; set; } = "";
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public long SourceFrames { get; set; }
    public SubtitleKind SubtitleKind { get; set; }
    public string? SubtitlePath { get; set; }
    /// <summary>Ссылка на ролик, из которого взята запись (для ссылок с отметкой времени).</summary>
    public string? SourceUrl { get; set; }
    /// <summary>Дата выпуска, если её задали вручную.</summary>
    public DateOnly? Released { get; set; }
    public List<Segment> Segments { get; set; } = new();
    public List<Cue> Cues { get; set; } = new();
    public List<Marker> Markers { get; set; } = new();
    public string FirstTrackName { get; set; } = "Трек 1";
    public int NextId { get; set; } = 1;
    public EffectSettings Effects { get; set; } = new();
    public List<string> Journal { get; set; } = new();
    public long Cursor { get; set; }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Options));
        File.Move(tmp, path, true);
    }

    public static ProjectData Load(string path) =>
        JsonSerializer.Deserialize<ProjectData>(File.ReadAllText(path), Options)
        ?? throw new InvalidDataException("Файл проекта повреждён.");
}

/// <summary>Открытая лекция: исходник, текущее состояние монтажа, история и настройки проекта.</summary>
public sealed class Document : IDisposable
{
    public const string ProjectExtension = ".amproj";

    public LoadedAudio Audio { get; }
    public PcmSource Pcm => Audio.Pcm;
    public PeakData Peaks => Audio.Peaks;
    public int SampleRate => Audio.Pcm.SampleRate;
    public EditState State { get; private set; }
    public History History { get; } = new();
    public string Title { get; set; }
    public string? ProjectPath { get; set; }
    public SubtitleKind SubtitleKind { get; set; }
    public string? SubtitlePath { get; set; }
    /// <summary>Ссылка на ролик YouTube, из которого взята запись; null — запись локальная.</summary>
    public string? SourceUrl { get; set; }
    /// <summary>Дата выпуска, заданная вручную; null — берётся сама.</summary>
    public DateOnly? ReleasedByHand { get; set; }
    /// <summary>Дата выпуска: заданная вручную, из названия, с YouTube или дата файла.</summary>
    public DateOnly? Released => ReleasedByHand ?? ReleaseDate.InText(Title) ?? ReleaseDate.InText(Path.GetFileNameWithoutExtension(Audio.Info.Path)) ?? YtDlp.SavedDateFor(Audio.Info.Path) ?? FileDay;
    private DateOnly? FileDay => File.Exists(Audio.Info.Path) ? DateOnly.FromDateTime(File.GetLastWriteTime(Audio.Info.Path)) : null;
    public EffectSettings Effects { get; set; } = new();
    public bool Dirty { get; private set; }

    public event Action? Changed;

    public Document(LoadedAudio audio, EditState state, string title)
    {
        Audio = audio;
        State = state;
        Title = title;
    }

    public double ToSec(long frames) => (double)frames / SampleRate;
    public long ToFrames(double seconds) => (long)Math.Round(seconds * SampleRate);

    /// <summary>Применяет правку как одну операцию истории (звук и текст вместе).</summary>
    /// <summary>
    /// Распознаёт речь на участке [a, b) монтажной шкалы (фоновая работа, документ не меняется).
    /// Результат применяется вызовом <see cref="ApplyRecognized"/>.
    /// </summary>
    public async Task<List<RawCue>> RecognizeRangeAsync(EditState state, long a, long b, SpeechEngine engine, IProgress<OpProgress>? progress, CancellationToken ct)
    {
        string wav = Path.Combine(Audio.CacheDir, $"range-{Guid.NewGuid().ToString("N")[..8]}.wav");
        try
        {
            progress?.Report(new OpProgress(0, "Подготовка отрезка"));
            await Exporter.EncodeAsync(state, Pcm, a, b, new EncodeSettings { Format = AudioFormat.Wav }, null, wav, null, null, ct).ConfigureAwait(false);
            return await Transcriber.RecognizeAsync(wav, 0, engine, Audio.CacheDir, progress, ct).ConfigureAwait(false);
        }
        finally { Exporter.TryDelete(wav); }
    }

    /// <summary>Кладёт распознанный текст на участок [a, b); отменяется одним Ctrl+Z.</summary>
    public int ApplyRecognized(long a, long b, IReadOnlyList<RawCue> recognized)
    {
        Apply(EditEngine.ReplaceCuesInRange(State, a, b, recognized, SampleRate), "Распознавание текста отрезка");
        return recognized.Count;
    }

    public bool Apply(EditState newState, string name)
    {
        if (ReferenceEquals(newState, State)) return false;
        History.Push(State, name);
        State = newState;
        Dirty = true;
        Changed?.Invoke();
        return true;
    }

    public bool Undo()
    {
        if (!History.CanUndo) return false;
        State = History.Undo(State);
        Dirty = true;
        Changed?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (!History.CanRedo) return false;
        State = History.Redo(State);
        Dirty = true;
        Changed?.Invoke();
        return true;
    }

    public void MarkDirty() { Dirty = true; Changed?.Invoke(); }

    public static async Task<Document> ImportAsync(string mediaPath, string? subtitlePath, SubtitleKind kind,
        IProgress<OpProgress>? progress, CancellationToken ct, bool findSidecar = true)
    {
        var audio = await AudioCache.LoadAsync(mediaPath, progress, ct).ConfigureAwait(false);
        try
        {
            List<Cue>? cues = null;
            // findSidecar = false: пользователь отказался от субтитров — файл, оставшийся рядом от прошлой загрузки, не подхватывается
            if (subtitlePath is null && findSidecar)
            {
                subtitlePath = SubtitleParser.FindSidecar(mediaPath);
                if (subtitlePath is not null) kind = SubtitleKind.Manual;
            }
            if (subtitlePath is not null)
            {
                cues = SubtitleParser.ToCues(SubtitleParser.ParseFile(subtitlePath), audio.Pcm.SampleRate, audio.Pcm.Frames);
                if (cues.Count == 0) { subtitlePath = null; kind = SubtitleKind.None; }
            }
            else kind = SubtitleKind.None;
            return new Document(audio, EditState.Create(audio.Pcm.Frames, cues), audio.Info.Title)
            {
                SubtitleKind = kind,
                SubtitlePath = subtitlePath,
                SourceUrl = YtDlp.SavedUrlFor(mediaPath)
            };
        }
        catch
        {
            audio.Dispose();
            throw;
        }
    }

    /// <summary>Заменяет субтитры (ручной импорт SRT/VTT) одной отменяемой операцией.</summary>
    public int ImportSubtitles(string path, SubtitleKind kind = SubtitleKind.Manual)
    {
        // Файл субтитров описывает ОРИГИНАЛЬНУЮ запись, поэтому реплики переносятся на шкалу с учётом уже сделанного монтажа.
        var source = SubtitleParser.ToCues(SubtitleParser.ParseFile(path), SampleRate, Pcm.Frames);
        if (source.Count == 0) throw new InvalidDataException("В файле не найдено ни одной реплики с таймкодами.");
        var cues = EditEngine.MapSourceCues(State, source);
        Apply(EditEngine.ReplaceCues(State, cues), "Импорт субтитров");
        SubtitleKind = kind;
        SubtitlePath = path;
        return cues.Count;
    }

    /// <summary>
    /// «Вырезать и сохранить»: сначала записывается и проверяется пара аудио+текст, и только после успеха
    /// участок вырезается из проекта. При ошибке или отмене проект остаётся нетронутым.
    /// </summary>
    public async Task CutAndSaveAsync(SavePlan plan, EncodeSettings enc, EffectSettings? fx, IProgress<double>? progress, CancellationToken ct)
    {
        var snapshot = State;
        await FragmentSaver.SaveAsync(plan, snapshot, Pcm, enc, fx, progress, ct);
        if (!ReferenceEquals(State, snapshot))
            throw new ExportException("Проект изменился во время сохранения: фрагмент сохранён, но не вырезан.");
        Apply(EditEngine.Delete(State, plan.Start, plan.End), "Вырезать и сохранить: " + plan.DisplayName);
    }

    public void SaveProject(string path, long cursor = 0)
    {
        var data = new ProjectData
        {
            Title = Title,
            SourcePath = Audio.Info.Path,
            SampleRate = SampleRate,
            Channels = Pcm.Channels,
            SourceFrames = Pcm.Frames,
            SubtitleKind = SubtitleKind,
            SubtitlePath = SubtitlePath,
            SourceUrl = SourceUrl,
            Released = ReleasedByHand,
            Segments = State.Segments.ToList(),
            Cues = State.Cues.ToList(),
            Markers = State.Markers.ToList(),
            FirstTrackName = State.FirstTrackName,
            NextId = State.NextId,
            Effects = Effects,
            Journal = History.Journal.TakeLast(2000).ToList(),
            Cursor = cursor
        };
        data.Save(path);
        ProjectPath = path;
        Dirty = false;
        Changed?.Invoke();
    }

    /// <summary>Открывает проект. Если исходник перемещён, sourceOverride задаёт его новое расположение.</summary>
    public static async Task<(Document Doc, long Cursor)> OpenProjectAsync(string path, string? sourceOverride,
        IProgress<OpProgress>? progress, CancellationToken ct)
    {
        var data = ProjectData.Load(path);
        var source = sourceOverride ?? data.SourcePath;
        if (!File.Exists(source))
        {
            // исходник мог переехать вместе с проектом
            var near = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, Path.GetFileName(data.SourcePath));
            if (File.Exists(near)) source = near;
            else throw new SourceMissingException(data.SourcePath);
        }
        var audio = await AudioCache.LoadAsync(source, progress, ct).ConfigureAwait(false);
        if (audio.Pcm.Frames != data.SourceFrames || audio.Pcm.SampleRate != data.SampleRate)
        {
            audio.Dispose();
            throw new InvalidDataException("Исходный файл отличается от того, с которым создавался проект (другая длительность или частота). Монтаж не может быть применён достоверно.");
        }
        var bad = data.Segments.Any(s => s.SrcStart < 0 || s.Length <= 0 || s.SrcEnd > audio.Pcm.Frames);
        if (bad) { audio.Dispose(); throw new InvalidDataException("Файл проекта содержит некорректные ссылки на исходник."); }
        long total = data.Segments.Sum(x => x.Length);
        var (regions, nextId) = EditEngine.UpgradeLegacyMarkers(data.Markers, data.FirstTrackName, total, data.NextId);
        var state = new EditState(data.Segments.ToImmutableArray(), data.Cues.OrderBy(c => c.Start).ToImmutableArray(),
            regions.ToImmutableArray(), data.FirstTrackName, nextId);
        var doc = new Document(audio, state, data.Title)
        {
            ProjectPath = path,
            SubtitleKind = data.SubtitleKind,
            SubtitlePath = data.SubtitlePath,
            SourceUrl = data.SourceUrl ?? YtDlp.SavedUrlFor(source),
            ReleasedByHand = data.Released,
            Effects = data.Effects ?? new EffectSettings()
        };
        doc.History.Journal.AddRange(data.Journal);
        return (doc, Math.Clamp(data.Cursor, 0, state.Length));
    }

    public void Dispose() => Audio.Dispose();
}

public sealed class SourceMissingException(string path) : Exception("Не найден исходный файл лекции: " + path)
{
    public string SourcePath { get; } = path;
}
