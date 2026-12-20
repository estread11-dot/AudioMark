using System.Globalization;

namespace AudioMark.Transcriber;

/// <summary>
/// Протокол процесса-исполнителя AudioMark.Transcriber.exe (этап 9): аргументы, строки stdout, коды выхода.
/// Распознавание идёт в отдельном процессе — после выхода видеопамять возвращается полностью.
/// </summary>
public static class TranscriberProtocol
{
    public const string ExeName = "AudioMark.Transcriber.exe";

    public const string ArgEngine = "--engine";
    public const string ArgModel = "--model";
    public const string ArgRuntime = "--runtime";
    public const string ArgCublas = "--cublas";
    public const string ArgInput = "--input";
    public const string ArgOutput = "--output";

    /// <summary>«STAGE Загрузка модели…»</summary>
    public const string StagePrefix = "STAGE ";

    /// <summary>«PROGRESS 750000 2008000» — обработано и всего, мс.</summary>
    public const string ProgressPrefix = "PROGRESS ";

    /// <summary>«ERROR текст для пользователя».</summary>
    public const string ErrorPrefix = "ERROR ";

    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitBadArguments = 2;

    /// <summary>Нет видеокарты NVIDIA, CUDA, библиотек или модели — распознавание невозможно.</summary>
    public const int ExitGpuUnavailable = 3;

    public const string GpuOnlyMessage = "Распознавание работает только на видеокарте NVIDIA";

    public static string EngineArg(TextSource source) => source switch
    {
        TextSource.Parakeet => "parakeet",
        TextSource.GigaAm => "gigaam",
        _ => throw new ArgumentOutOfRangeException(nameof(source), source, "Для субтитров YouTube исполнитель не нужен"),
    };

    public static TextSource? ParseEngine(string? value) => value switch
    {
        "parakeet" => TextSource.Parakeet,
        "gigaam" => TextSource.GigaAm,
        _ => null,
    };

    public static string FormatProgress(long processedMs, long totalMs) =>
        ProgressPrefix + processedMs.ToString(CultureInfo.InvariantCulture) + " " + totalMs.ToString(CultureInfo.InvariantCulture);

    public static bool TryParseProgress(string line, out long processedMs, out long totalMs)
    {
        processedMs = totalMs = 0;
        if (!line.StartsWith(ProgressPrefix, StringComparison.Ordinal))
            return false;
        var parts = line[ProgressPrefix.Length..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out processedMs)
            && long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out totalMs);
    }
}
