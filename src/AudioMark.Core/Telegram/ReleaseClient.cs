using System.Security.Cryptography;
using System.Text.Json;

namespace AudioMark.Core.Telegram;

/// <summary>Ключ больше не подходит: владелец его сменил или закрыл группу.</summary>
public sealed class KeyRejectedException(string message) : Exception(message);

/// <param name="Added">Скачано новых и изменённых.</param>
/// <param name="Removed">Убрано: владелец удалил или заменил эти отрезки.</param>
public sealed record ReleaseSyncResult(string Title, int Added, int Removed, int Total, IReadOnlyList<string> Passwords);

/// <summary>Сторона слушателя: по ключу читает список выпусков и держит папку с отрезками такой же, как в группе.</summary>
public static class ReleaseClient
{
    private const string StateFile = "releases.json";
    private sealed record Have(string Name, string Hash);

    /// <summary>Список выпусков; null — владелец ещё ничего не отправил.</summary>
    /// <exception cref="KeyRejectedException">Ключ не действует.</exception>
    public static async Task<ReleaseIndex?> FetchIndexAsync(ListenerKey key, CancellationToken ct)
    {
        var bot = new BotApi(key.BotToken);
        try
        {
            var chat = await bot.CallAsync("getChat", new { chat_id = key.ChatId }, ct).ConfigureAwait(false);
            if (chat.Obj("pinned_message")?.Obj("document")?.Str("file_id") is not { Length: > 0 } file) return null;
            using var data = new MemoryStream();
            await bot.DownloadAsync(file, data, null, ct).ConfigureAwait(false);
            return ReleaseIndex.Open(data.ToArray(), key.Secret) ?? throw new KeyRejectedException("Ключ больше не действует: владелец сменил его. Попросите новый.");
        }
        catch (BotError e) when (e.Code is 400 or 401 or 403 or 404)
        {
            throw new KeyRejectedException("Ключ не действует: доступ к выпускам закрыт. Попросите у владельца новый.");
        }
    }

    /// <summary>
    /// Докачивает новое и изменённое, убирает то, что убрал владелец. Трогает только файлы, которые скачала сама:
    /// чужие файлы в этой папке остаются.
    /// </summary>
    public static async Task<ReleaseSyncResult?> SyncAsync(ListenerKey key, string folder, IProgress<string>? progress, CancellationToken ct)
    {
        progress?.Report("Проверяю новые выпуски…");
        if (await FetchIndexAsync(key, ct).ConfigureAwait(false) is not { } index) return null;
        Directory.CreateDirectory(folder);
        string statePath = Path.Combine(folder, StateFile);
        var have = ReadState(statePath);
        var items = index.Items.Where(Safe).ToList();
        // у двух отрезков могло оказаться одно имя: второй получает номер
        var names = new Dictionary<string, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var i in items)
        {
            string stem = Path.GetFileNameWithoutExtension(i.Name), name = i.Name;
            for (int n = 2; !used.Add(name); n++) name = $"{stem} ({n}){TrackPackage.Extension}";
            names[i.Id] = name;
        }

        // уходящие и переименованные — сначала, чтобы освободить имена
        int removed = 0;
        foreach (var (id, old) in have.ToList())
        {
            var now = items.FirstOrDefault(i => i.Id == id);
            string path = Path.Combine(folder, old.Name);
            if (now is not null && now.Hash == old.Hash && names[id] == old.Name && File.Exists(path)) continue;
            if (Path.GetFileName(old.Name) == old.Name && File.Exists(path)) File.Delete(path);
            have.Remove(id);
            if (now is null) removed++;
            WriteState(statePath, have);
        }
        var need = items.Where(i => !have.ContainsKey(i.Id)).ToList();
        var bot = new BotApi(key.BotToken);
        int done = 0;
        foreach (var item in need)
        {
            progress?.Report($"Скачиваю {done + 1} из {need.Count}: {item.Title}");
            string target = Path.Combine(folder, names[item.Id]), part = target + ".part";
            try
            {
                await using (var file = File.Create(part))
                    foreach (var id in item.Parts) await bot.DownloadAsync(id, file, null, ct).ConfigureAwait(false);
                if (await HashAsync(part, ct).ConfigureAwait(false) != item.Hash) throw new InvalidDataException($"Отрезок «{item.Title}» скачался с ошибкой. Попробуйте ещё раз.");
                File.Move(part, target, true);
            }
            finally { Exporter.TryDelete(part); }
            have[item.Id] = new Have(names[item.Id], item.Hash);
            WriteState(statePath, have);
            done++;
        }
        return new ReleaseSyncResult(index.Title, done, removed, items.Count, index.Passwords);
    }

    /// <summary>Имя и номера приходят извне: файл не должен попасть мимо своей папки.</summary>
    private static bool Safe(ReleaseItem i) =>
        i.Id.Length is > 0 and <= 64 && i.Name.Length is > 0 and <= 200 && Path.GetFileName(i.Name) == i.Name && !i.Name.StartsWith('.') &&
        i.Name.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|', '\0']) < 0 && TrackPackage.IsPackage(i.Name) && i.Parts.Count is > 0 and < 200;

    internal static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
    }

    private static Dictionary<string, Have> ReadState(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<Dictionary<string, Have>>(File.ReadAllText(path)) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException) { /* скачается заново */ }
        return [];
    }

    private static void WriteState(string path, Dictionary<string, Have> have) => File.WriteAllText(path, JsonSerializer.Serialize(have));
}
