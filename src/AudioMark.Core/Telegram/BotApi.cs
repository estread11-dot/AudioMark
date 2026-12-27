using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AudioMark.Core.Telegram;

/// <summary>Отказ сервера ботов. Код 401 — у бота сменили доступ, 400 и 403 — нет группы или прав.</summary>
public sealed class BotError(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// Маленькая часть Bot API: прочесть закреплённый список и скачать файлы. Обычный HTTPS, поэтому слушателю не нужны ни
/// аккаунт Telegram, ни api_id.
/// </summary>
public sealed partial class BotApi(string token)
{
    /// <summary>Больше боту скачать не дают; такие файлы делятся на части.</summary>
    public const int MaxDownload = 20_000_000;

    /// <summary>Адрес сервера. Меняется только в проверках.</summary>
    public static string Server { get; set; } = "https://api.telegram.org";

    private static readonly HttpClient Http = new(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5), AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(100) };

    [GeneratedRegex(@"^\d{5,20}:[A-Za-z0-9_-]{20,200}$")]
    private static partial Regex TokenRx();
    public static bool LooksLikeToken(string text) => TokenRx().IsMatch(text);

    public long Id => long.Parse(token.AsSpan(0, token.IndexOf(':')));

    public async Task<JsonElement> CallAsync(string method, object? args, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var answer = await Http.PostAsJsonAsync($"{Server}/bot{token}/{method}", args ?? new { }, ct).ConfigureAwait(false);
            JsonElement root;
            try
            {
                using var doc = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
                root = doc.RootElement.Clone();
            }
            catch (JsonException) { throw new HttpRequestException($"Сервер Telegram ответил непонятно ({(int)answer.StatusCode})."); }
            if (root.Bool("ok")) return root.GetProperty("result");
            int wait = root.Obj("parameters")?.Int("retry_after") ?? 0;
            if (wait is > 0 and <= 30 && attempt < 3) { await Task.Delay(TimeSpan.FromSeconds(wait), ct).ConfigureAwait(false); continue; }
            throw new BotError(root.Int("error_code"), root.Str("description"));
        }
    }

    /// <summary>Скачивает файл целиком в поток, считая байты.</summary>
    public async Task DownloadAsync(string fileId, Stream target, Action<long>? progress, CancellationToken ct)
    {
        var info = await CallAsync("getFile", new { file_id = fileId }, ct).ConfigureAwait(false);
        using var answer = await Http.GetAsync($"{Server}/file/bot{token}/{info.Str("file_path")}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!answer.IsSuccessStatusCode) throw new BotError((int)answer.StatusCode, "Файл не скачивается.");
        await using var source = await answer.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        var buffer = new byte[128 * 1024];
        long done = 0;
        for (int n; (n = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0;)
        {
            await target.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            progress?.Invoke(done += n);
        }
    }
}
