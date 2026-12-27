using System.Globalization;
using System.Text.RegularExpressions;

namespace AudioMark.Core;

/// <summary>Дата выпуска лекции: по ней плееры раскладывают отрезки в календаре.</summary>
public static partial class ReleaseDate
{
    private static readonly string[] Months = ["янв", "фев", "мар", "апр", "ма", "июн", "июл", "авг", "сен", "окт", "ноя", "дек"];

    [GeneratedRegex(@"(?<!\d)(\d{1,2})[.\-_/](\d{1,2})[.\-_/](\d{4}|\d{2})(?!\d)")]
    private static partial Regex DayFirst();
    [GeneratedRegex(@"(?<!\d)(\d{4})[.\-_/](\d{1,2})[.\-_/](\d{1,2})(?!\d)")]
    private static partial Regex YearFirst();
    [GeneratedRegex(@"(?<!\d)(\d{1,2})\s+(янв|фев|мар|апр|ма[яй]|июн|июл|авг|сен|окт|ноя|дек)[а-я]*\.?\s+(\d{4})(?!\d)", RegexOptions.IgnoreCase)]
    private static partial Regex InWords();

    /// <summary>Дата в названии: «26.12.2026», «2026-12-26», «26 декабря 2026». Время вида 00-48-54 датой не считается.</summary>
    public static DateOnly? InText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        if (YearFirst().Match(text) is { Success: true } y && Make(y.Groups[1].Value, y.Groups[2].Value, y.Groups[3].Value) is { } a) return a;
        if (InWords().Match(text) is { Success: true } w)
        {
            int month = Array.FindIndex(Months, m => w.Groups[2].Value.StartsWith(m, StringComparison.OrdinalIgnoreCase)) + 1;
            // «мар» и «ма(й)» начинаются одинаково: март стоит в списке раньше
            if (Make(w.Groups[3].Value, month.ToString(), w.Groups[1].Value) is { } b) return b;
        }
        foreach (Match d in DayFirst().Matches(text))
            if (Make(d.Groups[3].Value, d.Groups[2].Value, d.Groups[1].Value) is { } c) return c;
        return null;
    }

    private static DateOnly? Make(string year, string month, string day)
    {
        int y = int.Parse(year), m = int.Parse(month), d = int.Parse(day);
        if (y < 100) y += 2000;
        return y is >= 1950 and <= 2100 && m is >= 1 and <= 12 && d >= 1 && d <= DateTime.DaysInMonth(y, m) ? new DateOnly(y, m, d) : null;
    }

    /// <summary>То, что ввели в поле даты. Пустая строка — даты нет.</summary>
    public static bool TryParse(string text, out DateOnly? date)
    {
        date = null;
        if (text.Trim().Length == 0) return true;
        if (InText(text) is not { } found) return false;
        date = found;
        return true;
    }

    public static string Show(DateOnly? date) => date?.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) ?? "";
    internal static string? ToMeta(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    internal static DateOnly? FromMeta(string? text) => DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static readonly string[] Nominative = ["Январь", "Февраль", "Март", "Апрель", "Май", "Июнь", "Июль", "Август", "Сентябрь", "Октябрь", "Ноябрь", "Декабрь"];
    private static readonly string[] Genitive = ["января", "февраля", "марта", "апреля", "мая", "июня", "июля", "августа", "сентября", "октября", "ноября", "декабря"];

    /// <summary>«Декабрь 2026».</summary>
    public static string MonthTitle(DateOnly date) => $"{Nominative[date.Month - 1]} {date.Year}";
    /// <summary>«26 декабря 2026».</summary>
    public static string DayTitle(DateOnly date) => $"{date.Day} {Genitive[date.Month - 1]} {date.Year}";
}

/// <summary>Календарь выпусков: сколько отрезков в каждый день и как месяцы раскладываются по неделям.</summary>
public static class ReleaseCalendar
{
    public static SortedDictionary<DateOnly, int> Days(IEnumerable<TrackItem> tracks) =>
        new(tracks.GroupBy(t => t.Day).ToDictionary(g => g.Key, g => g.Count()));

    /// <summary>Месяцы от первого выпуска до последнего, по порядку; пустые в середине тоже есть, но не больше 24 подряд.</summary>
    public static List<DateOnly> Months(IEnumerable<DateOnly> days)
    {
        var filled = days.Select(d => new DateOnly(d.Year, d.Month, 1)).Distinct().Order().ToList();
        var result = new List<DateOnly>();
        foreach (var m in filled)
        {
            // длинный разрыв (файл со старой датой) не превращается в сотни пустых месяцев
            if (result.Count > 0 && m <= result[^1].AddMonths(24))
                for (var gap = result[^1].AddMonths(1); gap < m; gap = gap.AddMonths(1)) result.Add(gap);
            result.Add(m);
        }
        return result;
    }

    /// <summary>Сколько пустых клеток перед первым числом (неделя с понедельника).</summary>
    public static int Offset(DateOnly month) => ((int)month.DayOfWeek + 6) % 7;

    /// <summary>Порядок списка: свежие выпуски выше, внутри выпуска — как в лекции.</summary>
    public static List<T> Sorted<T>(IEnumerable<T> tracks, Func<T, TrackItem> of) => tracks.Select(t => (Track: t, Item: of(t)))
        .OrderByDescending(x => x.Item.Day).ThenBy(x => x.Item.Lecture, StringComparer.CurrentCulture)
        .ThenBy(x => x.Item.SourceStartSec ?? double.MaxValue).ThenBy(x => x.Item.Range, StringComparer.Ordinal).ThenBy(x => x.Item.Title, StringComparer.CurrentCulture)
        .Select(x => x.Track).ToList();
}
