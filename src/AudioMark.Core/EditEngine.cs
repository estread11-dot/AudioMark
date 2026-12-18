using System.Collections.Immutable;

namespace AudioMark.Core;

/// <summary>Чистые операции монтажа: звук и субтитры всегда изменяются вместе.</summary>
public static class EditEngine
{
    /// <summary>Сегменты исходника, покрывающие диапазон [a, b) монтажной шкалы.</summary>
    public static ImmutableArray<Segment> SliceSegments(EditState s, long a, long b)
    {
        a = Math.Max(0, a);
        b = Math.Min(s.Length, b);
        var result = ImmutableArray.CreateBuilder<Segment>();
        if (b <= a) return result.ToImmutable();
        for (int i = s.FindSegment(a); i >= 0 && i < s.Segments.Length; i++)
        {
            long off = s.SegmentOffset(i);
            if (off >= b) break;
            var seg = s.Segments[i];
            long from = Math.Max(a, off), to = Math.Min(b, off + seg.Length);
            if (to > from) result.Add(new Segment(seg.SrcStart + (from - off), to - from));
        }
        return result.ToImmutable();
    }

    /// <summary>Реальные диапазоны ОРИГИНАЛЬНОЙ лекции для участка [a, b). Смежные участки объединяются.</summary>
    public static List<SourceRange> SourceRanges(EditState s, long a, long b) => MergeRanges(SliceSegments(s, a, b));

    public static List<SourceRange> MergeRanges(IEnumerable<Segment> segs)
    {
        var list = new List<SourceRange>();
        foreach (var seg in segs)
        {
            if (list.Count > 0 && list[^1].End == seg.SrcStart)
                list[^1] = new SourceRange(list[^1].Start, seg.SrcEnd);
            else
                list.Add(new SourceRange(seg.SrcStart, seg.SrcEnd));
        }
        return list;
    }

    /// <summary>Копия участка [a, b): звук и относящийся к нему текст (время — от начала участка).</summary>
    public static Clip Extract(EditState s, long a, long b)
    {
        a = Math.Max(0, a);
        b = Math.Min(s.Length, b);
        var cues = ImmutableArray.CreateBuilder<Cue>();
        foreach (var c in s.CuesOverlapping(a, b))
        {
            bool partial = c.Start < a || c.End > b;
            cues.Add(c with
            {
                Start = Math.Max(c.Start, a) - a,
                End = Math.Min(c.End, b) - a,
                NeedsReview = c.NeedsReview || partial
            });
        }
        return new Clip(SliceSegments(s, a, b), cues.ToImmutable(), Math.Max(0, b - a));
    }

    /// <summary>Удаление участка [a, b) со сдвигом: текст на участке удаляется, последующие таймкоды сдвигаются ровно на b−a.</summary>
    public static EditState Delete(EditState s, long a, long b)
    {
        a = Math.Max(0, a);
        b = Math.Min(s.Length, b);
        if (b <= a) return s;
        long len = b - a;

        var segs = ImmutableArray.CreateBuilder<Segment>();
        segs.AddRange(SliceSegments(s, 0, a));
        segs.AddRange(SliceSegments(s, b, s.Length));

        var cues = ImmutableArray.CreateBuilder<Cue>(s.Cues.Length);
        foreach (var c in s.Cues)
        {
            if (c.End <= a) cues.Add(c);
            else if (c.Start >= b) cues.Add(c with { Start = c.Start - len, End = c.End - len });
            else if (c.Start >= a && c.End <= b) { /* реплика целиком на вырезанном участке */ }
            else
            {
                // Граница проходит внутри реплики: слова не угадываем, помечаем для ручной проверки.
                long ns = c.Start < a ? c.Start : a;
                long ne = c.End > b ? c.End - len : a;
                if (ne > ns) cues.Add(c with { Start = ns, End = ne, NeedsReview = true });
            }
        }

        string first = s.FirstTrackName;
        var markers = new List<Marker>();
        foreach (var m in s.Markers)
        {
            long p = m.Pos < a ? m.Pos : m.Pos <= b ? a : m.Pos - len;
            if (markers.Count > 0 && markers[^1].Pos == p) markers[^1] = m with { Pos = p }; // остаётся трек, который продолжается после разреза
            else markers.Add(m with { Pos = p });
        }
        long newLen = s.Length - len;
        var kept = ImmutableArray.CreateBuilder<Marker>();
        foreach (var m in markers)
        {
            if (m.Pos <= 0) { first = m.Name; continue; }
            if (m.Pos >= newLen) continue;
            kept.Add(m);
        }
        return s.With(segs.ToImmutable(), cues.ToImmutable(), kept.ToImmutable(), first);
    }

