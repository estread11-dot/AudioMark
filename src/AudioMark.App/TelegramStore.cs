using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using AudioMark.Core;
using AudioMark.Core.Telegram;

namespace AudioMark.App;

/// <summary>
/// Ключи Telegram владельца и сведения о закрытой группе. Весь файл зашифрован средствами Windows: прочесть его может
/// только этот пользователь на этом компьютере. Слушателям отсюда уходит лишь то, что входит в их ключ.
/// </summary>
public static class TelegramStore
{
    public sealed class Data
    {
        public int ApiId { get; set; }
        public string ApiHash { get; set; } = "";
        public string DatabaseKey { get; set; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        /// <summary>Папка с отрезками для отправки; null — та, куда редактор их экспортирует.</summary>
        public string? Folder { get; set; }
        public PublisherState Publisher { get; set; } = new();
        public TelegramKeys Keys() => new(ApiId, ApiHash, DatabaseKey);
    }

    private static Data? _data;
    private static string FilePath => Path.Combine(AppSettings.Dir, "telegram.dat");

    public static Data Current => _data ??= Load();

    private static Data Load()
    {
        try { if (File.Exists(FilePath) && Secret.Unprotect(File.ReadAllText(FilePath)) is { } json) return JsonSerializer.Deserialize<Data>(json) ?? new Data(); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { /* введут заново */ }
        return new Data();
    }

    public static void Save()
    {
        // отправка идёт в фоне: запись сначала во временный файл, чтобы обрыв не испортил прежний
        string tmp = FilePath + ".tmp";
        lock (Current)
        {
            File.WriteAllText(tmp, Secret.Protect(JsonSerializer.Serialize(Current)));
            File.Move(tmp, FilePath, true);
        }
    }
}

/// <summary>Один сеанс Telegram на программу: библиотека не терпит двух. Открывается при первом обращении.</summary>
public static class TelegramSession
{
    /// <summary>Связь с Telegram; в проверках подменяется учебной.</summary>
    internal static Func<ITdTransport> Transport { get; set; } = () => new TdLibrary();

    private static TdClient? _td;
    public static TdClient Td => _td ??= new TdClient(Transport());
    public static TelegramAccount? Account { get; private set; }

    public static async Task StartAsync()
    {
        if (Account is not null) return;
        Account = new TelegramAccount(Td, Path.Combine(AppSettings.Dir, "telegram"), TelegramStore.Current.Keys(), App.Version);
        await Account.StartAsync();
    }

    public static void Close()
    {
        if (Account is { } a) Task.Run(() => a.CloseAsync(TimeSpan.FromSeconds(3))).Wait(TimeSpan.FromSeconds(4));
    }

    public static string WorkDir => Path.Combine(AudioCache.Root, "telegram-send");
}
