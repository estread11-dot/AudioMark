using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AudioMark.Transcriber;

/// <summary>Формат JSON результата распознавания (исполнитель → приложение, файл {videoId}.parakeet.json).</summary>
public static class TranscriptionJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // кириллица читаемой, файл открывается глазами
        Converters = { new JsonStringEnumConverter() },
    };
}