    /// <summary>Вставка клипа в позицию pos: звук и текст с пересчитанными таймкодами.</summary>
    public static EditState Insert(EditState s, long pos, Clip clip)
    {
        pos = Math.Clamp(pos, 0, s.Length);
        long len = clip.Length;
        if (len <= 0) return s;

        var segs = ImmutableArray.CreateBuilder<Segment>();
        segs.AddRange(SliceSegments(s, 0, pos));
        segs.AddRange(clip.Segments);
        segs.AddRange(SliceSegments(s, pos, s.Length));

        int next = s.NextId;
        var cues = new List<Cue>(s.Cues.Length + clip.Cues.Length + 1);
        foreach (var c in s.Cues)
        {
            if (c.End <= pos) cues.Add(c);
            else if (c.Start >= pos) cues.Add(c with { Start = c.Start + len, End = c.End + len });
            else
            {
                // Вставка внутрь реплики: делим её на две части, обе требуют ручной проверки.
                cues.Add(c with { End = pos, NeedsReview = true });
                cues.Add(new Cue(next++, pos + len, c.End + len, c.Text, true));
            }
        }
        foreach (var c in clip.Cues)
            cues.Add(new Cue(next++, c.Start + pos, c.End + pos, c.Text, c.NeedsReview));

        var markers = s.Markers.Select(m => m.Pos >= pos ? m with { Pos = m.Pos + len } : m).ToImmutableArray();
        return s.With(segs.ToImmutable(), SortCues(cues), markers, nextId: next);
    }

    /// <summary>Разделение у позиции: видимый разрез клипа; реплика под курсором делится и помечается.</summary>
    public static EditState Split(EditState s, long pos)
    {
        if (pos <= 0 || pos >= s.Length) return s;
        var segs = ImmutableArray.CreateBuilder<Segment>();
        segs.AddRange(SliceSegments(s, 0, pos));
        segs.AddRange(SliceSegments(s, pos, s.Length));

        int next = s.NextId;
        var cues = new List<Cue>(s.Cues.Length + 1);
        foreach (var c in s.Cues)
        {
            if (c.Start < pos && c.End > pos)
            {
                cues.Add(c with { End = pos, NeedsReview = true });
                cues.Add(new Cue(next++, pos, c.End, c.Text, true));
            }
            else cues.Add(c);
        }
        return s.With(segs.ToImmutable(), SortCues(cues), nextId: next);
    }

    public static bool HasSplitAt(EditState s, long pos)
    {
        int i = s.FindSegment(pos);
        return i > 0 && s.SegmentOffset(i) == pos;
    }

    // ---------- Границы треков ----------

    public static EditState AddMarker(EditState s, long pos, string? name = null)
    {
        if (pos <= 0 || pos >= s.Length || s.Markers.Any(m => m.Pos == pos)) return s;
        int number = s.Markers.Count(m => m.Pos < pos) + 2;
        var m2 = new Marker(s.NextId, pos, name ?? $"Трек {number}");
        return s.With(markers: s.Markers.Add(m2).OrderBy(m => m.Pos).ToImmutableArray(), nextId: s.NextId + 1);
    }

    public static EditState MoveMarker(EditState s, int id, long pos)
    {
        pos = Math.Clamp(pos, 1, Math.Max(1, s.Length - 1));
        if (s.Markers.Any(m => m.Id != id && m.Pos == pos)) return s;
        return s.With(markers: s.Markers.Select(m => m.Id == id ? m with { Pos = pos } : m).OrderBy(m => m.Pos).ToImmutableArray());
    }

    public static EditState RemoveMarker(EditState s, int id) =>
        s.With(markers: s.Markers.Where(m => m.Id != id).ToImmutableArray());

    /// <summary>Переименование трека: markerId == null означает первый трек.</summary>
    public static EditState RenameTrack(EditState s, int? markerId, string name) =>
        markerId is null
            ? s.With(firstTrackName: name)
            : s.With(markers: s.Markers.Select(m => m.Id == markerId ? m with { Name = name } : m).ToImmutableArray());

    // ---------- Субтитры ----------

    public static EditState UpdateCue(EditState s, int id, long start, long end, string text, bool needsReview)
    {
        start = Math.Clamp(start, 0, s.Length);
        end = Math.Clamp(end, start + 1, Math.Max(start + 1, s.Length));
        return s.With(cues: SortCues(s.Cues.Select(c => c.Id == id ? new Cue(id, start, end, text, needsReview) : c)));
    }

