namespace AudioMark.Transcriber;

/// <summary>Откуда взят текст ролика (хранится у ролика, метка во вкладке «Ролики»).</summary>
public enum TextSource
{
    YouTube = 0,
    Parakeet = 1,
    GigaAm = 2,
}

/// <summary>Настройка «Источник текста» (этап 9, решение пользователя).</summary>
public enum TextSourceMode
{
    /// <summary>Parakeet, если есть видеокарта NVIDIA и установлена модель, иначе субтитры YouTube.</summary>
    Auto = 0,
    Parakeet = 1,
    YouTube = 2,
    GigaAm = 3,
}

/// <summary>Слово распознанной речи; время — от начала ролика.</summary>
public sealed record TranscribedWord(long StartMs, long EndMs, string Text);

/// <summary>Кусок речи между паузами (из VAD) с распознанными словами.</summary>
public sealed record TranscribedSegment(long StartMs, long EndMs, IReadOnlyList<TranscribedWord> Words);

/// <summary>Итог распознавания ролика.</summary>
/// <param name="Model">Название и вариант модели (для файла и журнала), например «parakeet-tdt-0.6b-v3 fp32».</param>
public sealed record TranscriptionResult(
    TextSource Source,
    string Model,
    long DurationMs,
    TimeSpan Elapsed,
    IReadOnlyList<TranscribedSegment> Segments);

/// <param name="Stage">Этап: «Подготовка аудио…», «Загрузка модели…», «Распознавание».</param>
/// <param name="Remaining">Оценка оставшегося времени; null — пока нельзя оценить.</param>
public sealed record TranscriptionProgress(string Stage, TimeSpan Processed, TimeSpan Total, TimeSpan? Remaining)
{
    /// <summary>«Распознавание: 12:30 из 33:28, осталось ~0:40».</summary>
    public override string ToString()
    {
        var text = Total > TimeSpan.Zero ? $"{Stage}: {Format(Processed)} из {Format(Total)}" : Stage;
        return Remaining is { } r ? $"{text}, осталось ~{Format(r)}" : text;
    }

    public static string Format(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:D2}:{t.Seconds:D2}" : $"{(int)t.TotalMinutes}:{t.Seconds:D2}";
}

/// <summary>
/// Распознавание недоступно (нет видеокарты NVIDIA, CUDA, библиотек или модели). Текст — для пользователя,
/// например «Распознавание работает только на видеокарте NVIDIA: не найдена библиотека cudnn64_9.dll».
/// </summary>
public sealed class TranscriptionUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);
