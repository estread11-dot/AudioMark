using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioMark.Core.Telegram;

/// <summary>Всё, что редактор помнит о закрытой группе. Хранит вызывающая сторона, в зашифрованном виде.</summary>
public sealed class PublisherState
{
    public string BotToken { get; set; } = "";
    public string BotName { get; set; } = "";
    public long ChatId { get; set; }
    public string ChatTitle { get; set; } = "";
    /// <summary>Секрет из ключа слушателя (Base64).</summary>
    public string Secret { get; set; } = "";
    public ReleaseIndex Index { get; set; } = new();
    /// <summary>Сообщение с закреплённым списком.</summary>
    public long IndexMessage { get; set; }
    /// <summary>Список в группе отстаёт от того, что здесь: отправка прервалась на середине.</summary>
    public bool Unpublished { get; set; }
    /// <summary>Сообщения, которые пора удалить из группы, когда новый список встанет на место.</summary>
    public List<long> Leftovers { get; set; } = [];

    [JsonIgnore] public bool HasGroup => ChatId != 0;
    [JsonIgnore] public bool HasBot => BotToken.Length > 0;
    [JsonIgnore] public bool Ready => HasGroup && HasBot && Secret.Length > 0;
    public ListenerKey Key() => new(BotToken, ChatId, Convert.FromBase64String(Secret));
    [JsonIgnore] public string Password => Index.Passwords[^1];
}

public sealed record SendProgress(int Done, int Total, string Title, double Fraction);

/// <summary>
/// Сторона владельца: создаёт закрытую группу (канал, где писать может только он), подключает к ней бота без прав и
/// складывает туда зашифрованные отрезки.
/// </summary>
/// <param name="save">Сохранить состояние: вызывается после каждого шага, чтобы обрыв ничего не потерял.</param>
public sealed class Publisher(TdClient td, PublisherState state, string workDir, Action save)
{
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(5);
    private long _updates; // какие события бота уже прочитаны

    public PublisherState State => state;

    // ---------- группа и бот ----------

    /// <summary>Закрытая группа, где пишет только владелец. В Telegram это называется закрытым каналом.</summary>
    public async Task CreateGroupAsync(string title)
    {
        var chat = await td.Call("createNewSupergroupChat", ("title", title), ("is_forum", false), ("is_channel", true),
            ("description", "Зашифрованные отрезки AudioMark. Файлы открываются только в плеере AudioMark по ключу."), ("message_auto_delete_time", 0)).ConfigureAwait(false);
        state.ChatId = chat.Long("id");
        state.ChatTitle = title;
        state.Secret = Convert.ToBase64String(ListenerKey.NewSecret());
        state.Index = new ReleaseIndex { Title = title, Passwords = [TrackPassword.New()] };
        save();
        // автоудаление могло быть включено в аккаунте для всех новых групп
        try { await td.Call("setChatMessageAutoDeleteTime", ("chat_id", state.ChatId), ("message_auto_delete_time", 0)).ConfigureAwait(false); }
        catch (TdError) { /* его и не было */ }
    }

    /// <summary>Проверяет токен, добавляет бота в группу и убеждается, что он может только читать.</summary>
    public async Task ConnectBotAsync(string token, CancellationToken ct)
    {
        token = token.Trim();
        if (!BotApi.LooksLikeToken(token)) throw new InvalidDataException("Это не похоже на токен бота. Он выглядит так: 1234567890:AAE… и приходит от @BotFather.");
        var bot = new BotApi(token);
        JsonElement me;
        try { me = await bot.CallAsync("getMe", null, ct).ConfigureAwait(false); }
        catch (BotError e) when (e.Code is 401 or 404) { throw new InvalidDataException("Telegram не узнал этот токен. Скопируйте его из сообщения @BotFather целиком."); }
        string name = me.Str("username");
        var user = (await td.Call("searchPublicChat", ("username", name)).ConfigureAwait(false)).Obj("type")?.Long("user_id") ?? 0;
        if (user != bot.Id) throw new TdError(404, "USERNAME_NOT_OCCUPIED");
        // единственное право, без которого нельзя быть администратором канала: видеть его. Писать, удалять и приглашать бот не может
        await td.Call("setChatMemberStatus", ("chat_id", state.ChatId), ("member_id", Td.Make("messageSenderUser", ("user_id", user))),
            ("status", Td.Make("chatMemberStatusAdministrator", ("rights", Td.Make("chatAdministratorRights", ("can_manage_chat", true)))))).ConfigureAwait(false);
        await bot.CallAsync("deleteWebhook", new { drop_pending_updates = false }, ct).ConfigureAwait(false);
        var rights = await bot.CallAsync("getChatMember", new { chat_id = state.ChatId, user_id = bot.Id }, ct).ConfigureAwait(false);
        string[] extra = ["can_post_messages", "can_edit_messages", "can_delete_messages", "can_invite_users", "can_promote_members", "can_change_info", "can_restrict_members", "can_pin_messages"];
        if (rights.Str("status") != "administrator" || extra.Any(r => rights.Bool(r))) throw new InvalidDataException("Бот получил в группе не те права. Попробуйте подключить его ещё раз.");
        bool changed = state.BotToken.Length > 0 && !state.BotToken.StartsWith(bot.Id + ":", StringComparison.Ordinal);
        if (changed)
        {
            // номера файлов у каждого бота свои: всё отправленное для нового бота нужно отправить заново
            state.Leftovers.AddRange(state.Index.Items.SelectMany(i => i.Messages));
            state.Index = state.Index with { Items = [] };
            state.Unpublished = true;
        }
        state.BotToken = token;
        state.BotName = name;
        save();
    }

