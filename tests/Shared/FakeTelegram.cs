using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AudioMark.Core.Telegram;

namespace AudioMark.Tests;

/// <summary>
/// Учебный Telegram для проверок: библиотека владельца (TDLib) и сервер ботов поверх одних и тех же групп. Наружу ничего
/// не выходит, слушает только этот компьютер. Подходят любые ключи и номер, любой код, кроме 00000; облачный пароль — 1234.
/// </summary>
public sealed class FakeTelegram : ITdTransport, IDisposable
{
    public const string BotToken = "7000000001:" + "AAFakeTokenForChecks_0123456789abcde"; // выдуманный: склеен из частей, чтобы его не приняли за настоящий
    private const long BotId = 7000000001;
    public const string BotName = "audiomark_check_bot";

    private sealed class Message { public long Id; public string Name = ""; public byte[] Data = []; public string FileId = ""; }
    private sealed class Chat { public long Id; public string Title = ""; public Dictionary<long, Message> Messages = []; public long Pinned; public JsonObject? BotRights; }

    private readonly BlockingCollection<string> _out = [];
    private readonly Dictionary<long, Chat> _chats = [];
    private readonly List<(long Id, JsonObject Post)> _updates = [];
    private readonly HttpListener _http = new();
    private readonly Lock _gate = new();
    private int _client, _next = 1;
    private long _nextUpdate = 100, _nextMessage = 1;

    public string Address { get; }
    /// <summary>Токен сменили: прежний больше не действует.</summary>
    public bool TokenRevoked { get; set; }
    /// <summary>Столько следующих отправок закончатся отказом.</summary>
    public int FailUploads { get; set; }
    public int Uploads { get; private set; }
    public long LastChat { get; private set; }
    public bool SignedIn { get; set; }
    public List<string> Requests { get; } = [];

    public FakeTelegram(int port)
    {
        Address = $"http://localhost:{port}";
        _http.Prefixes.Add(Address + "/");
        _http.Start();
        _ = Task.Run(async () =>
        {
            while (_http.IsListening)
            {
                HttpListenerContext c;
                try { c = await _http.GetContextAsync(); }
                catch (Exception) { return; }
                _ = Task.Run(() => Serve(c));
            }
        });
    }

    public void Dispose() => _http.Close();

    /// <summary>Что лежит в группе: имена и содержимое файлов.</summary>
    public List<(string Name, byte[] Data)> Files(long chat) { lock (_gate) return _chats[chat].Messages.Values.Select(m => (m.Name, m.Data)).ToList(); }
    public JsonObject? RightsOf(long chat) { lock (_gate) return _chats[chat].BotRights; }

    // ---------- TDLib ----------

    public int Open() => ++_client;

    public string? Receive(double timeoutSeconds) => _out.TryTake(out var text, TimeSpan.FromSeconds(timeoutSeconds)) ? text : null;

    private void Emit(JsonObject o) { o["@client_id"] = _client; _out.Add(o.Text()); }
    private void Auth(string state, params (string, JsonNode?)[] more) => Emit(Td.Make("updateAuthorizationState", ("authorization_state", Td.Make(state, more))));

    public void Send(int client, string request)
    {
        using var doc = JsonDocument.Parse(request);
        var q = doc.RootElement.Clone();
        lock (_gate) Requests.Add(q.Type());
        JsonObject answer;
        Action? then = null;
        try { answer = Handle(q, out then); }
        catch (TdError e) { answer = Td.Make("error", ("code", e.Code), ("message", e.Message)); }
        if (q.TryGetProperty("@extra", out var extra)) { answer["@extra"] = extra.GetInt64(); Emit(answer); }
        then?.Invoke();
    }

