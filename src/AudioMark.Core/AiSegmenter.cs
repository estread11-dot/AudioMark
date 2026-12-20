using System.Net.Http;
using System.Text;
using System.Text.Json;

namespace AudioMark.Core;

public sealed record AiSegment(long Start, long End, string Title);

/// <summary>Локальная модель: сервер (Ollama или LM Studio) и её имя на этом сервере.</summary>
public sealed record AiModel(string Provider, string Name)
{
    public const string Ollama = "ollama", LmStudio = "lmstudio";
    public string Key => Provider + "|" + Name;
    public override string ToString() => (Provider == LmStudio ? "LM Studio · " : "Ollama · ") + Name;
}

/// <summary>
/// Локальные серверы моделей: Ollama (http://localhost:11434) и LM Studio (http://localhost:1234).
/// Оба работают на этом компьютере — текст лекции его не покидает.
/// </summary>
public static class LocalAi
{
    public static string OllamaUrl { get; set; } = "http://127.0.0.1:11434";
    public static string LmStudioUrl { get; set; } = "http://127.0.0.1:1234";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(60) };

    /// <summary>Мгновенная проверка, слушает ли кто-нибудь порт (обращение к закрытому порту по HTTP занимает секунды).</summary>
    private static async Task<bool> PortOpenAsync(string url, CancellationToken ct)
    {
        try
        {
            var uri = new Uri(url);
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(350);
            await tcp.ConnectAsync(uri.Host, uri.Port, cts.Token).ConfigureAwait(false);
            return tcp.Connected;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static async Task<JsonDocument?> TryGetAsync(string url, CancellationToken ct)
    {
        if (!await PortOpenAsync(url, ct).ConfigureAwait(false)) return null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(6));
            return JsonDocument.Parse(await Http.GetStringAsync(url, cts.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    public static Task<bool> IsLmStudioRunningAsync(CancellationToken ct) => PortOpenAsync(LmStudioUrl, ct);
    public static Task<bool> IsOllamaRunningAsync(CancellationToken ct) => PortOpenAsync(OllamaUrl, ct);

    /// <summary>Путь к служебной программе LM Studio (lms.exe) или null, если LM Studio не установлен.</summary>
    public static string? LmsPath
    {
        get
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".lmstudio", "bin", "lms.exe");
            return File.Exists(p) ? p : Tools.Find("lms.exe");
        }
    }

    /// <summary>Включает локальный сервер LM Studio (как переключатель «Status: Running»). Возвращает true, если сервер отвечает.</summary>
    public static async Task<bool> StartLmStudioAsync(CancellationToken ct)
    {
        if (await IsLmStudioRunningAsync(ct).ConfigureAwait(false)) return true;
        if (LmsPath is not { } lms) return false;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(40));
            await ProcessRunner.RunAsync(lms, ["server", "start"], cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { ct.ThrowIfCancellationRequested(); }
        catch (System.ComponentModel.Win32Exception) { return false; }
        for (int i = 0; i < 40; i++)
        {
            if (await IsLmStudioRunningAsync(ct).ConfigureAwait(false)) return true;
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>Текстовые модели обоих серверов (без моделей-эмбеддингов). Пустой список — ни один сервер не запущен.</summary>
    public static async Task<List<AiModel>> ListModelsAsync(CancellationToken ct)
    {
        var result = new List<AiModel>();
        static bool Embedding(string name) => name.Contains("embed", StringComparison.OrdinalIgnoreCase) || name.Contains("bge", StringComparison.OrdinalIgnoreCase);

        using (var doc = await TryGetAsync(OllamaUrl + "/api/tags", ct).ConfigureAwait(false))
        {
            if (doc is not null && doc.RootElement.TryGetProperty("models", out var models))
            {
                var list = new List<(string Name, long Size)>();
                foreach (var m in models.EnumerateArray())
                {
                    string name = m.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    long size = m.TryGetProperty("size", out var s) ? s.GetInt64() : 0;
                    if (name.Length > 0 && !Embedding(name) && size >= 1_000_000_000) list.Add((name, size));
                }
                result.AddRange(list.OrderBy(m => m.Size).Select(m => new AiModel(AiModel.Ollama, m.Name)));
            }
        }
        // LM Studio: /api/v0/models показывает все скачанные модели (не только загруженные в память)
        using (var doc = await TryGetAsync(LmStudioUrl + "/api/v0/models", ct).ConfigureAwait(false)
                         ?? await TryGetAsync(LmStudioUrl + "/v1/models", ct).ConfigureAwait(false))
        {
            if (doc is not null && doc.RootElement.TryGetProperty("data", out var data))
                foreach (var m in data.EnumerateArray())
                {
                    string id = m.TryGetProperty("id", out var n) ? n.GetString() ?? "" : "";
                    string type = m.TryGetProperty("type", out var t) ? t.GetString() ?? "" : "";
                    if (id.Length > 0 && !type.Contains("embed", StringComparison.OrdinalIgnoreCase) && !Embedding(id))
                        result.Add(new AiModel(AiModel.LmStudio, id));
                }
        }
        return result;
    }

    /// <summary>Один запрос к модели с ответом строго по JSON-схеме.</summary>
    public static async Task<string> ChatJsonAsync(AiModel model, string system, string user, string schemaJson, CancellationToken ct)
    {
        using var schema = JsonDocument.Parse(schemaJson);
        var messages = new object[] { new { role = "system", content = system }, new { role = "user", content = user } };
        bool lm = model.Provider == AiModel.LmStudio;
        string url = lm ? LmStudioUrl + "/v1/chat/completions" : OllamaUrl + "/api/chat";
        string body = lm
            ? JsonSerializer.Serialize(new
            {
                model = model.Name,
                stream = false,
                temperature = 0,
                max_tokens = 1200,
                response_format = new { type = "json_schema", json_schema = new { name = "questions", strict = true, schema = schema.RootElement } },
                messages
            })
            : JsonSerializer.Serialize(new
            {
                model = model.Name,
                stream = false,
                think = false,
                format = schema.RootElement,
                options = new { temperature = 0, num_ctx = 8192 },
                messages
            });
        HttpResponseMessage resp;
        try
        {
            resp = await Http.PostAsync(url, new StringContent(body, Encoding.UTF8, "application/json"), ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException((lm ? "Сервер LM Studio" : "Сервер Ollama") + " не отвечает: " + ex.Message);
        }
        using (resp)
        {
            var text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                if (lm && text.Contains("Failed to load model", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException(
                        $"LM Studio не смог загрузить модель «{model.Name}».\n\n" +
                        "Чаще всего причина одна из двух: установленная версия LM Studio ещё не поддерживает эту модель (обновите LM Studio и его движок llama.cpp — " +
                        "кнопка «Update available» и раздел Runtime) или модели не хватает памяти. Попробуйте загрузить модель в самом LM Studio — он покажет точную причину. " +
                        "После этого повторите разметку.");
                string hint = lm && (text.Contains("context", StringComparison.OrdinalIgnoreCase) || text.Contains("token", StringComparison.OrdinalIgnoreCase))
                    ? "\n\nПохоже, не хватило длины контекста. В LM Studio при загрузке модели задайте Context Length не меньше 8192."
                    : "";
                throw new InvalidOperationException("Локальная модель вернула ошибку: " + (text.Length > 400 ? text[..400] : text) + hint);
            }
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            return lm
                ? root.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? ""
                : root.GetProperty("message").GetProperty("content").GetString() ?? "";
        }
    }
}

/// <summary>
/// Разметка записи «вопрос — ответ» по тексту субтитров: модель находит, где начинается каждый новый вопрос.
/// Результат — только предложение: границы остаются редактируемыми отрезками, звук не изменяется.
/// </summary>
public static class AiSegmenter
{
    public sealed record Line(int No, long Start, string Text);

    private const string Schema = """
        {"type":"object","properties":{"questions":{"type":"array","items":{"type":"object",
        "properties":{"line":{"type":"integer"},"title":{"type":"string"}},"required":["line","title"]}}},"required":["questions"]}
        """;

    private const string SystemPrompt =
        "Ты размечаешь расшифровку записи, в которой ведущий отвечает на вопросы слушателей. " +
        "Расшифровка — автоматические субтитры: без знаков препинания, с ошибками распознавания. " +
        "Каждая строка начинается с номера в квадратных скобках.\n" +
        "Найди строки, с которых начинается НОВЫЙ вопрос: ведущий зачитывает или пересказывает вопрос слушателя " +
        "либо явно переходит к следующему вопросу или новой теме. " +
        "Не отмечай уточнения, примеры и отступления внутри ответа на тот же вопрос. Не отмечай продолжение уже начатого вопроса.\n" +
        "Ответ — JSON вида {\"questions\":[{\"line\":номер строки, \"title\":\"суть вопроса в 3–8 словах по-русски\"}]}. " +
        "Используй только номера строк из отрывка. Если новых вопросов в отрывке нет, верни пустой список.";

    /// <summary>Склеивает короткие реплики автосубтитров в строки по 5–7 секунд (точность границы — одна строка).</summary>
    public static List<Line> BuildLines(EditState st, int sampleRate, long a, long b)
    {
        var lines = new List<Line>();
        var sb = new StringBuilder();
        long start = -1;
        foreach (var c in st.CuesOverlapping(a, b))
        {
            if (start < 0) start = Math.Max(a, c.Start);
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(c.Text.Replace('\n', ' ').Replace(">>", "").Trim());
            if (sb.Length >= 55 || c.End - start >= 7L * sampleRate)
            {
                lines.Add(new Line(lines.Count + 1, start, sb.ToString()));
                sb.Clear();
                start = -1;
            }
        }
        if (sb.Length > 0 && start >= 0) lines.Add(new Line(lines.Count + 1, start, sb.ToString()));
        return lines;
    }

    /// <summary>Окна по ~3600 знаков (помещаются и в контекст 4096, обычный для LM Studio) с перекрытием, чтобы вопрос на стыке окон не потерялся.</summary>
    public static List<(int From, int To)> BuildWindows(IReadOnlyList<Line> lines, int budget = 3600, int overlap = 6)
    {
        var windows = new List<(int, int)>();
        int i = 0;
        while (i < lines.Count)
        {
            int j = i, chars = 0;
            while (j < lines.Count && (chars < budget || j == i)) chars += lines[j++].Text.Length + 8;
            windows.Add((i, j));
            if (j >= lines.Count) break;
            i = Math.Max(i + 1, j - overlap);
        }
        return windows;
    }

    /// <summary>Превращает найденные начала вопросов в отрезки «от вопроса до следующего вопроса».</summary>
    public static List<AiSegment> ToSegments(IEnumerable<(long Start, string Title)> starts, long a, long b, int sampleRate)
    {
        var sorted = starts.Where(s => s.Start >= a && s.Start < b).OrderBy(s => s.Start).ToList();
        var merged = new List<(long Start, string Title)>();
        foreach (var s in sorted)
        {
            // одно и то же начало, найденное в двух перекрывающихся окнах
            if (merged.Count > 0 && s.Start - merged[^1].Start < 20L * sampleRate) continue;
            merged.Add(s);
        }
        var result = new List<AiSegment>();
        if (merged.Count == 0) return result;
        if (merged[0].Start - a > 20L * sampleRate) result.Add(new AiSegment(a, merged[0].Start, "Вступление"));
        for (int i = 0; i < merged.Count; i++)
        {
            string title = merged[i].Title.Trim().Trim('"', '«', '»', '.', ' ');
            if (title.Length == 0) title = $"Вопрос {i + 1}";
            if (title.Length > 80) title = title[..80].Trim();
            title = char.ToUpper(title[0]) + title[1..];
            result.Add(new AiSegment(merged[i].Start, i + 1 < merged.Count ? merged[i + 1].Start : b, title));
        }
        return result;
    }

    public static async Task<List<AiSegment>> FindQuestionsAsync(EditState st, int sampleRate, long a, long b, AiModel model,
        IProgress<OpProgress>? progress, CancellationToken ct)
    {
        var lines = BuildLines(st, sampleRate, a, b);
        if (lines.Count == 0) throw new InvalidOperationException("На этом участке нет субтитров — модели нечего читать.");
        var windows = BuildWindows(lines);
        var starts = new List<(long, string)>();
        for (int w = 0; w < windows.Count; w++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new OpProgress((double)w / windows.Count, $"Локальная модель читает текст: часть {w + 1} из {windows.Count}"));
            var (from, to) = windows[w];
            var sb = new StringBuilder("Отрывок расшифровки:\n");
            for (int i = from; i < to; i++) sb.Append('[').Append(lines[i].No).Append("] ").Append(lines[i].Text).Append('\n');
            string content = await LocalAi.ChatJsonAsync(model, SystemPrompt, sb.ToString(), Schema, ct).ConfigureAwait(false);
            try
            {
                // некоторые модели оборачивают JSON в ```json … ``` или добавляют рассуждение перед ним
                int open = content.IndexOf('{'), close = content.LastIndexOf('}');
                if (open >= 0 && close > open) content = content[open..(close + 1)];
                using var doc = JsonDocument.Parse(content);
                foreach (var q in doc.RootElement.GetProperty("questions").EnumerateArray())
                {
                    int no = q.GetProperty("line").GetInt32();
                    if (no < lines[from].No || no > lines[to - 1].No) continue; // выдуманный номер строки
                    // первые строки не первого окна — перекрытие: их уже видело предыдущее окно в полном контексте
                    if (w > 0 && no < lines[from].No + 2) continue;
                    starts.Add((lines[no - 1].Start, q.TryGetProperty("title", out var t) ? t.GetString() ?? "" : ""));
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                // модель ответила не по схеме — пропускаем эту часть, остальные обрабатываем
            }
        }
        progress?.Report(new OpProgress(1, "Разметка готова"));
        return ToSegments(starts, a, b, sampleRate);
    }
}
