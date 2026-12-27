using System.IO;
using System.Text.Json;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Введённые пароли к чужим файлам .amtrack — общие для плеера и редактора; каждый зашифрован Windows. Лежат в своём файле, а не в общих настройках:
/// прежняя версия плеера, сохраняя настройки, стёрла бы незнакомые ей пароли.
/// </summary>
public static class PasswordStore
{
    /// <summary>Папка настроек; задаётся при запуске программы.</summary>
    public static string Dir { get; set; } = "";
    /// <summary>Служебный запуск ничего не записывает.</summary>
    public static bool ReadOnly { get; set; }
    private static string FilePath => Path.Combine(Dir, "player-passwords.json");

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
        if (ReadOnly) return;
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(TrackPasswords.All.Select(Secret.Protect))); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* пароль действует до закрытия плеера */ }
    }
}
