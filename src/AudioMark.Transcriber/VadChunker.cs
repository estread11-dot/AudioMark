using SherpaOnnx;

namespace AudioMark.Transcriber;

/// <summary>Кусок аудио для распознавания (в отсчётах 16 кГц).</summary>
internal sealed record AudioChunk(int Start, int End);

/// <summary>
/// Разбиение по паузам: Silero VAD находит речь, соседние отрезки речи склеиваются в куски не длиннее
/// <see cref="MaxChunkSec"/> — разрез только в паузе, слово пополам не режется. Модель видит контекст фразы
/// (пунктуация лучше, чем на коротких отрезках), а память видеокарты ограничена длиной куска.
/// </summary>
internal static class VadChunker
{
    public const float MaxChunkSec = 30f;

    /// <summary>Запас по краям куска: VAD режет вплотную к речи, первый звук слова терять нельзя.</summary>
    public const float PadSec = 0.25f;

    public static IReadOnlyList<AudioChunk> Split(float[] samples, string vadModel)
    {
        var config = new VadModelConfig();
        config.SileroVad.Model = vadModel;
        config.SileroVad.Threshold = 0.5f;
        config.SileroVad.MinSilenceDuration = 0.3f;
        config.SileroVad.MinSpeechDuration = 0.25f;
        config.SileroVad.MaxSpeechDuration = MaxChunkSec - 2 * PadSec;
        config.SileroVad.WindowSize = 512;
        config.SampleRate = WavReader.SampleRate;
        config.NumThreads = 1;
        config.Provider = "cpu"; // VAD — крошечная модель поиска пауз; распознавание речи — только на видеокарте
        config.Debug = 0;

        var speech = new List<(int Start, int End)>();
        using (var vad = new VoiceActivityDetector(config, 60))
        {
            void Drain()
            {
                while (!vad.IsEmpty())
                {
                    var seg = vad.Front();
                    speech.Add((seg.Start, seg.Start + seg.Samples.Length));
                    vad.Pop();
                }
            }

            var window = config.SileroVad.WindowSize;
            var buffer = new float[window];
            for (var i = 0; i + window <= samples.Length; i += window)
            {
                Array.Copy(samples, i, buffer, 0, window);
                vad.AcceptWaveform(buffer);
                Drain();
            }

            vad.Flush();
            Drain();
        }

        return Merge(speech, samples.Length);
    }

    /// <summary>
    /// Отрезок речи длиннее куска (VAD не нашёл паузы — например, музыка под голосом) режется на равные части:
    /// кусок длиннее 30 с распознавать нельзя (память видеокарты растёт квадратично). Подача VAD блоками крупнее
    /// окна ломала поиск пауз в sherpa-onnx 1.13.8 — весь ролик шёл одним отрезком.
    /// </summary>
    internal static IEnumerable<(int Start, int End)> SplitLong(IEnumerable<(int Start, int End)> speech, int max)
    {
        foreach (var (s, e) in speech)
        {
            var parts = (e - s + max - 1) / max;
            if (parts <= 1)
            {
                yield return (s, e);
                continue;
            }

            var step = (e - s + parts - 1) / parts;
            for (var p = s; p < e; p += step)
                yield return (p, Math.Min(e, p + step));
        }
    }

    /// <summary>Склейка отрезков речи в куски ≤ MaxChunkSec (с запасом по краям).</summary>
    internal static IReadOnlyList<AudioChunk> Merge(IReadOnlyList<(int Start, int End)> speech, int total)
    {
        var pad = (int)(PadSec * WavReader.SampleRate);
        var max = (int)(MaxChunkSec * WavReader.SampleRate);
        var chunks = new List<AudioChunk>();
        int? start = null;
        var end = 0;
        foreach (var (s, e) in SplitLong(speech, max - 2 * pad))
        {
            var from = Math.Max(0, s - pad);
            var to = Math.Min(total, e + pad);
            if (start is { } cs && to - cs <= max)
            {
                end = to;
                continue;
            }

            if (start is { } done)
                chunks.Add(new AudioChunk(done, end));
            start = Math.Max(from, chunks.Count > 0 ? chunks[^1].End : 0);
            end = to;
        }

        if (start is { } last)
            chunks.Add(new AudioChunk(last, end));
        return chunks;
    }
}