    private JsonObject Handle(JsonElement q, out Action? then)
    {
        then = null;
        JsonObject ok = Td.Make("ok");
        lock (_gate)
            switch (q.Type())
            {
                case "getAuthorizationState": then = () => Auth("authorizationStateWaitTdlibParameters"); return ok;
                case "setTdlibParameters":
                    if (q.Str("api_hash").Contains("bad")) throw new TdError(400, "API_ID_INVALID");
                    then = () => { if (SignedIn) Auth("authorizationStateReady"); else Auth("authorizationStateWaitPhoneNumber"); };
                    return ok;
                case "setAuthenticationPhoneNumber":
                    if (q.Str("phone_number").Count(char.IsDigit) < 7) throw new TdError(400, "PHONE_NUMBER_INVALID");
                    string phone = q.Str("phone_number");
                    then = () => Auth("authorizationStateWaitCode", ("code_info", Td.Make("authenticationCodeInfo", ("phone_number", phone), ("type", Td.Make("authenticationCodeTypeTelegramMessage", ("length", 5))))));
                    return ok;
                case "checkAuthenticationCode":
                    if (q.Str("code") == "00000") throw new TdError(400, "PHONE_CODE_INVALID");
                    then = () => Auth("authorizationStateWaitPassword", ("password_hint", "четыре цифры"));
                    return ok;
                case "checkAuthenticationPassword":
                    if (q.Str("password") != "1234") throw new TdError(400, "PASSWORD_HASH_INVALID");
                    SignedIn = true;
                    then = () => Auth("authorizationStateReady");
                    return ok;
                case "getMe": return Td.Make("user", ("id", 1), ("first_name", "Учебный"), ("last_name", "аккаунт"));
                case "close" or "destroy" or "logOut":
                    if (q.Type() == "logOut") SignedIn = false;
                    then = () => Auth("authorizationStateClosed");
                    return ok;
                case "createNewSupergroupChat":
                    if (!q.Bool("is_channel")) throw new TdError(400, "ждали закрытый канал");
                    var made = new Chat { Id = -1_000_000_000_000 - 5_000 - _chats.Count, Title = q.Str("title") };
                    _chats[made.Id] = made;
                    LastChat = made.Id;
                    return Td.Make("chat", ("id", made.Id), ("title", made.Title));
                case "getChat": return Td.Make("chat", ("id", Find(q).Id), ("title", Find(q).Title));
                case "loadChats": throw new TdError(404, "Not Found");
                case "setChatMessageAutoDeleteTime": return ok;
                case "searchPublicChat":
                    if (!q.Str("username").Equals(BotName, StringComparison.OrdinalIgnoreCase)) throw new TdError(400, "USERNAME_NOT_OCCUPIED");
                    return Td.Make("chat", ("id", BotId), ("type", Td.Make("chatTypePrivate", ("user_id", BotId))));
                case "setChatMemberStatus":
                    if (q.Obj("status")?.Type() != "chatMemberStatusAdministrator" || q.Obj("member_id")?.Long("user_id") != BotId) throw new TdError(400, "USER_ID_INVALID");
                    Find(q).BotRights = JsonNode.Parse(q.Obj("status")!.Value.GetProperty("rights").GetRawText())!.AsObject();
                    return ok;
                case "sendMessage": return Upload(q, out then);
                case "pinChatMessage":
                    if (!Find(q).Messages.ContainsKey(q.Long("message_id"))) throw new TdError(400, "MESSAGE_ID_INVALID");
                    Find(q).Pinned = q.Long("message_id");
                    return ok;
                case "deleteMessages":
                    foreach (var id in q.List("message_ids")) Find(q).Messages.Remove(id.GetInt64());
                    return ok;
                default: throw new TdError(400, "Учебный Telegram не знает " + q.Type());
            }
    }

    private Chat Find(JsonElement q) => _chats.TryGetValue(q.Long("chat_id"), out var c) ? c : throw new TdError(400, "Chat not found");

    private JsonObject Upload(JsonElement q, out Action then)
    {
        var chat = Find(q);
        string path = q.Obj("input_message_content")!.Value.Obj("document")!.Value.Obj("document")!.Value.Str("path");
        var data = File.ReadAllBytes(path);
        long temp = (_nextMessage << 20) + _next;
        int file = _next++;
        JsonObject Doc() => Td.Make("messageDocument", ("document", Td.Make("document", ("file_name", Path.GetFileName(path)), ("document", Td.Make("file", ("id", file), ("size", data.Length))))));
        bool fail = FailUploads > 0;
        if (fail) FailUploads--;
        then = () => _ = Task.Run(async () =>
        {
            for (int i = 1; i <= 3; i++)
            {
                await Task.Delay(Delay);
                Emit(Td.Make("updateFile", ("file", Td.Make("file", ("id", file), ("size", data.Length), ("remote", Td.Make("remoteFile", ("uploaded_size", data.Length * i / 3)))))));
            }
            if (fail) { Emit(Td.Make("updateMessageSendFailed", ("old_message_id", temp), ("message", Td.Make("message", ("id", temp), ("chat_id", chat.Id))), ("error", Td.Make("error", ("code", 500), ("message", "Internal Server Error"))))); return; }
            lock (_gate)
            {
                Uploads++;
                var m = new Message { Id = _nextMessage++ << 20, Name = Path.GetFileName(path), Data = data, FileId = "F" + Guid.NewGuid().ToString("N") };
                chat.Messages[m.Id] = m;
                if (chat.BotRights is not null)
                    _updates.Add((_nextUpdate, new JsonObject { ["update_id"] = _nextUpdate++, ["channel_post"] = Post(chat, m) }));
                Emit(Td.Make("updateMessageSendSucceeded", ("old_message_id", temp), ("message", Td.Make("message", ("id", m.Id), ("chat_id", chat.Id), ("content", Doc())))));
            }
        });
        return Td.Make("message", ("id", temp), ("chat_id", chat.Id), ("content", Doc()));
    }

