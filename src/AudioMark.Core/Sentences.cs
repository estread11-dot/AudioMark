namespace AudioMark.Core;

/// <summary>Строка текста в плеере: слова одного предложения.</summary>
/// <param name="AfterPause">Перед строкой была долгая пауза — её отделяют пустым промежутком.</param>
public sealed record TextLine(IReadOnlyList<TrackWord> Words, bool AfterPause);

/// <summary>Разбиение текста на предложения: в плеерах каждое предложение начинается с новой строки.</summary>
public static class Sentences
{
    /// <summary>Сокращения, после которых точка не кончает предложение, даже если дальше заглавная буква.</summary>
    private static readonly HashSet<string> Abbreviations = new(StringComparer.OrdinalIgnoreCase)
    {
        "г", "гг", "им", "св", "прп", "свт", "блж", "мч", "вмч", "ап", "о", "прот", "свящ", "архим", "архиеп", "митр", "еп",
        "ул", "пр", "пл", "проф", "акад", "доц", "тов", "см", "ср", "ст", "гл", "рис", "табл", "стр"
    };

    private static string Bare(string word) => word.Trim().TrimEnd('»', '"', '”', '’', ')', ']');

    private static bool HasEndMark(string word) => Bare(word) is { Length: > 0 } w && w[^1] is '.' or '!' or '?' or '…';

    /// <summary>Кончается ли предложение на слове <paramref name="word"/>, если дальше идёт <paramref name="next"/>.</summary>
    public static bool EndsAfter(string word, string? next)
    {
        if (!HasEndMark(word)) return false;
        if (next is null) return true;
        // со строчной буквы предложение не начинается: «т. е. так», «„Зачем?“ — спросил он»
        foreach (char c in next)
            if (char.IsLetterOrDigit(c)) { if (char.IsLower(c)) return false; break; }
        var w = Bare(word);
        if (w[^1] != '.') return true;
        var stem = w.TrimStart('«', '"', '“', '(', '[').TrimEnd('.');
        if (stem.Length == 1 && char.IsUpper(stem[0])) return false; // инициалы: «А. С. Пушкин»
        return !Abbreviations.Contains(stem);
    }

    /// <summary>Следующее слово, в котором есть буквы или цифры (отдельно стоящее тире не в счёт).</summary>
    private static string? NextReal(IReadOnlyList<string> words, int from)
    {
        for (int i = from; i < words.Count; i++)
            if (words[i].Any(char.IsLetterOrDigit)) return words[i];
        return null;
    }

    /// <summary>Текст без таймкодов → по одному предложению в строке.</summary>
    public static List<string> Split(string text)
    {
        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var lines = new List<string>();
        int start = 0;
        for (int i = 0; i < words.Length; i++)
        {
            if (i + 1 < words.Length && !EndsAfter(words[i], NextReal(words, i + 1))) continue;
            lines.Add(string.Join(' ', words[start..(i + 1)]));
            start = i + 1;
        }
        return lines;
    }

    /// <summary>
    /// Слова отрезка по строкам. Если в тексте есть пунктуация, строка — это предложение (пауза внутри предложения
    /// её не разрывает). Если пунктуации нет (автоматические субтитры), строки делятся по паузам.
    /// </summary>
    public static List<TextLine> Lines(IReadOnlyList<TrackCue> cues)
    {
        var words = new List<TrackWord>();
        var pause = new List<double>(); // пауза перед словом: известна только на границе реплик
        double prevEnd = cues.Count > 0 ? cues[0].Start : 0;
        foreach (var cue in cues)
        {
            double gap = Math.Max(0, cue.Start - prevEnd);
            foreach (var w in cue.WordsOrEstimate())
            {
                if (w.Text.Trim().Length == 0) continue;
                words.Add(w);
                pause.Add(gap);
                gap = 0;
            }
            prevEnd = cue.End;
        }

        var texts = words.Select(w => w.Text).ToList();
        bool punctuated = texts.Count(HasEndMark) * 40 >= texts.Count;
        var lines = new List<TextLine>();
        var line = new List<TrackWord>();
        bool afterPause = false;
        for (int i = 0; i < words.Count; i++)
        {
            if (line.Count > 0 && (EndsAfter(texts[i - 1], NextReal(texts, i)) || line.Count >= 120
                                   || !punctuated && (pause[i] > 1.5 || line.Count >= 40)))
            {
                lines.Add(new TextLine(line, afterPause));
                line = [];
                afterPause = pause[i] > 2;
            }
            line.Add(words[i]);
        }
        if (line.Count > 0) lines.Add(new TextLine(line, afterPause));
        return lines;
    }
}