    /// <summary>Подключает уже существующую группу по ключу слушателя: на новом компьютере или после переустановки.</summary>
    public async Task RestoreAsync(ListenerKey key, CancellationToken ct)
    {
        var index = await ReleaseClient.FetchIndexAsync(key, ct).ConfigureAwait(false) ?? throw new InvalidDataException("В этой группе ещё нет списка выпусков. Создайте новую.");
        var bot = new BotApi(key.BotToken);
        var chat = await bot.CallAsync("getChat", new { chat_id = key.ChatId }, ct).ConfigureAwait(false);
        await MeetAsync(key.ChatId).ConfigureAwait(false);
        var me = await bot.CallAsync("getMe", null, ct).ConfigureAwait(false);
        (state.BotToken, state.BotName, state.ChatId, state.ChatTitle, state.Secret, state.Index) = (key.BotToken, me.Str("username"), key.ChatId, chat.Str("title"), Convert.ToBase64String(key.Secret), index);
        state.IndexMessage = (chat.Obj("pinned_message")?.Long("message_id") ?? 0) << 20;
        state.Unpublished = false;
        save();
    }

    /// <summary>После запуска TDLib не знает ни одного чата, пока не загрузит их список.</summary>
    private async Task MeetAsync(long chatId)
    {
        for (int page = 0; ; page++)
        {
            try { await td.Call("getChat", ("chat_id", chatId)).ConfigureAwait(false); return; }
            catch (TdError e) when (e.Code is 400 or 404 && page < 20) { /* поищем дальше */ }
            try { await td.Call("loadChats", ("chat_list", Td.Make("chatListMain")), ("limit", 100)).ConfigureAwait(false); }
            catch (TdError e) when (e.Code == 404) { page = 20; }
        }
    }

    // ---------- что уже в группе ----------

    /// <summary>Постоянный номер отрезка: записан в файле, а у файлов прежних версий выводится из лекции и времени.</summary>
    public static string IdOf(TrackItem t) => t.Id ?? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{t.Lecture}|{t.Range}|{(t.Range.Length == 0 ? t.Title : "")}")))[..32];

    public static Task<string> SourceHashAsync(string path, CancellationToken ct) => ReleaseClient.HashAsync(path, ct);

    // ---------- отправка ----------

    public async Task SendAsync(IReadOnlyList<TrackItem> tracks, IProgress<SendProgress>? progress, CancellationToken ct)
    {
        await MeetAsync(state.ChatId).ConfigureAwait(false);
        for (int i = 0; i < tracks.Count; i++)
        {
            var t = tracks[i];
            void Say(double f) => progress?.Report(new SendProgress(i, tracks.Count, t.Title, f));
            Say(0);
            string id = IdOf(t), source = await SourceHashAsync(t.AudioPath, ct).ConfigureAwait(false);
            var old = state.Index.Items.FirstOrDefault(x => x.Id == id);
            if (old?.Source == source) continue;
            var item = await SendOneAsync(t, id, source, Say, ct).ConfigureAwait(false);
            // прежняя копия удаляется из группы, только когда встанет новый список
            if (old is not null) state.Leftovers.AddRange(old.Messages);
            state.Index = state.Index with { Items = [.. state.Index.Items.Where(x => x.Id != id), item] };
            state.Unpublished = true;
            save();
        }
        await PublishAsync(ct).ConfigureAwait(false);
        progress?.Report(new SendProgress(tracks.Count, tracks.Count, "", 1));
    }