    /// <summary>Сколько длится треть отправки.</summary>
    public int Delay { get; set; } = 1;

    // ---------- сервер ботов ----------

    private static JsonObject Post(Chat chat, Message m) => new()
    {
        ["message_id"] = m.Id >> 20, ["chat"] = new JsonObject { ["id"] = chat.Id, ["type"] = "channel" },
        ["document"] = new JsonObject { ["file_id"] = m.FileId, ["file_name"] = m.Name, ["file_size"] = m.Data.Length }
    };

    private void Serve(HttpListenerContext c)
    {
        try
        {
            string path = Uri.UnescapeDataString(c.Request.Url!.AbsolutePath);
            if (path.StartsWith("/file/bot"))
            {
                string id = path[(path.LastIndexOf('/') + 1)..];
                byte[]? data;
                lock (_gate) data = TokenRevoked || !path.Contains(BotToken) ? null : _chats.Values.SelectMany(x => x.Messages.Values).FirstOrDefault(m => m.FileId == id)?.Data;
                if (data is null) { c.Response.StatusCode = 404; c.Response.Close(); return; }
                c.Response.OutputStream.Write(data);
                c.Response.Close();
                return;
            }
            string method = path[(path.LastIndexOf('/') + 1)..];
            using var reader = new StreamReader(c.Request.InputStream);
            string body = reader.ReadToEnd();
            using var doc = JsonDocument.Parse(body.Length == 0 ? "{}" : body);
            var (code, answer) = path.StartsWith($"/bot{BotToken}/") && !TokenRevoked ? Bot(method, doc.RootElement) : (401, "Unauthorized");
            var reply = code == 200 ? new JsonObject { ["ok"] = true, ["result"] = (JsonNode)answer } : new JsonObject { ["ok"] = false, ["error_code"] = code, ["description"] = answer.ToString() };
            var bytes = Encoding.UTF8.GetBytes(reply.ToJsonString());
            c.Response.StatusCode = code;
            c.Response.OutputStream.Write(bytes);
            c.Response.Close();
        }
        catch (Exception) { try { c.Response.Abort(); } catch (Exception) { /* соединение уже закрыто */ } }
    }

    private (int, object) Bot(string method, JsonElement q)
    {
        lock (_gate)
        {
            Chat? chat = _chats.GetValueOrDefault(q.Long("chat_id"));
            bool member = chat?.BotRights is not null;
            switch (method)
            {
                case "getMe": return (200, new JsonObject { ["id"] = BotId, ["is_bot"] = true, ["username"] = BotName });
                case "deleteWebhook": return (200, JsonValue.Create(true));
                case "getChat" when member:
                    var info = new JsonObject { ["id"] = chat!.Id, ["title"] = chat.Title, ["type"] = "channel" };
                    if (chat.Messages.TryGetValue(chat.Pinned, out var pin)) info["pinned_message"] = Post(chat, pin);
                    return (200, info);
                case "getChatMember" when member:
                    var rights = new JsonObject { ["status"] = "administrator" };
                    foreach (var (k, v) in chat!.BotRights!) if (k != "@type") rights[k] = v?.DeepClone();
                    return (200, rights);
                case "getChat" or "getChatMember": return (400, "Bad Request: chat not found");
                case "getUpdates":
                    var list = new JsonArray();
                    foreach (var (id, post) in _updates.Where(u => u.Id >= q.Long("offset"))) list.Add(post.DeepClone());
                    return (200, list);
                case "getFile":
                    string file = q.Str("file_id");
                    var m = _chats.Values.SelectMany(x => x.Messages.Values).FirstOrDefault(x => x.FileId == file);
                    if (m is null) return (400, "Bad Request: invalid file_id");
                    if (m.Data.Length > 20 * 1024 * 1024) return (400, "Bad Request: file is too big");
                    return (200, new JsonObject { ["file_id"] = file, ["file_path"] = "documents/" + file });
                default: return (403, "Forbidden: bot can't do " + method);
            }
        }
    }
}
