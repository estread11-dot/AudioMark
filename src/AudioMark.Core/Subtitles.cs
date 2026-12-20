using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace AudioMark.Core;

public enum SubtitleKind { None, Author, Auto, AutoTranslated, Manual }

/// <summary>Реплика с временем в секундах (до привязки к частоте дискретизации).</summary>
/// <param name="Words">Время каждого слова в секундах от начала записи, если оно есть в файле.</param>
public sealed record RawCue(double Start, double End, string Text, IReadOnlyList<RawWord>? Words = null);

public sealed record RawWord(double Time, string Text);

public static partial class TimeFmt
{
    /// <summary>ЧЧ:ММ:СС (с округлением до секунды).</summary>
    public static string Hms(double seconds)
    {
        long t = (long)Math.Round(Math.Max(0, seconds), MidpointRounding.AwayFromZero);
        return $"{t / 3600:00}:{t / 60 % 60:00}:{t % 60:00}";
    }

    /// <summary>ЧЧ:ММ:СС.мс</summary>
    public static string HmsMs(double seconds, char sep = '.')
    {
        long ms = (long)Math.Round(Math.Max(0, seconds) * 1000, MidpointRounding.AwayFromZero);
        return $"{ms / 3600000:00}:{ms / 60000 % 60:00}:{ms / 1000 % 60:00}{sep}{ms % 1000:000}";
    }

    /// <summary>Вид для имён файлов Windows: ЧЧ-ММ-СС (без двоеточий).</summary>
    public static string FileHms(double seconds) => Hms(seconds).Replace(':', '-');

    /// <summary>Разбор времени: «47:11», «00:47:11.250», «1:02:03,5», «95.5» (секунды).</summary>
    public static bool TryParse(string? text, out double seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Replace(',', '.').Split(':');
        if (parts.Length > 3) return false;
        double total = 0;
        foreach (var p in parts)
        {
            if (!double.TryParse(p, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || v < 0) return false;
            total = total * 60 + v;
        }
        seconds = total;
        return true;
    }
}

public static partial class SubtitleParser
{
    [GeneratedRegex(@"(?:(\d+):)?(\d{1,2}):(\d{2})[.,](\d{1,3})\s*-->\s*(?:(\d+):)?(\d{1,2}):(\d{2})[.,](\d{1,3})")]
    private static partial Regex TimingRx();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex TagRx();

    [GeneratedRegex(@"<\d+:\d{2}:\d{2}\.\d{3}>|<c[.>]")]
    private static partial Regex RollingTagRx();

    [GeneratedRegex(@"\{\\[^}]*\}")]
    private static partial Regex AssTagRx();

    [GeneratedRegex(@"<(\d+):(\d{2}):(\d{2})\.(\d{3})>")]
    private static partial Regex WordTimeRx();

    /// <summary>
    /// Время слов из строк с пословными метками (автосубтитры YouTube и расшифровки AudioMark):
    /// «слово&lt;00:00:01.000&gt;&lt;c&gt; слово&lt;/c&gt;…». Слова до первой метки начинаются вместе с репликой.
    /// </summary>
    private static List<RawWord>? ExtractWords(IEnumerable<string> lines, double cueStart)
    {
        var words = new List<RawWord>();
        bool tagged = false;
        foreach (var line in lines)
        {
            if (!RollingTagRx().IsMatch(line)) continue;
            tagged = true;
            double t = cueStart;
            int pos = 0;
            void Add(string segment)
            {
                foreach (var w in CleanLine(segment).Split(' ', StringSplitOptions.RemoveEmptyEntries)) words.Add(new RawWord(t, w));
            }
            foreach (Match m in WordTimeRx().Matches(line))
            {
                Add(line[pos..m.Index]);
                t = Math.Max(cueStart, int.Parse(m.Groups[1].Value) * 3600 + int.Parse(m.Groups[2].Value) * 60 + int.Parse(m.Groups[3].Value) + int.Parse(m.Groups[4].Value) / 1000.0);
                pos = m.Index + m.Length;
            }
            Add(line[pos..]);
        }
        return tagged && words.Count > 0 ? words : null;
    }

    public static List<RawCue> ParseFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Parse(DecodeText(bytes));
    }

