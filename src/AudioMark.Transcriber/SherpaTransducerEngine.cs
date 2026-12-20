using System.Runtime.InteropServices;
using SherpaOnnx;
using AudioMark.Transcriber;

namespace AudioMark.Transcriber;

/// <summary>
/// Transducer-модель в формате sherpa-onnx (encoder, decoder, joiner, tokens) на видеокарте: Parakeet и GigaAM.
/// Только CUDA (этап 9): провайдер «cuda» и проверка, что он действительно загрузился.
/// </summary>
internal sealed class SherpaTransducerEngine(
    TextSource source, string displayName, string modelName, string modelFolder, string encoderFile, int featureDim)
    : ITranscriptionEngine
{
    /// <summary>NVIDIA Parakeet TDT 0.6B v3, fp32 (encoder.onnx + внешние веса encoder.weights), 128 мел-полос.</summary>
    public static SherpaTransducerEngine Parakeet(string folder) =>
        new(TextSource.Parakeet, "Parakeet (локально)", "parakeet-tdt-0.6b-v3 fp32", folder, "encoder.onnx", 128);

    /// <summary>GigaAM v3 e2e_rnnt (с пунктуацией), энкодер int8 — другого варианта конвертации sherpa-onnx нет; 64 мел-полосы.</summary>
    public static SherpaTransducerEngine GigaAm(string folder) =>
        new(TextSource.GigaAm, "GigaAM v3 (локально)", "gigaam-v3-e2e-rnnt int8", folder, "encoder.int8.onnx", 64);

    public TextSource Source => source;
    public string DisplayName => displayName;
    public string ModelName => modelName;

    public IReadOnlyList<string> RequiredFiles =>
        source == TextSource.Parakeet
            ? [encoderFile, "encoder.weights", "decoder.onnx", "joiner.onnx", "tokens.txt"]
            : [encoderFile, "decoder.onnx", "joiner.onnx", "tokens.txt"];

    public bool IsModelInstalled() => RequiredFiles.All(f => File.Exists(Path.Combine(modelFolder, f)));

    public Task<ITranscriptionSession> LoadAsync(CancellationToken ct) => Task.Run(() =>
    {
        var config = new OfflineRecognizerConfig();
        config.FeatConfig.SampleRate = WavReader.SampleRate;
        config.FeatConfig.FeatureDim = featureDim;
        config.ModelConfig.Transducer.Encoder = Path.Combine(modelFolder, encoderFile);
        config.ModelConfig.Transducer.Decoder = Path.Combine(modelFolder, "decoder.onnx");
        config.ModelConfig.Transducer.Joiner = Path.Combine(modelFolder, "joiner.onnx");
        config.ModelConfig.Tokens = Path.Combine(modelFolder, "tokens.txt");
        config.ModelConfig.ModelType = "nemo_transducer";
        config.ModelConfig.Provider = "cuda";
        config.ModelConfig.NumThreads = 4;
        config.ModelConfig.Debug = 0;
        config.DecodingMethod = "greedy_search";
        return (ITranscriptionSession)new SherpaSession(SherpaSession.Create(config));
    }, ct);
}

/// <summary>Распознаватель sherpa-onnx на видеокарте; Dispose освобождает сессию ONNX Runtime.</summary>
internal sealed class SherpaSession(OfflineRecognizer recognizer) : ITranscriptionSession
{
    /// <summary>Создание с понятной ошибкой вместо нативного сбоя ONNX Runtime (нет cuDNN, CUDA не поднялась).</summary>
    public static OfflineRecognizer Create(OfflineRecognizerConfig config)
    {
        OfflineRecognizer recognizer;
        try
        {
            recognizer = new OfflineRecognizer(config);
        }
        catch (SEHException ex)
        {
            throw new TranscriptionUnavailableException(
                $"{TranscriberProtocol.GpuOnlyMessage}: ONNX Runtime не смог запустить модель на CUDA (библиотеки NVIDIA или драйвер)", ex);
        }

        try
        {
            NativeRuntime.EnsureCudaProviderLoaded();
        }
        catch
        {
            recognizer.Dispose();
            throw;
        }

        return recognizer;
    }

    public IReadOnlyList<TranscribedWord> Recognize(float[] samples, long offsetMs)
    {
        using var stream = recognizer.CreateStream();
        stream.AcceptWaveform(WavReader.SampleRate, PadToBucket(samples));
        recognizer.Decode(stream);
        var result = stream.Result;
        var endMs = offsetMs + samples.LongLength * 1000 / WavReader.SampleRate;
        return TokenWordAssembler.Assemble(result.Tokens, result.Timestamps ?? [], offsetMs, endMs);
    }

    /// <summary>Шаг длины куска: куски добиваются тишиной до кратной длины.</summary>
    public const int BucketSec = 5;

    /// <summary>
    /// Для каждой новой длины входа ONNX Runtime/cuDNN заново подбирает алгоритмы свёрток — на 60 кусках разной
    /// длины распознавание шло вдвое дольше. Тишина в конце куска слов не добавляет; время слов не меняется.
    /// </summary>
    internal static float[] PadToBucket(float[] samples)
    {
        var bucket = BucketSec * WavReader.SampleRate;
        var length = (samples.Length + bucket - 1) / bucket * bucket;
        if (length == samples.Length)
            return samples;
        var padded = new float[length];
        Array.Copy(samples, padded, samples.Length);
        return padded;
    }

    public void Dispose() => recognizer.Dispose();
}
