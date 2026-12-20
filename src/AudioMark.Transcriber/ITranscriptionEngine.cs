namespace AudioMark.Transcriber;

/// <summary>
/// Движок локального распознавания речи (этап 9). Общий конвейер (ffmpeg → 16 кГц моно → куски по паузам) — в сервисе
/// распознавания; движок только загружает модель и распознаёт куски. Работает только на видеокарте NVIDIA:
/// тихого перехода на процессор нет. Новый движок — ещё одна реализация этого интерфейса.
/// </summary>
public interface ITranscriptionEngine
{
    TextSource Source { get; }

    /// <summary>Название для интерфейса: «Parakeet (локально)».</summary>
    string DisplayName { get; }

    /// <summary>Название и вариант модели: «parakeet-tdt-0.6b-v3 fp32».</summary>
    string ModelName { get; }

    /// <summary>Установлены ли файлы модели (без загрузки на видеокарту).</summary>
    bool IsModelInstalled();

    /// <summary>
    /// Загружает модель на видеокарту. Сессию обязательно закрыть (Dispose) после работы — видеопамять должна вернуться.
    /// </summary>
    /// <exception cref="TranscriptionUnavailableException">Нет видеокарты NVIDIA, CUDA, библиотек или модели.</exception>
    Task<ITranscriptionSession> LoadAsync(CancellationToken ct);
}

/// <summary>Загруженная модель. Не потокобезопасна: куски распознаются по очереди.</summary>
public interface ITranscriptionSession : IDisposable
{
    /// <summary>Распознаёт кусок речи (16 кГц моно, float −1…1).</summary>
    /// <param name="offsetMs">Начало куска от начала ролика — прибавляется ко времени слов.</param>
    IReadOnlyList<TranscribedWord> Recognize(float[] samples, long offsetMs);
}
