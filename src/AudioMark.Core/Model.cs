using System.Collections.Immutable;

namespace AudioMark.Core;

/// <summary>Участок исходного аудио (в кадрах исходника), лежащий на монтажной шкале.</summary>
public readonly record struct Segment(long SrcStart, long Length)
{
    public long SrcEnd => SrcStart + Length;
}

/// <summary>Реплика субтитров. Время — в кадрах монтажной шкалы.</summary>
/// <param name="Words">Время каждого слова (если известно): смещение от начала реплики в кадрах.</param>
public sealed record Cue(int Id, long Start, long End, string Text, bool NeedsReview = false, IReadOnlyList<CueWord>? Words = null)
{
    /// <summary>
    /// Часть реплики после монтажной правки. Если время слов известно, остаются ровно те слова, чьё время
    /// попало в сохранённый звук (mapAbs возвращает их новую позицию, null — слово вырезано), и текст точен.
    /// Если времени слов нет, слова не угадываются: текст остаётся целиком, реплика помечается для проверки.
    /// Возвращает null, когда в сохранённой части не осталось ни одного слова.
    /// </summary>
    public Cue? Remap(long newStart, long newEnd, Func<long, long?> mapAbs, int? newId = null)
    {
        if (newEnd <= newStart) return null;
        if (Words is null) return this with { Id = newId ?? Id, Start = newStart, End = newEnd, NeedsReview = true };
        var kept = new List<CueWord>();
        foreach (var w in Words)
            if (mapAbs(Start + w.Offset) is long abs)
                kept.Add(new CueWord(Math.Clamp(abs - newStart, 0, newEnd - newStart - 1), w.Text));
        if (kept.Count == 0) return null;
        return this with { Id = newId ?? Id, Start = newStart, End = newEnd, Text = string.Join(' ', kept.Select(w => w.Text)), Words = kept };
    }
}

/// <summary>Слово реплики: смещение начала от начала реплики (в кадрах) и текст.</summary>
public sealed record CueWord(long Offset, string Text);

/// <summary>
/// Отрезок, размеченный вручную двумя метками: от Pos (начало) до End (конец), с названием.
/// End == 0 встречается только в проектах старых версий (там метка была границей трека).
/// </summary>
/// <param name="Done">След экспортированного отрезка: на шкале он серый, к нему можно вернуться и переделать.</param>
/// <param name="Files">Какие файлы получились при экспорте (чтобы заменить их после переделки).</param>
public sealed record Marker(int Id, long Pos, string Name, long End = 0, bool Done = false, IReadOnlyList<string>? Files = null);

/// <summary>Диапазон на шкале ОРИГИНАЛЬНОЙ лекции (в кадрах исходника).</summary>
public readonly record struct SourceRange(long Start, long End)
{
    public long Length => End - Start;
}

public sealed record Track(int Index, string Name, long Start, long End, int? MarkerId, bool Done = false, IReadOnlyList<string>? Files = null)
{
    public long Length => End - Start;
}

/// <summary>Содержимое буфера обмена: звук и текст вместе.</summary>
public sealed record Clip(ImmutableArray<Segment> Segments, ImmutableArray<Cue> Cues, long Length);

/// <summary>Неизменяемый снимок монтажа: звук (список сегментов), субтитры и границы треков.</summary>
public sealed class EditState
{
    public ImmutableArray<Segment> Segments { get; }
    public ImmutableArray<Cue> Cues { get; }
    public ImmutableArray<Marker> Markers { get; }
    public string FirstTrackName { get; }
    public int NextId { get; }
    public long Length { get; }

    private readonly long[] _offsets; // начало каждого сегмента на монтажной шкале

    public EditState(ImmutableArray<Segment> segments, ImmutableArray<Cue> cues, ImmutableArray<Marker> markers,
        string firstTrackName, int nextId)
    {
        Segments = segments;
        Cues = cues;
        Markers = markers;
        FirstTrackName = firstTrackName;
        NextId = nextId;
        _offsets = new long[segments.Length + 1];
        long pos = 0;
        for (int i = 0; i < segments.Length; i++)
        {
            _offsets[i] = pos;
            pos += segments[i].Length;
        }
        _offsets[segments.Length] = pos;
        Length = pos;
    }

    public static EditState Create(long sourceFrames, IEnumerable<Cue>? cues = null)
    {
        var list = (cues ?? []).OrderBy(c => c.Start).ToImmutableArray();
        int next = list.Length == 0 ? 1 : list.Max(c => c.Id) + 1;
        return new EditState([new Segment(0, sourceFrames)], list, [], "Трек 1", next);
    }

    public EditState With(ImmutableArray<Segment>? segments = null, ImmutableArray<Cue>? cues = null,
        ImmutableArray<Marker>? markers = null, string? firstTrackName = null, int? nextId = null) =>
        new(segments ?? Segments, cues ?? Cues, markers ?? Markers, firstTrackName ?? FirstTrackName, nextId ?? NextId);

    public long SegmentOffset(int index) => _offsets[index];

    /// <summary>Индекс сегмента, содержащего позицию монтажной шкалы (или -1).</summary>
    public int FindSegment(long pos)
    {
        if (pos < 0 || pos >= Length) return -1;
        int lo = 0, hi = Segments.Length - 1;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) >> 1;
            if (_offsets[mid] <= pos) lo = mid; else hi = mid - 1;
        }
        return lo;
    }

    /// <summary>Позиция в исходнике, соответствующая позиции монтажной шкалы.</summary>
    public long TimelineToSource(long pos)
    {
        if (Segments.Length == 0) return 0;
        if (pos >= Length) return Segments[^1].SrcEnd;
        int i = FindSegment(Math.Max(0, pos));
        return Segments[i].SrcStart + (pos - _offsets[i]);
    }

    /// <summary>Индекс первой реплики, у которой End &gt; pos (реплики отсортированы по Start).</summary>
    public int FirstCueEndingAfter(long pos)
    {
        int lo = 0, hi = Cues.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) >> 1;
            if (Cues[mid].Start < pos) lo = mid + 1; else hi = mid;
        }
        // отступаем назад: предыдущие реплики могут ещё не закончиться
        int i = lo;
        while (i > 0 && Cues[i - 1].End > pos) i--;
        return i;
    }

    public Cue? CueAt(long pos)
    {
        for (int i = FirstCueEndingAfter(pos); i < Cues.Length && Cues[i].Start <= pos; i++)
            if (Cues[i].End > pos) return Cues[i];
        return null;
    }

    public IEnumerable<Cue> CuesOverlapping(long a, long b)
    {
        for (int i = FirstCueEndingAfter(a); i < Cues.Length && Cues[i].Start < b; i++)
            if (Cues[i].End > a) yield return Cues[i];
    }

    /// <summary>Отрезки, размеченные пользователем. Остальная часть лекции отрезком не считается.</summary>
    public List<Track> GetTracks()
    {
        var result = new List<Track>();
        int idx = 1;
        foreach (var m in Markers.OrderBy(m => m.Pos).ThenBy(m => m.End))
        {
            long end = Math.Min(m.End, Length);
            if (end <= m.Pos) continue;
            result.Add(new Track(idx++, m.Name, m.Pos, end, m.Id, m.Done, m.Files));
        }
        return result;
    }
}
