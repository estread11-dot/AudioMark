// Перенесено из программы «МедиаСейф» того же автора.
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AudioMark.Core.Telegram;

/// <summary>Отказ Telegram или самой библиотеки.</summary>
public sealed class TdError(int code, string message) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>Короткая запись запросов к TDLib и чтение её ответов.</summary>
public static class Td
{
    private static readonly JsonSerializerOptions Plain = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Объект TDLib: <c>{"@type": type, ...}</c>. Поля со значением null не пишутся.</summary>
    public static JsonObject Make(string type, params (string Name, JsonNode? Value)[] fields)
    {
        var result = new JsonObject { ["@type"] = type };
        foreach (var (name, value) in fields)
            if (value is not null) result[name] = value;
        return result;
    }

    public static JsonObject FormattedText(string text) => Make("formattedText", ("text", text));

    public static JsonObject LocalFile(string path) => Make("inputFileLocal", ("path", path));

    /// <summary>Числа int64 TDLib передаёт строками, чтобы они не теряли точность.</summary>
    public static JsonNode Int64(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Text(this JsonObject value) => value.ToJsonString(Plain);

    public static string Type(this JsonElement value) => value.Str("@type");

    /// <summary>
    /// Сообщение, которое есть на сервере. Свои неотправленные и отвергнутые сообщения TDLib показывает
    /// в той же ленте, но у них есть состояние отправки, а номер не кратен 2²⁰.
    /// </summary>
    public static bool IsOnServer(this JsonElement message) => message.Obj("sending_state") is null && message.Long("id") is > 0 and var id && id % (1 << 20) == 0;

    public static string Str(this JsonElement value, string name) =>
        value.TryField(name, out var field) && field.ValueKind == JsonValueKind.String ? field.GetString()! : "";

    public static long Long(this JsonElement value, string name)
    {
        if (!value.TryField(name, out var field)) return 0;
        return field.ValueKind switch
        {
            JsonValueKind.Number when field.TryGetInt64(out var number) => number,
            JsonValueKind.Number => (long)field.GetDouble(),
            JsonValueKind.String when long.TryParse(field.GetString(), CultureInfo.InvariantCulture, out var number) => number,
            _ => 0,
        };
    }

    public static int Int(this JsonElement value, string name) => (int)value.Long(name);

    public static double Double(this JsonElement value, string name) =>
        value.TryField(name, out var field) && field.ValueKind == JsonValueKind.Number ? field.GetDouble() : 0;

    public static bool Bool(this JsonElement value, string name) =>
        value.TryField(name, out var field) && field.ValueKind == JsonValueKind.True;

    public static JsonElement? Obj(this JsonElement value, string name) =>
        value.TryField(name, out var field) && field.ValueKind == JsonValueKind.Object ? field : null;

    public static IEnumerable<JsonElement> List(this JsonElement value, string name) =>
        value.TryField(name, out var field) && field.ValueKind == JsonValueKind.Array ? field.EnumerateArray() : [];

    private static bool TryField(this JsonElement value, string name, out JsonElement field)
    {
        field = default;
        return value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out field);
    }
}
