// Перенесено из программы «МедиаСейф» того же автора.
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AudioMark.Core.Telegram;

/// <summary>Канал к TDLib, официальной библиотеке Telegram. В тестах вместо неё стоит поддельная.</summary>
public interface ITdTransport
{
    /// <summary>Заводит новый экземпляр. Он оживает с первого запроса.</summary>
    int Open();

    void Send(int client, string request);

    /// <summary>Следующее сообщение или null, если за отведённое время ничего не пришло.</summary>
    string? Receive(double timeoutSeconds);
}

/// <summary>Запросы к TDLib с ответами и подписка на её события.</summary>
public sealed class TdClient(ITdTransport transport)
{
    private const double ReceiveSeconds = 10;

    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> answers = new();
    private readonly ConcurrentDictionary<string, Action<JsonElement>> listeners = new();
    private readonly Lock opening = new();
    private long lastId;
    private Thread? receiver;
    private volatile int client;

    /// <summary>События приходят по одному и по порядку. Обработчик не должен ждать ответов TDLib.</summary>
    public void On(string update, Action<JsonElement> listener) =>
        listeners.AddOrUpdate(update, listener, (_, others) => others + listener);

    public void Off(string update, Action<JsonElement> listener) =>
        listeners.AddOrUpdate(update, static (_, _) => _ => { }, static (_, all, gone) => (all - gone) ?? (_ => { }), listener);

    public void Open()
    {
        lock (opening)
        {
            client = transport.Open();
            if (receiver is null)
            {
                receiver = new Thread(ReceiveForever) { IsBackground = true, Name = "tdlib" };
                receiver.Start();
            }
            transport.Send(client, """{"@type":"getAuthorizationState"}""");
        }
    }

    public Task<JsonElement> Call(string function, params (string Name, JsonNode? Value)[] fields) =>
        Call(Td.Make(function, fields));

    public async Task<JsonElement> Call(JsonObject request)
    {
        var id = Interlocked.Increment(ref lastId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        answers[id] = answer;
        request["@extra"] = id;
        transport.Send(client, request.Text());
        try
        {
            var result = await answer.Task.ConfigureAwait(false);
            return result.Type() == "error" ? throw new TdError(result.Int("code"), result.Str("message")) : result;
        }
        finally
        {
            answers.TryRemove(id, out _);
        }
    }

    private void ReceiveForever()
    {
        while (true)
            if (transport.Receive(ReceiveSeconds) is { } text) Dispatch(text);
    }

    private void Dispatch(string text)
    {
        // Telegram присылает события обо всех чатах аккаунта. Ненужные отбрасываем, не разбирая.
        listeners.TryGetValue(TypeOf(text), out var interested);
        if (interested is null && text.StartsWith("{\"@type\":\"update", StringComparison.Ordinal)) return;

        using var document = JsonDocument.Parse(text);
        var message = document.RootElement.Clone();
        if (message.TryGetProperty("@extra", out var extra) && extra.TryGetInt64(out var id))
        {
            if (answers.TryGetValue(id, out var answer)) answer.TrySetResult(message);
        }
        else if (message.Int("@client_id") == client)
        {
            interested?.Invoke(message);
        }
    }

    private static string TypeOf(string text)
    {
        const string mark = "\"@type\":\"";
        var start = text.IndexOf(mark, StringComparison.Ordinal);
        if (start < 0) return "";
        start += mark.Length;
        var end = text.IndexOf('"', start);
        return end < 0 ? "" : text[start..end];
    }
}