    public static string DecodeText(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE) return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(1251).GetString(bytes); // старые русские SRT
        }
    }

    /// <summary>Разбор SRT или VTT (включая «бегущие» автоматические субтитры YouTube).</summary>
    public static List<RawCue> Parse(string content)
    {
        var lines = content.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool isVtt = content.TrimStart('\uFEFF', ' ', '\n').StartsWith("WEBVTT", StringComparison.Ordinal);
        var blocks = new List<(double s, double e, List<string> text)>();
        int i = 0;
        while (i < lines.Length)
        {
            var m = TimingRx().Match(lines[i]);
            if (!m.Success) { i++; continue; }
            double s = ToSec(m, 1), e = ToSec(m, 5);
            i++;
            var text = new List<string>();
            // В VTT от YouTube внутри реплики встречается строка из одного пробела — это не разделитель.
            while (i < lines.Length && (isVtt ? lines[i].Length > 0 : lines[i].Trim().Length > 0))
            {
                if (TimingRx().IsMatch(lines[i])) break;
                text.Add(lines[i]);
                i++;
            }
            blocks.Add((s, e, text));
        }

        bool rolling = blocks.Count(b => b.text.Any(l => RollingTagRx().IsMatch(l))) > blocks.Count / 4;
        var result = new List<RawCue>();
        foreach (var (s, e, text) in blocks)
        {
            IEnumerable<string> use = text;
            if (rolling)
            {
                // В автоматических субтитрах YouTube новая строка содержит пословные теги,
                // остальные строки повторяют предыдущую реплику.
                use = text.Where(l => RollingTagRx().IsMatch(l));
            }
            var clean = string.Join(" ", use.Select(CleanLine).Where(l => l.Length > 0));
            if (clean.Length == 0 || e <= s) continue;
            if (result.Count > 0 && result[^1].Text == clean && Math.Abs(result[^1].End - s) < 0.05)
            {
                result[^1] = result[^1] with { End = e };
                continue;
            }
            result.Add(new RawCue(s, e, clean, ExtractWords(use, s)));
        }
        result.Sort((x, y) => x.Start.CompareTo(y.Start));
        if (rolling)
        {
            // бегущие реплики перекрываются: обрезаем конец по началу следующей
            for (int k = 0; k + 1 < result.Count; k++)
                if (result[k].End > result[k + 1].Start && result[k + 1].Start > result[k].Start)
                    result[k] = result[k] with { End = result[k + 1].Start };
        }
        return result;
    }

    private static string CleanLine(string line)
    {
        line = TagRx().Replace(line, "");
        line = AssTagRx().Replace(line, "");
        line = System.Net.WebUtility.HtmlDecode(line);
        return Regex.Replace(line, @"\s+", " ").Trim();
    }

    private static double ToSec(Match m, int g)
    {
        int h = m.Groups[g].Success ? int.Parse(m.Groups[g].Value) : 0;
        int min = int.Parse(m.Groups[g + 1].Value);
        int sec = int.Parse(m.Groups[g + 2].Value);
        int ms = int.Parse(m.Groups[g + 3].Value.PadRight(3, '0'));
        return h * 3600 + min * 60 + sec + ms / 1000.0;
    }

    public static List<Cue> ToCues(IEnumerable<RawCue> raw, int sampleRate, long totalFrames)
    {
        var list = new List<Cue>();
        int id = 1;
        foreach (var r in raw)
        {
            long s = (long)Math.Round(r.Start * sampleRate), e = (long)Math.Round(r.End * sampleRate);
            if (s >= totalFrames) continue;
            e = Math.Min(e, totalFrames);
            if (e <= s) continue;
            var words = r.Words?.Select(w => new CueWord(Math.Clamp((long)Math.Round((w.Time - r.Start) * sampleRate), 0, e - s - 1), w.Text)).ToList();
            list.Add(new Cue(id++, s, e, r.Text, false, words is { Count: > 0 } ? words : null));
        }
        return list;
    }

    /// <summary>Ищет одноимённый файл субтитров рядом с аудио: name.srt, name.vtt, name.ru.srt, name.ru.vtt…</summary>
    public static string? FindSidecar(string mediaPath)
    {
        var dir = Path.GetDirectoryName(mediaPath);
        if (dir is null || !Directory.Exists(dir)) return null;
        var stem = Path.GetFileNameWithoutExtension(mediaPath);
        foreach (var suffix in new[] { ".ru", ".rus", ".ru-orig", "", ".ru-RU" })
            foreach (var ext in new[] { ".srt", ".vtt" })
            {
                var p = Path.Combine(dir, stem + suffix + ext);
                if (File.Exists(p)) return p;
            }
        return null;
    }
}

public static class SubtitleWriter
{
    public static string Srt(IEnumerable<Cue> cues, int sampleRate)
    {
        var sb = new StringBuilder();
        int n = 1;
        foreach (var c in cues)
        {
            sb.Append(n++).Append("\r\n");
            sb.Append(TimeFmt.HmsMs((double)c.Start / sampleRate, ',')).Append(" --> ")
              .Append(TimeFmt.HmsMs((double)c.End / sampleRate, ',')).Append("\r\n");
            sb.Append(c.Text).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    public static string Vtt(IEnumerable<Cue> cues, int sampleRate)
    {
        var sb = new StringBuilder("WEBVTT\r\n\r\n");
        foreach (var c in cues)
        {
            sb.Append(TimeFmt.HmsMs((double)c.Start / sampleRate)).Append(" --> ")
              .Append(TimeFmt.HmsMs((double)c.End / sampleRate)).Append("\r\n");
            sb.Append(c.Words is { Count: > 0 } w ? TaggedLine(w.Select(x => ((double)(c.Start + x.Offset) / sampleRate, x.Text))) : c.Text).Append("\r\n\r\n");
        }
        return sb.ToString();
    }

    /// <summary>Строка с пословными метками времени в том же виде, что у автосубтитров YouTube: её читают обычные плееры (метки игнорируются) и AudioMark.</summary>
    public static string TaggedLine(IEnumerable<(double Time, string Text)> words)
    {
        var sb = new StringBuilder();
        bool first = true;
        foreach (var (time, text) in words)
        {
            string safe = text.Replace("<", "‹").Replace(">", "›");
            if (first) sb.Append("<c>").Append(safe).Append("</c>");
            else sb.Append('<').Append(TimeFmt.HmsMs(time)).Append("><c> ").Append(safe).Append("</c>");
            first = false;
        }
        return sb.ToString();
    }

    /// <summary>VTT из фраз с временем в секундах (расшифровка речи).</summary>
    public static string VttRaw(IEnumerable<RawCue> cues)
    {
        var sb = new StringBuilder("WEBVTT\r\n\r\n");
        foreach (var c in cues)
        {
            sb.Append(TimeFmt.HmsMs(c.Start)).Append(" --> ").Append(TimeFmt.HmsMs(c.End)).Append("\r\n");
            sb.Append(c.Words is { Count: > 0 } w ? TaggedLine(w.Select(x => (x.Time, x.Text))) : c.Text).Append("\r\n\r\n");
        }
        return sb.ToString();
    }
}