    /// <summary>Правка текста нескольких реплик одной операцией; исправленные реплики считаются проверенными.</summary>
    public static EditState UpdateCueTexts(EditState s, IReadOnlyDictionary<int, string> texts)
    {
        if (texts.Count == 0) return s;
        return s.With(cues: s.Cues.Select(c => texts.TryGetValue(c.Id, out var t) ? c with { Text = t, NeedsReview = false } : c).ToImmutableArray());
    }

    public static EditState AddCue(EditState s, long start, long end, string text)
    {
        var cue = new Cue(s.NextId, start, Math.Max(start + 1, end), text);
        return s.With(cues: SortCues(s.Cues.Add(cue)), nextId: s.NextId + 1);
    }

    public static EditState RemoveCue(EditState s, int id) =>
        s.With(cues: s.Cues.Where(c => c.Id != id).ToImmutableArray());

    /// <summary>Общее смещение всех субтитров (кадры). Реплики, ушедшие за пределы записи, обрезаются.</summary>
    public static EditState ShiftAllCues(EditState s, long delta)
    {
        var list = new List<Cue>();
        foreach (var c in s.Cues)
        {
            long st = c.Start + delta, en = c.End + delta;
            if (en <= 0 || st >= s.Length) continue;
            list.Add(c with { Start = Math.Max(0, st), End = Math.Min(s.Length, en) });
        }
        return s.With(cues: SortCues(list));
    }

    /// <summary>
    /// Переносит реплики, заданные во времени ОРИГИНАЛЬНОЙ записи, на текущую монтажную шкалу:
    /// вырезанные участки пропускаются, перенесённые — следуют за своим звуком. Реплика, попавшая
    /// на границу монтажа, обрезается и помечается для проверки.
    /// </summary>
    public static List<Cue> MapSourceCues(EditState s, IReadOnlyList<Cue> sourceCues)
    {
        var result = new List<Cue>();
        for (int i = 0; i < s.Segments.Length; i++)
        {
            var seg = s.Segments[i];
            long off = s.SegmentOffset(i);
            foreach (var c in sourceCues)
            {
                if (c.End <= seg.SrcStart || c.Start >= seg.SrcEnd) continue;
                long a = Math.Max(c.Start, seg.SrcStart), b = Math.Min(c.End, seg.SrcEnd);
                var mapped = c with { Start = off + (a - seg.SrcStart), End = off + (b - seg.SrcStart), NeedsReview = c.NeedsReview || a != c.Start || b != c.End };
                // реплика, разрезанная простым разделением без удаления, склеивается обратно
                if (result.Count > 0 && result[^1].Id == c.Id && result[^1].End == mapped.Start && i > 0 && s.Segments[i - 1].SrcEnd == seg.SrcStart)
                    result[^1] = result[^1] with { End = mapped.End, NeedsReview = c.NeedsReview || result[^1].Start - (off - s.Segments[i - 1].Length) + s.Segments[i - 1].SrcStart != c.Start || b != c.End };
                else result.Add(mapped);
            }
        }
        return result;
    }

    public static EditState ReplaceCues(EditState s, IEnumerable<Cue> cues)
    {
        int next = s.NextId;
        var list = cues.Select(c => c with { Id = next++ }).ToList();
        return s.With(cues: SortCues(list), nextId: next);
    }

    private static ImmutableArray<Cue> SortCues(IEnumerable<Cue> cues) =>
        cues.OrderBy(c => c.Start).ThenBy(c => c.End).ToImmutableArray();
}

/// <summary>История правок: одна отмена возвращает и звук, и текст.</summary>
public sealed class History
{
    private readonly Stack<(EditState State, string Name)> _undo = new();
    private readonly Stack<(EditState State, string Name)> _redo = new();
    public List<string> Journal { get; } = new();

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;
    public string? UndoName => _undo.Count > 0 ? _undo.Peek().Name : null;
    public string? RedoName => _redo.Count > 0 ? _redo.Peek().Name : null;

    public void Push(EditState before, string name)
    {
        _undo.Push((before, name));
        _redo.Clear();
        Journal.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {name}");
    }

    public EditState Undo(EditState current)
    {
        var (state, name) = _undo.Pop();
        _redo.Push((current, name));
        Journal.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  Отмена: {name}");
        return state;
    }

    public EditState Redo(EditState current)
    {
        var (state, name) = _redo.Pop();
        _undo.Push((current, name));
        Journal.Add($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  Повтор: {name}");
        return state;
    }

    public void Clear() { _undo.Clear(); _redo.Clear(); }
}
