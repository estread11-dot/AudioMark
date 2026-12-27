using System.Security.Cryptography;
using System.Text;

namespace AudioMark.Core;

/// <summary>
/// Файл отрезка AudioMark (.amtrack): звук, текст с таймкодами и ссылка на YouTube в одном зашифрованном файле.
/// Строение: заголовок, затем два блока AES-256-GCM — описание (track.json) и звук. Описание лежит первым
/// и шифруется отдельно, поэтому список отрезков строится без расшифровки звука.
/// <para>Без пароля заголовок — метка «AMTRACK1», а ключ зашит в программу: файл не открывается архиватором или
/// обычным плеером, но это защита от постороннего открытия, а не от разбора самой программы.</para>
/// <para>С паролем заголовок — «AMTRACK2», число повторов, соль и метка для проверки пароля; ключ получается только
/// из пароля, в программе и в файле его нет.</para>
/// </summary>
public static class TrackPackage
{
    public const string Extension = ".amtrack";
    private static readonly byte[] Open = Encoding.ASCII.GetBytes("AMTRACK1"), Locked = Encoding.ASCII.GetBytes("AMTRACK2");
    private static readonly byte[] BuiltInKey = SHA256.HashData(Encoding.UTF8.GetBytes("AudioMark.Track/v1/7f3c1b9e-52a4-4d0e-9a6b-c81e2f40d7a3"));
    private const int NonceSize = 12, TagSize = 16;

    public static bool IsPackage(string path) => Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Собирает файл отрезка из описания и готового звукового файла.</summary>
    /// <param name="key">Ключ из пароля; null — файл без пароля.</param>
    public static void Write(string path, string trackJson, string audioPath, TrackKey? key = null)
    {
        byte[] header = key is null ? Open : [.. Locked, .. BitConverter.GetBytes(key.Iterations), .. key.Salt, .. key.Check];
        using var fs = File.Create(path);
        fs.Write(header);
        WriteBlock(fs, Encoding.UTF8.GetBytes(trackJson), 1, header, key?.Data ?? BuiltInKey);
        WriteBlock(fs, File.ReadAllBytes(audioPath), 2, header, key?.Data ?? BuiltInKey);
    }

    /// <summary>Описание отрезка (track.json). Звук при этом не читается.</summary>
    /// <exception cref="TrackLockedException">Нужен пароль, которого нет среди <see cref="TrackPasswords"/>.</exception>
    public static string ReadMeta(string path)
    {
        using var fs = File.OpenRead(path);
        return ReadMeta(fs);
    }

    /// <summary>Описание отрезка из потока (читается только начало файла). Поток может не уметь перемотку.</summary>
    public static string ReadMeta(Stream s)
    {
        var (header, key) = ReadHeader(s);
        return Encoding.UTF8.GetString(ReadBlock(s, 1, header, key));
    }

    /// <summary>Расшифровывает звук из потока (читается подряд, без перемотки) в указанный файл.</summary>
    public static void ExtractAudio(Stream s, string target)
    {
        var (header, key) = ReadHeader(s);
        ReadBlock(s, 1, header, key);
        File.WriteAllBytes(target, ReadBlock(s, 2, header, key));
    }

    /// <summary>Расшифровывает звук в указанный файл.</summary>
    public static void ExtractAudio(string path, string target)
    {
        using var fs = File.OpenRead(path);
        ExtractAudio(fs, target);
    }

    /// <summary>Ключ, которым закрыт файл (чтобы сохранить его с тем же паролем); null — файл без пароля.</summary>
    /// <exception cref="TrackLockedException">Нужен пароль, которого нет среди <see cref="TrackPasswords"/>.</exception>
    public static TrackKey? KeyOf(string path)
    {
        using var fs = File.OpenRead(path);
        return ReadLock(fs) is { } l ? TrackPasswords.Find(l.Salt, l.Iterations, l.Check) ?? throw new TrackLockedException() : null;
    }

    /// <summary>Подходит ли пароль к файлу. Файл без пароля открывается с любым.</summary>
    public static bool Opens(Stream s, string password)
    {
        if (ReadLock(s) is not { } l) return true;
        return CryptographicOperations.FixedTimeEquals(TrackKey.Derive(password, l.Salt, l.Iterations).Check, l.Check);
    }

    /// <summary>Подходит ли пароль к файлу. Файл без пароля открывается с любым.</summary>
    public static bool Opens(string path, string password)
    {
        using var fs = File.OpenRead(path);
        return Opens(fs, password);
    }

    private static (byte[] Header, byte[] Key) ReadHeader(Stream s)
    {
        if (ReadLock(s) is not { } l) return (Open, BuiltInKey);
        var key = TrackPasswords.Find(l.Salt, l.Iterations, l.Check) ?? throw new TrackLockedException();
        return (l.Header, key.Data);
    }

    /// <summary>Сведения о пароле из начала файла; null — файл без пароля.</summary>
    private static (byte[] Header, int Iterations, byte[] Salt, byte[] Check)? ReadLock(Stream s)
    {
        var magic = Exact(s, Open.Length);
        if (magic.AsSpan().SequenceEqual(Open)) return null;
        if (!magic.AsSpan().SequenceEqual(Locked)) throw new InvalidDataException("Это не файл отрезка AudioMark.");
        var rest = Exact(s, 4 + TrackKey.SaltSize + TrackKey.CheckSize);
        int iterations = BitConverter.ToInt32(rest);
        if (iterations is < 1 or > TrackKey.MaxIterations) throw new InvalidDataException("Файл отрезка повреждён.");
        return ([.. magic, .. rest], iterations, rest[4..(4 + TrackKey.SaltSize)], rest[(4 + TrackKey.SaltSize)..]);
    }

    private static void WriteBlock(Stream s, byte[] plain, byte kind, byte[] header, byte[] key)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag, Aad(header, kind));
        s.Write(BitConverter.GetBytes(plain.Length));
        s.Write(nonce);
        s.Write(tag);
        s.Write(cipher);
    }

    private static byte[] ReadBlock(Stream s, byte kind, byte[] header, byte[] key)
    {
        int len = BitConverter.ToInt32(Exact(s, 4));
        if (len is < 0 or > 1 << 30 || (s.CanSeek && len > s.Length - s.Position)) throw new InvalidDataException("Файл отрезка повреждён.");
        var nonce = Exact(s, NonceSize);
        var tag = Exact(s, TagSize);
        var cipher = Exact(s, len);
        var plain = new byte[len];
        using var aes = new AesGcm(key, TagSize);
        try { aes.Decrypt(nonce, cipher, tag, plain, Aad(header, kind)); }
        catch (CryptographicException) { throw new InvalidDataException("Файл отрезка повреждён или создан не AudioMark."); }
        return plain;
    }

    /// <summary>Заголовок входит в проверку целостности: подменить его, не испортив файл, нельзя.</summary>
    private static byte[] Aad(byte[] header, byte kind) => [.. header, kind];

    private static byte[] Exact(Stream s, int count)
    {
        var buf = new byte[count];
        try { s.ReadExactly(buf); }
        catch (EndOfStreamException) { throw new InvalidDataException("Файл отрезка повреждён: он короче, чем должен быть."); }
        return buf;
    }
}
