using System.IO;
using System.Text.Json;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Пароль для экспортируемых файлов .amtrack. Лежит в своём файле, а не в общих настройках:
/// прежняя версия программы, сохраняя настройки, стёрла бы незнакомый ей пароль.
/// </summary>
public static class TrackPasswordStore
{
    private sealed record Data(bool On, string? Password, string? Salt);

    private static string FilePath => Path.Combine(AppSettings.Dir, "track-password.json");
    private static Data? _data;

    private static Data Current => _data ??= Load();

    private static Data Load()
    {
        if (!File.Exists(FilePath)) return new Data(false, null, null);
        try { return JsonSerializer.Deserialize<Data>(File.ReadAllText(FilePath)) ?? new Data(true, null, null); }
        // файл испорчен: пароль считается включённым, чтобы записи не ушли без него незаметно
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return new Data(true, null, null); }
    }

    /// <summary>Закрывать ли новые файлы паролем (по умолчанию нет).</summary>
    public static bool On => Current.On;

    /// <summary>Сохранённый пароль; null — не задан или прочесть его нельзя.</summary>
    public static string? Password => Secret.Unprotect(Current.Password);

    /// <summary>Соль у всех файлов с одним паролем одна, чтобы плеер вычислял ключ один раз.</summary>
    public static void Save(bool on, string? password)
    {
        var next = password is null || password == Password ? Current with { On = on }
            : new Data(on, Secret.Protect(password), Convert.ToBase64String(TrackKey.NewSalt()));
        File.WriteAllText(FilePath, JsonSerializer.Serialize(next));
        _data = next;
    }

    /// <summary>Ключ для новых файлов .amtrack; null — пароль выключен.</summary>
    /// <exception cref="InvalidOperationException">Пароль включён, но прочесть его нельзя: сохранять файл без пароля тогда нельзя тоже.</exception>
    public static TrackKey? Key()
    {
        if (!On) return null;
        if (Password is not { } password || Current.Salt is not { } salt)
            throw new InvalidOperationException("Пароль для файлов .amtrack включён, но прочесть его не удалось. Задайте его заново: «Файл → Пароль для файлов .amtrack…».");
        return TrackKey.Derive(password, Convert.FromBase64String(salt));
    }
}
