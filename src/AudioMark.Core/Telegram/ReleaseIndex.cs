using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AudioMark.Core.Telegram;

/// <summary>Отрезок, лежащий в закрытой группе.</summary>
/// <param name="Id">Постоянный номер отрезка: по нему исправленный файл заменяет прежний, даже если его переименовали.</param>
/// <param name="Name">Имя файла у слушателя.</param>
/// <param name="Source">Отпечаток файла на компьютере владельца: видно, изменился ли он после отправки.</param>
/// <param name="Hash">Отпечаток зашифрованного файла: слушатель сверяет по нему скачанное.</param>
/// <param name="Parts">Номера файлов для бота (большой файл разрезан на части).</param>
/// <param name="Messages">Сообщения в группе — чтобы владелец мог их удалить.</param>
public sealed record ReleaseItem(string Id, string Name, string Source, string Hash, long Size, DateOnly? Released, string Title, List<string> Parts, List<long> Messages);

/// <summary>
/// Список выпусков. Лежит в группе закреплённым файлом и зашифрован секретом из ключа слушателя. Внутри — пароли, которыми
/// закрыты файлы: при смене ключа прежние файлы не приходится отправлять заново.
/// </summary>
public sealed record ReleaseIndex
{
    public string Format { get; init; } = "AudioMark.Releases";
    public int Version { get; init; } = 1;
    public string Title { get; init; } = "";
    public List<string> Passwords { get; init; } = [];
    public List<ReleaseItem> Items { get; init; } = [];

    private static readonly byte[] Magic = "AMINDEX1"u8.ToArray();

    private static byte[] KeyOf(byte[] secret) => HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 32, null, "AudioMark.Releases/v1/index"u8.ToArray());

    public byte[] Seal(byte[] secret)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(this);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var tag = new byte[16];
        var cipher = new byte[plain.Length];
        using var aes = new AesGcm(KeyOf(secret), 16);
        aes.Encrypt(nonce, plain, cipher, tag, Magic);
        return [.. Magic, .. nonce, .. tag, .. cipher];
    }

    /// <summary>Null — список зашифрован другим ключом или это не список.</summary>
    public static ReleaseIndex? Open(byte[] data, byte[] secret)
    {
        if (data.Length < Magic.Length + 28 || !data.AsSpan(0, Magic.Length).SequenceEqual(Magic)) return null;
        var plain = new byte[data.Length - Magic.Length - 28];
        using var aes = new AesGcm(KeyOf(secret), 16);
        try { aes.Decrypt(data.AsSpan(8, 12), data.AsSpan(36), data.AsSpan(20, 16), plain, Magic); }
        catch (CryptographicException) { return null; }
        var index = JsonSerializer.Deserialize<ReleaseIndex>(plain);
        return index is { Format: "AudioMark.Releases" } ? index : null;
    }

    /// <summary>Соль для паролей файлов: у всех файлов с одним паролем одна, чтобы плеер вычислял ключ один раз.</summary>
    internal static byte[] SaltFor(string password) => SHA256.HashData(Encoding.UTF8.GetBytes("AudioMark.Releases/salt|" + password))[..TrackKey.SaltSize];
}
