using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AudioMark.Core.Telegram;

/// <summary>
/// Ключ, который владелец отдаёт слушателю: доступ к боту, умеющему только читать, номер закрытой группы и секрет,
/// которым зашифрован список выпусков (пароли к файлам лежат в этом списке). Ни API ID, ни API Hash, ни входа владельца
/// в нём нет.
/// </summary>
public sealed record ListenerKey(string BotToken, long ChatId, byte[] Secret)
{
    public const int SecretSize = 20; // 160 случайных бит
    private const string Prefix = "AM1", Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // без похожих I, O, 0 и 1
    private const string LinkPrefix = "audiomark://releases?k=";

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(SecretSize);

    /// <summary>Чтобы ключ не попал в журнал ошибок.</summary>
    public override string ToString() => "Ключ слушателя";

    /// <summary>Вид для пересылки: «AM1-7KQ2M-X9FHT-…».</summary>
    public string Text()
    {
        var token = Encoding.ASCII.GetBytes(BotToken);
        var body = new byte[1 + token.Length + 8 + SecretSize];
        body[0] = checked((byte)token.Length);
        token.CopyTo(body, 1);
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(1 + token.Length), ChatId);
        Secret.CopyTo(body, 1 + token.Length + 8);
        byte[] all = [.. body, .. SHA256.HashData(body)[..4]]; // по хвосту видно, что ключ скопирован не целиком
        var text = new StringBuilder(Prefix);
        int bits = 0, buffer = 0, n = 0;
        void Put(int value) { if (n++ % 5 == 0) text.Append('-'); text.Append(Alphabet[value]); }
        foreach (byte b in all)
        {
            buffer = buffer << 8 | b;
            for (bits += 8; bits >= 5; bits -= 5) Put(buffer >> (bits - 5) & 31);
            buffer &= (1 << bits) - 1;
        }
        if (bits > 0) Put(buffer << (5 - bits) & 31);
        return text.ToString();
    }

    public string Link() => LinkPrefix + Text();

    /// <summary>Пробелы, переносы строк и регистр букв не важны: их меняют мессенджеры.</summary>
    public static ListenerKey? Parse(string? text)
    {
        if (text is null) return null;
        text = text.Trim();
        if (text.StartsWith(LinkPrefix, StringComparison.OrdinalIgnoreCase)) text = text[LinkPrefix.Length..];
        text = new string(text.ToUpperInvariant().Where(char.IsAsciiLetterOrDigit).ToArray());
        if (!text.StartsWith(Prefix, StringComparison.Ordinal)) return null;
        var all = new List<byte>();
        int bits = 0, buffer = 0;
        foreach (char c in text[Prefix.Length..])
        {
            int v = Alphabet.IndexOf(c);
            if (v < 0) return null;
            buffer = buffer << 5 | v;
            if ((bits += 5) < 8) continue;
            bits -= 8;
            all.Add((byte)(buffer >> bits));
            buffer &= (1 << bits) - 1;
        }
        var data = all.ToArray();
        if (data.Length < 1 + 8 + SecretSize + 4 || data.Length != 1 + data[0] + 8 + SecretSize + 4) return null;
        var body = data[..^4];
        if (!SHA256.HashData(body).AsSpan(0, 4).SequenceEqual(data.AsSpan(data.Length - 4))) return null;
        int t = body[0];
        string token = Encoding.ASCII.GetString(body, 1, t);
        return BotApi.LooksLikeToken(token) ? new ListenerKey(token, BinaryPrimitives.ReadInt64BigEndian(body.AsSpan(1 + t)), body[(1 + t + 8)..]) : null;
    }
}
