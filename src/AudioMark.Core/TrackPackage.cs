using System.Security.Cryptography;
using System.Text;

namespace AudioMark.Core;

/// <summary>
/// Файл отрезка AudioMark (.amtrack): звук, текст с таймкодами и ссылка на YouTube в одном зашифрованном файле.
/// Строение: метка «AMTRACK1», затем два блока AES-256-GCM — описание (track.json) и звук. Описание лежит первым
/// и шифруется отдельно, поэтому список отрезков строится без расшифровки звука.
/// Ключ зашит в программу: файл не открывается архиватором или плеером, но это защита от постороннего
/// открытия, а не от разбора самой программы.
/// </summary>
public static class TrackPackage
{
    public const string Extension = ".amtrack";
    private static readonly byte[] Magic = Encoding.ASCII.GetBytes("AMTRACK1");
    private static readonly byte[] Key = SHA256.HashData(Encoding.UTF8.GetBytes("AudioMark.Track/v1/7f3c1b9e-52a4-4d0e-9a6b-c81e2f40d7a3"));
    private const int NonceSize = 12, TagSize = 16;

    public static bool IsPackage(string path) => Path.GetExtension(path).Equals(Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Собирает файл отрезка из описания и готового звукового файла.</summary>
    public static void Write(string path, string trackJson, string audioPath)
    {
        using var fs = File.Create(path);
        fs.Write(Magic);
        WriteBlock(fs, Encoding.UTF8.GetBytes(trackJson), 1);
        WriteBlock(fs, File.ReadAllBytes(audioPath), 2);
    }

    /// <summary>Описание отрезка (track.json). Звук при этом не читается.</summary>
    public static string ReadMeta(string path)
    {
        using var fs = File.OpenRead(path);
        return ReadMeta(fs);
    }

    /// <summary>Описание отрезка из потока (читается только начало файла). Поток может не уметь перемотку.</summary>
    public static string ReadMeta(Stream s)
    {
        if (!Exact(s, Magic.Length).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Это не файл отрезка AudioMark.");
        return Encoding.UTF8.GetString(ReadBlock(s, 1, false));
    }

    /// <summary>Расшифровывает звук из потока (читается подряд, без перемотки) в указанный файл.</summary>
    public static void ExtractAudio(Stream s, string target)
    {
        if (!Exact(s, Magic.Length).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Это не файл отрезка AudioMark.");
        ReadBlock(s, 1, false);
        File.WriteAllBytes(target, ReadBlock(s, 2, false));
    }

    /// <summary>Расшифровывает звук в указанный файл.</summary>
    public static void ExtractAudio(string path, string target)
    {
        using var fs = File.OpenRead(path);
        ReadMagic(fs);
        SkipBlock(fs);
        File.WriteAllBytes(target, ReadBlock(fs, 2));
    }

    private static void WriteBlock(Stream s, byte[] plain, byte kind)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(Key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag, Aad(kind));
        s.Write(BitConverter.GetBytes(plain.Length));
        s.Write(nonce);
        s.Write(tag);
        s.Write(cipher);
    }

    private static byte[] ReadBlock(Stream s, byte kind, bool seekable = true)
    {
        int len = seekable ? ReadLength(s) : BitConverter.ToInt32(Exact(s, 4));
        if (len < 0 || len > 1 << 30) throw new InvalidDataException("Файл отрезка повреждён.");
        var nonce = Exact(s, NonceSize);
        var tag = Exact(s, TagSize);
        var cipher = Exact(s, len);
        var plain = new byte[len];
        using var aes = new AesGcm(Key, TagSize);
        try { aes.Decrypt(nonce, cipher, tag, plain, Aad(kind)); }
        catch (CryptographicException) { throw new InvalidDataException("Файл отрезка повреждён или создан не AudioMark."); }
        return plain;
    }

    private static void SkipBlock(Stream s)
    {
        int len = ReadLength(s);
        s.Seek(NonceSize + TagSize + len, SeekOrigin.Current);
    }

    private static int ReadLength(Stream s)
    {
        int len = BitConverter.ToInt32(Exact(s, 4));
        if (len < 0 || len > s.Length - s.Position) throw new InvalidDataException("Файл отрезка повреждён.");
        return len;
    }

    private static void ReadMagic(Stream s)
    {
        if (s.Length < Magic.Length || !Exact(s, Magic.Length).AsSpan().SequenceEqual(Magic)) throw new InvalidDataException("Это не файл отрезка AudioMark.");
    }

    private static byte[] Aad(byte kind) => [.. Magic, kind];

    private static byte[] Exact(Stream s, int count)
    {
        var buf = new byte[count];
        try { s.ReadExactly(buf); }
        catch (EndOfStreamException) { throw new InvalidDataException("Файл отрезка повреждён: он короче, чем должен быть."); }
        return buf;
    }
}