    /// <summary>Убирает отрезки из группы. У слушателей они исчезнут при следующей проверке.</summary>
    public async Task RemoveAsync(IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        await MeetAsync(state.ChatId).ConfigureAwait(false);
        state.Leftovers.AddRange(state.Index.Items.Where(x => ids.Contains(x.Id)).SelectMany(x => x.Messages));
        state.Index = state.Index with { Items = state.Index.Items.Where(x => !ids.Contains(x.Id)).ToList() };
        state.Unpublished = true;
        save();
        await PublishAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Меняет ключ: прежние слушатели сохранят скачанное, но нового не увидят. Новые файлы закрываются новым паролем,
    /// старые остаются под прежним — он записан в список, поэтому по новому ключу откроется всё.
    /// </summary>
    public async Task ChangeKeyAsync(CancellationToken ct)
    {
        await MeetAsync(state.ChatId).ConfigureAwait(false);
        state.Secret = Convert.ToBase64String(ListenerKey.NewSecret());
        state.Index = state.Index with { Passwords = [.. state.Index.Passwords, TrackPassword.New()] };
        state.Unpublished = true;
        save();
        await PublishAsync(ct).ConfigureAwait(false);
    }

    private async Task<ReleaseItem> SendOneAsync(TrackItem t, string id, string source, Action<double> say, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        string stem = Path.Combine(workDir, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant());
        string sound = stem + Path.GetExtension(t.ZipEntry ?? ".m4a"), sealedFile = stem + TrackPackage.Extension;
        var made = new List<string>();
        try
        {
            await Task.Run(() =>
            {
                string meta = TrackPackage.ReadMeta(t.AudioPath);
                TrackPackage.ExtractAudio(t.AudioPath, sound);
                TrackPackage.Write(sealedFile, meta, sound, TrackKey.Derive(state.Password, ReleaseIndex.SaltFor(state.Password)));
            }, ct).ConfigureAwait(false);
            Exporter.TryDelete(sound); // открытый звук на диске не задерживается
            long size = new FileInfo(sealedFile).Length;
            string hash = await ReleaseClient.HashAsync(sealedFile, ct).ConfigureAwait(false);
            // имена в группе случайные: по ним нельзя понять, что внутри
            made.AddRange(await SplitAsync(sealedFile, ct).ConfigureAwait(false));
            var parts = new List<string>();
            var messages = new List<long>();
            for (int p = 0; p < made.Count; p++)
            {
                int part = p;
                var (message, file) = await UploadAsync(made[p], f => say((part + f) / made.Count), ct).ConfigureAwait(false);
                messages.Add(message);
                parts.Add(file);
            }
            return new ReleaseItem(id, Path.GetFileName(t.AudioPath), source, hash, size, t.Day, t.Title, parts, messages);
        }
        finally
        {
            Exporter.TryDelete(sound);
            Exporter.TryDelete(sealedFile);
            foreach (var f in made) Exporter.TryDelete(f);
        }
    }

    private async Task<List<string>> SplitAsync(string path, CancellationToken ct)
    {
        string Next() => Path.Combine(workDir, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() + ".bin");
        var result = new List<string>();
        await using var source = File.OpenRead(path);
        var buffer = new byte[BotApi.MaxDownload - 500_000];
        for (int n; (n = await source.ReadAtLeastAsync(buffer, buffer.Length, false, ct).ConfigureAwait(false)) > 0;)
        {
            result.Add(Next());
            await File.WriteAllBytesAsync(result[^1], buffer[..n], ct).ConfigureAwait(false);
        }
        return result;
    }

    /// <summary>Отправляет файл от имени владельца и узнаёт, под каким номером его видит бот.</summary>
    private async Task<(long Message, string FileId)> UploadAsync(string path, Action<double> say, CancellationToken ct)
    {
        long temp = 0, size = new FileInfo(path).Length;
        int file = 0;
        var outcomes = new System.Collections.Concurrent.ConcurrentDictionary<long, object>();
        var news = new SemaphoreSlim(0);
        void Ok(JsonElement u) { outcomes[u.Long("old_message_id")] = u.Obj("message")!.Value.Long("id"); news.Release(); }
        void Bad(JsonElement u) { outcomes[u.Long("old_message_id")] = new TdError(u.Obj("error")?.Int("code") ?? 0, u.Obj("error")?.Str("message") ?? ""); news.Release(); }
        void Moved(JsonElement u) { if (u.Obj("file") is { } f && f.Int("id") == file && file != 0) { say(Math.Min(0.99, (double)(f.Obj("remote")?.Long("uploaded_size") ?? 0) / Math.Max(1, size))); news.Release(); } }
        td.On("updateMessageSendSucceeded", Ok);
        td.On("updateMessageSendFailed", Bad);
        td.On("updateFile", Moved);
        long message;
        try
        {
            var sent = await td.Call("sendMessage", ("chat_id", state.ChatId), ("options", Td.Make("messageSendOptions", ("disable_notification", true))),
                ("input_message_content", Td.Make("inputMessageDocument", ("document", Td.Make("inputDocument", ("document", Td.LocalFile(path)), ("disable_content_type_detection", true)))))).ConfigureAwait(false);
            temp = sent.Long("id");
            file = sent.Obj("content")?.Obj("document")?.Obj("document")?.Int("id") ?? 0;
            while (true)
            {
                if (outcomes.TryGetValue(temp, out var end)) { message = end is long id ? id : throw (TdError)end; break; }
                if (!await news.WaitAsync(Patience, ct).ConfigureAwait(false)) throw new TdError(0, "Отправка остановилась.");
            }
        }
        catch (OperationCanceledException) when (temp != 0)
        {
            await DeleteAsync([temp]).ConfigureAwait(false); // удаление неотправленного сообщения отменяет отправку
            throw;
        }
        finally
        {
            td.Off("updateMessageSendSucceeded", Ok);
            td.Off("updateMessageSendFailed", Bad);
            td.Off("updateFile", Moved);
        }
        return (message, await FileIdAsync(Path.GetFileName(path), ct).ConfigureAwait(false));
    }

    /// <summary>Бот узнаёт о каждом сообщении группы; номер файла берётся из его события. Имена случайные, ошибиться нельзя.</summary>
    private async Task<string> FileIdAsync(string name, CancellationToken ct)
    {
        var bot = new BotApi(state.BotToken);
        var until = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (DateTime.UtcNow < until)
        {
            var updates = await bot.CallAsync("getUpdates", new { offset = _updates, timeout = 20, allowed_updates = new[] { "channel_post" } }, ct).ConfigureAwait(false);
            string? found = null;
            foreach (var u in updates.EnumerateArray())
            {
                _updates = Math.Max(_updates, u.Long("update_id") + 1);
                if (u.Obj("channel_post")?.Obj("document") is { } d && d.Str("file_name") == name) found = d.Str("file_id");
            }
            if (found is { Length: > 0 }) return found;
        }
        throw new InvalidDataException("Файл отправлен, но бот его не увидел. Проверьте, что бот остался в группе, и отправьте ещё раз.");
    }

    /// <summary>
    /// Ставит в группе новый список: отправляет, закрепляет и проверяет глазами слушателя. Прежний список и заменённые
    /// файлы удаляются после этого.
    /// </summary>
    public async Task PublishAsync(CancellationToken ct)
    {
        if (!state.Unpublished && state.Leftovers.Count == 0) return;
        if (state.Unpublished)
        {
            Directory.CreateDirectory(workDir);
            string path = Path.Combine(workDir, Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() + ".bin");
            long message;
            try
            {
                await File.WriteAllBytesAsync(path, state.Index.Seal(state.Key().Secret), ct).ConfigureAwait(false);
                (message, _) = await UploadAsync(path, _ => { }, ct).ConfigureAwait(false);
            }
            finally { Exporter.TryDelete(path); }
            await td.Call("pinChatMessage", ("chat_id", state.ChatId), ("message_id", message), ("disable_notification", true), ("only_for_self", false)).ConfigureAwait(false);
            // список виден слушателю? Telegram обновляет закреплённое сообщение не мгновенно
            for (int attempt = 0; ; attempt++)
            {
                ReleaseIndex? seen = null;
                try { seen = await ReleaseClient.FetchIndexAsync(state.Key(), ct).ConfigureAwait(false); }
                catch (KeyRejectedException) { /* пока виден прежний список */ }
                if (seen is not null && JsonSerializer.Serialize(seen) == JsonSerializer.Serialize(state.Index)) break;
                if (attempt >= 10) throw new InvalidDataException("Файлы отправлены, но новый список выпусков в группе не виден. Нажмите «Отправить» ещё раз.");
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(5, attempt + 1)), ct).ConfigureAwait(false);
            }
            if (state.IndexMessage != 0) state.Leftovers.Add(state.IndexMessage);
            state.IndexMessage = message;
            state.Unpublished = false;
            save();
        }
        if (state.Leftovers.Count > 0 && await DeleteAsync(state.Leftovers).ConfigureAwait(false))
        {
            state.Leftovers.Clear();
            save();
        }
    }

    private async Task<bool> DeleteAsync(IReadOnlyCollection<long> messages)
    {
        try
        {
            foreach (var pack in messages.Chunk(100))
                await td.Call("deleteMessages", ("chat_id", state.ChatId), ("message_ids", new System.Text.Json.Nodes.JsonArray([.. pack.Select(m => (System.Text.Json.Nodes.JsonNode)m)])), ("revoke", true)).ConfigureAwait(false);
            return true;
        }
        catch (TdError) { return false; } // удалим в следующий раз
    }
}
