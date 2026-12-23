using System.IO;
using System.Text.Json;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Введённые пароли к файлам .amtrack; каждый зашифрован Windows. Лежат в своём файле, а не в общих настройках:
/// прежняя версия плеера, сохраняя настройки, стёрла бы незнакомые ей пароли.
/// </summary>
public static class PasswordStore
{
    private static string FilePath => Path.Combine(PlayerSettings.Dir, "player-passwords.json");

    public static void Load()
    {
        try
        {
            if (File.Exists(FilePath)) TrackPasswords.Set((JsonSerializer.Deserialize<string[]>(File.ReadAllText(FilePath)) ?? []).Select(Secret.Unprotect).OfType<string>());
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { /* пароль спросят заново */ }
    }

    public static void Add(string password) => Save(TrackPasswords.All.Append(password));

    public static void Forget() => Save([]);

    private static void Save(IEnumerable<string> passwords)
    {
        TrackPasswords.Set(passwords);
        if (App.Settings.Transient) return; // служебный запуск ничего не записывает
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(TrackPasswords.All.Select(Secret.Protect))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* пароль действует до закрытия плеера */ }
    }
}
