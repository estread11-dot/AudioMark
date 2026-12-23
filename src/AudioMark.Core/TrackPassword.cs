using System.Security.Cryptography;
using System.Text;

namespace AudioMark.Core;

/// <summary>Файл .amtrack закрыт паролем, которого программа не знает.</summary>
public sealed class TrackLockedException() : IOException("Файл защищён паролем.");

/// <summary>Ключ, полученный из пароля. Соль и число повторов записываются в файл, сам ключ — нет.</summary>
public sealed class TrackKey
{
    /// <summary>Сколько раз повторяется вычисление: перебор паролей становится медленным.</summary>
    public const int DefaultIterations = 600_000;
    internal const int MaxIterations = 10_000_000; // больше — испорченный или подделанный файл
    public const int SaltSize = 16;
    internal const int CheckSize = 16;

    public byte[] Salt { get; }
    public int Iterations { get; }
    /// <summary>Ключ, которым зашифрованы описание и звук.</summary>
    internal byte[] Data { get; }
    /// <summary>По этой метке в файле видно, подходит ли пароль; сам пароль она не раскрывает.</summary>
    internal byte[] Check { get; }

    private TrackKey(byte[] salt, int iterations, byte[] secret)
    {
        Salt = salt;
        Iterations = iterations;
        Data = HKDF.Expand(HashAlgorithmName.SHA256, secret, 32, "AudioMark.Track/v2/data"u8.ToArray());
        Check = HKDF.Expand(HashAlgorithmName.SHA256, secret, CheckSize, "AudioMark.Track/v2/check"u8.ToArray());
    }

    private static readonly Lock Gate = new();
    private static readonly Dictionary<(string Password, string Salt, int Iterations), TrackKey> Known = new();

    /// <summary>Ключ из пароля. Вычисление занимает доли секунды, поэтому результат запоминается до закрытия программы.</summary>
    public static TrackKey Derive(string password, byte[] salt, int iterations = DefaultIterations)
    {
        password = TrackPassword.Normalize(password);
        var id = (password, Convert.ToHexString(salt), iterations);
        lock (Gate)
        {
            if (Known.TryGetValue(id, out var ready)) return ready;
            return Known[id] = new TrackKey(salt, iterations, Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32));
        }
    }

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltSize);
}

/// <summary>Правила для пароля файлов .amtrack и передача его телефону QR-кодом.</summary>
public static class TrackPassword
{
    public const int MinLength = 8, MaxLength = 256;
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // без похожих I, O, 0 и 1
    private const string LinkPrefix = "audiomark://key?p=";

    /// <summary>Случайный пароль из 30 знаков (150 бит) — подобрать его невозможно.</summary>
    public static string New() => string.Join('-', RandomNumberGenerator.GetString(Alphabet, 30).Chunk(5).Select(c => new string(c)));

    /// <summary>Пробелы по краям и переносы строк, которые добавляет пересылка, паролем не считаются.</summary>
    public static string Normalize(string password) =>
        password.Replace("\r", "").Replace("\n", "").Trim().Normalize(NormalizationForm.FormC);

    /// <summary>Почему такой пароль не годится; null — годится.</summary>
    public static string? Problem(string password) => Normalize(password).Length switch
    {
        0 => "Введите пароль.",
        < MinLength => $"Пароль слишком короткий: нужно не меньше {MinLength} знаков.",
        > MaxLength => $"Пароль слишком длинный: не больше {MaxLength} знаков.",
        _ => null
    };

    /// <summary>Текст QR-кода, который передаёт пароль телефону.</summary>
    public static string Link(string password) => LinkPrefix + Uri.EscapeDataString(Normalize(password));

    public static bool TryParseLink(string? link, out string password)
    {
        password = "";
        if (link is null || !link.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        password = Normalize(Uri.UnescapeDataString(link[LinkPrefix.Length..]));
        return Problem(password) is null;
    }
}

/// <summary>Пароли, введённые в плеере: ими открываются файлы .amtrack, закрытые паролем.</summary>
public static class TrackPasswords
{
    private static volatile string[] _all = [];

    public static IReadOnlyList<string> All => _all;

    public static void Set(IEnumerable<string> passwords) =>
        _all = passwords.Select(TrackPassword.Normalize).Where(p => p.Length > 0).Distinct().ToArray();

    /// <summary>Ключ к файлу с такой солью и меткой или null, если ни один введённый пароль не подходит.</summary>
    internal static TrackKey? Find(byte[] salt, int iterations, byte[] check)
    {
        foreach (var password in _all)
        {
            var key = TrackKey.Derive(password, salt, iterations);
            if (CryptographicOperations.FixedTimeEquals(key.Check, check)) return key;
        }
        return null;
    }
}
