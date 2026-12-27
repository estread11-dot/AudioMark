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
            long ns = Math.Max(c.Start, a) - a, ne = Math.Min(c.End, b) - a;
            if (!partial) cues.Add(c with { Start = ns, End = ne });
            else if (c.Remap(ns, ne, abs => abs >= a && abs < b ? abs - a : null) is { } part) cues.Add(part);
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
                // Граница проходит внутри реплики. Если известно время слов — остаются ровно те, что звучат;
                // иначе слова не угадываем и помечаем реплику для ручной проверки.
                long ns = c.Start < a ? c.Start : a;
                long ne = c.End > b ? c.End - len : a;
                if (c.Remap(ns, ne, abs => abs < a ? abs : abs >= b ? abs - len : null) is { } part) cues.Add(part);
            }
        }

        // Метки отрезков сдвигаются вместе со звуком; отрезок, целиком попавший в вырезанное, исчезает.
        long Map(long p) => p <= a ? p : p <= b ? a : p - len;
        var kept = ImmutableArray.CreateBuilder<Marker>();
        foreach (var m in s.Markers)
        {
            long ns = Map(m.Pos), ne = Map(m.End);
            if (ne > ns) kept.Add(m with { Pos = ns, End = ne });
        }
        return s.With(segs.ToImmutable(), cues.ToImmutable(), kept.ToImmutable());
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
                if (c.Remap(c.Start, pos, abs => abs < pos ? abs : null) is { } first) cues.Add(first);
                if (c.Remap(pos + len, c.End + len, abs => abs >= pos ? abs + len : null, next) is { } second) { cues.Add(second); next++; }
            }
        }
        foreach (var c in clip.Cues)
            cues.Add(c with { Id = next++, Start = c.Start + pos, End = c.End + pos });

        var markers = s.Markers.Select(m => m with { Pos = m.Pos >= pos ? m.Pos + len : m.Pos, End = m.End > pos ? m.End + len : m.End }).ToImmutableArray();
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
                if (c.Remap(c.Start, pos, abs => abs < pos ? abs : null) is { } first) cues.Add(first);
                if (c.Remap(pos, c.End, abs => abs >= pos ? abs : null, next) is { } second) { cues.Add(second); next++; }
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

    /// <summary>Создаёт отрезок между двумя метками. Ничего не удаляет и не разрезает.</summary>
    public static EditState AddRegion(EditState s, long a, long b, string? name = null)
    {
        if (a > b) (a, b) = (b, a);
        a = Math.Clamp(a, 0, s.Length);
        b = Math.Clamp(b, 0, s.Length);
        if (b <= a) return s;
        var m = new Marker(s.NextId, a, name ?? $"Отрезок {s.GetTracks().Count + 1}", b);
        return s.With(markers: s.Markers.Add(m).OrderBy(x => x.Pos).ToImmutableArray(), nextId: s.NextId + 1);
    }

    /// <summary>Добавляет сразу несколько отрезков одной операцией (например, предложенных моделью).</summary>
    public static EditState AddRegions(EditState s, IEnumerable<AiSegment> segments, bool replaceExisting)
    {
        int next = s.NextId;
        // следы уже экспортированных отрезков остаются при любой новой разметке
        var list = s.Markers.Where(m => m.Done || !replaceExisting).ToList();
        foreach (var g in segments)
        {
            long a = Math.Clamp(g.Start, 0, s.Length), b = Math.Clamp(g.End, 0, s.Length);
            if (b > a) list.Add(new Marker(next++, a, g.Title, b));
        }
        return s.With(markers: list.OrderBy(m => m.Pos).ToImmutableArray(), nextId: next);
    }

    /// <summary>
    /// Передвигает метку начала или конца отрезка. Если в этой же точке стыкуется соседний отрезок,
    /// его край двигается вместе с ней — граница между отрезками остаётся общей.
    /// </summary>
    public static EditState MoveRegionEdge(EditState s, int id, bool isEnd, long pos)
    {
        var me = s.Markers.FirstOrDefault(m => m.Id == id);
        if (me is null) return s;
        long old = isEnd ? me.End : me.Pos;
        pos = Math.Clamp(pos, 0, s.Length);
        pos = isEnd ? Math.Max(me.Pos + 1, pos) : Math.Min(me.End - 1, pos);
        return s.With(markers: s.Markers.Select(m =>
        {
            if (m.Id == id) return isEnd ? m with { End = pos } : m with { Pos = pos };
            if (isEnd && m.Pos == old && pos < m.End) return m with { Pos = pos };      // сосед справа начинается там же
            if (!isEnd && m.End == old && pos > m.Pos) return m with { End = pos };     // сосед слева заканчивается там же
            return m;
        }).OrderBy(m => m.Pos).ToImmutableArray());
    }

    /// <summary>Проекты старых версий: метки-границы превращаются в отрезки «от границы до следующей границы».</summary>
    public static (List<Marker> Markers, int NextId) UpgradeLegacyMarkers(IReadOnlyList<Marker> markers, string firstName, long length, int nextId)
    {
        if (markers.All(m => m.End > 0)) return (markers.ToList(), nextId);
        var result = markers.Where(m => m.End > 0).ToList();
        var old = markers.Where(m => m.End <= 0 && m.Pos > 0 && m.Pos < length).OrderBy(m => m.Pos).ToList();
        if (old.Count > 0 && firstName != "Трек 1") result.Add(new Marker(nextId++, 0, firstName, old[0].Pos));
        for (int i = 0; i < old.Count; i++)
            result.Add(old[i] with { End = i + 1 < old.Count ? old[i + 1].Pos : length });
        return (result.OrderBy(m => m.Pos).ToList(), nextId);
    }

    /// <summary>Ставит отрезку новые границы.</summary>
    public static EditState SetRegion(EditState s, int id, long a, long b) =>
        b <= a ? s : s.With(markers: s.Markers.Select(m => m.Id == id ? m with { Pos = Math.Clamp(a, 0, s.Length), End = Math.Clamp(b, 0, s.Length) } : m).OrderBy(m => m.Pos).ToImmutableArray());

    /// <summary>
    /// Отмечает участок экспортированным: на шкале остаётся его след. Если отрезок уже был в списке (id) или такой же
    /// след уже есть, обновляется он, а не добавляется второй.
    /// </summary>
    public static EditState MarkExported(EditState s, int? id, long a, long b, string name, IReadOnlyList<string> files)
    {
        a = Math.Clamp(a, 0, s.Length);
        b = Math.Clamp(b, 0, s.Length);
        if (b <= a) return s;
        var old = s.Markers.FirstOrDefault(m => m.Id == id) ?? s.Markers.FirstOrDefault(m => m.Done && m.Pos == a && m.End == b);
        var made = new Marker(old?.Id ?? s.NextId, a, name, b, true, files.ToList());
        return s.With(markers: s.Markers.Where(m => m.Id != made.Id).Append(made).OrderBy(m => m.Pos).ToImmutableArray(), nextId: old is null ? s.NextId + 1 : s.NextId);
    }

    public static EditState RemoveMarker(EditState s, int id) =>
        s.With(markers: s.Markers.Where(m => m.Id != id).ToImmutableArray());

    /// <summary>Переименование трека: markerId == null означает первый трек.</summary>
    public static EditState RenameTrack(EditState s, int? markerId, string name) =>
        markerId is null
            ? s
            : s.With(markers: s.Markers.Select(m => m.Id == markerId ? m with { Name = name } : m).ToImmutableArray());

    // ---------- Субтитры ----------

    public static EditState UpdateCue(EditState s, int id, long start, long end, string text, bool needsReview)
    {
        start = Math.Clamp(start, 0, s.Length);
        end = Math.Clamp(end, start + 1, Math.Max(start + 1, s.Length));
        // время слов привязано к началу реплики: при сдвиге начала оно теряется, при правке текста — переносится на новые слова
        return s.With(cues: SortCues(s.Cues.Select(c => c.Id == id
            ? new Cue(id, start, end, text, needsReview, c.Start == start ? RealignWords(c.Words, text, end - start) : null)
            : c)));
    }

    /// <summary>Правка текста нескольких реплик одной операцией; исправленные реплики считаются проверенными.</summary>
    public static EditState UpdateCueTexts(EditState s, IReadOnlyDictionary<int, string> texts)
    {
        if (texts.Count == 0) return s;
        return s.With(cues: s.Cues.Select(c => texts.TryGetValue(c.Id, out var t) ? c with { Text = t, NeedsReview = false, Words = RealignWords(c.Words, t, c.End - c.Start) } : c).ToImmutableArray());
    }

    /// <summary>
    /// Переносит время слов на исправленный текст. Слова, которые остались (сравнение без знаков препинания и регистра),
    /// сохраняют своё время; новые и изменённые встают равномерно между соседними сохранившимися.
    /// </summary>
    public static IReadOnlyList<CueWord>? RealignWords(IReadOnlyList<CueWord>? old, string newText, long cueLength)
    {
        if (old is null || old.Count == 0) return null;
        var tokens = newText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;
        static string Norm(string w) => new string(w.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant().Replace('ё', 'е');
        var on = old.Select(w => Norm(w.Text)).ToArray();
        var nn = tokens.Select(Norm).ToArray();
        // наибольшая общая подпоследовательность слов
        var lcs = new int[on.Length + 1, nn.Length + 1];
        for (int i = on.Length - 1; i >= 0; i--)
            for (int j = nn.Length - 1; j >= 0; j--)
                lcs[i, j] = on[i] == nn[j] && on[i].Length > 0 ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var offset = new long?[nn.Length];
        for (int i = 0, j = 0; i < on.Length && j < nn.Length;)
        {
            if (on[i] == nn[j] && on[i].Length > 0) { offset[j] = old[i].Offset; i++; j++; }
            else if (lcs[i + 1, j] >= lcs[i, j + 1]) i++;
            else j++;
        }
        long max = Math.Max(0, cueLength - 1);
        var result = new List<CueWord>(nn.Length);
        for (int j = 0; j < nn.Length;)
        {
            if (offset[j] is { } known) { result.Add(new CueWord(Math.Min(known, max), tokens[j])); j++; continue; }
            int k = j;
            while (k < nn.Length && offset[k] is null) k++;
            // участок новых слов [j, k): между временем предыдущего сохранившегося слова и следующего
            long from = result.Count > 0 ? result[^1].Offset : 0;
            long to = k < nn.Length ? offset[k]!.Value : max;
            int n = k - j, lead = result.Count > 0 ? 1 : 0;
            for (int q = 0; q < n; q++)
                result.Add(new CueWord(Math.Clamp(from + (to - from) * (q + lead) / (n + lead), 0, max), tokens[j + q]));
            j = k;
        }
        return result;
    }

    /// <summary>
    /// Заменяет текст участка [a, b) распознанными фразами (время — секунды от начала участка).
    /// Прежние реплики, середина которых попадает в участок, убираются.
    /// </summary>
    public static EditState ReplaceCuesInRange(EditState s, long a, long b, IReadOnlyList<RawCue> recognized, int sampleRate)
    {
        int next = s.NextId;
        var cues = s.Cues.Where(c => { long mid = (c.Start + c.End) / 2; return mid < a || mid >= b; }).ToList();
        foreach (var r in recognized)
        {
            long start = Math.Clamp(a + (long)Math.Round(r.Start * sampleRate), a, b - 1);
            long end = Math.Clamp(a + (long)Math.Round(r.End * sampleRate), start + 1, b);
            var words = r.Words?.Select(w => new CueWord(Math.Clamp((long)Math.Round((w.Time - r.Start) * sampleRate), 0, end - start - 1), w.Text.Trim())).ToList();
            cues.Add(new Cue(next++, start, end, r.Text, false, words is { Count: > 0 } ? words : null));
        }
        return s.With(cues: SortCues(cues), nextId: next);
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
                long ms = off + (a - seg.SrcStart), me = off + (b - seg.SrcStart);
                bool clipped = a != c.Start || b != c.End;
                var mapped = !clipped ? c with { Start = ms, End = me }
                    : c.Remap(ms, me, abs => abs >= a && abs < b ? off + (abs - seg.SrcStart) : null);
                if (mapped is null) continue;
                // реплика, разрезанная простым разделением без удаления, склеивается обратно
                if (result.Count > 0 && result[^1].Id == c.Id && result[^1].End == mapped.Start && i > 0 && s.Segments[i - 1].SrcEnd == seg.SrcStart)
                {
                    var prev = result[^1];
                    bool whole = prev.Start - (off - s.Segments[i - 1].Length) + s.Segments[i - 1].SrcStart == c.Start && b == c.End;
                    result[^1] = prev.Words is not null && mapped.Words is not null
                        ? prev with
                        {
                            End = mapped.End,
                            Text = prev.Text + " " + mapped.Text,
                            Words = prev.Words.Concat(mapped.Words.Select(w => new CueWord(w.Offset + (mapped.Start - prev.Start), w.Text))).ToList()
                        }
                        : prev with { End = mapped.End, Text = c.Text, Words = null, NeedsReview = c.NeedsReview || !whole };
                }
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
