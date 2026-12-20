using System.Diagnostics;
using System.Text.Json;
using AudioMark.Transcriber;
using AudioMark.Transcriber;
using P = AudioMark.Transcriber.TranscriberProtocol;

// Процесс-исполнитель распознавания речи (этап 9). Запускается приложением, пишет прогресс в stdout,
// результат — JSON в --output. Сеть не используется; после выхода видеопамять возвращается полностью.
Console.OutputEncoding = System.Text.Encoding.UTF8;

var options = new Dictionary<string, string>(StringComparer.Ordinal);
for (var i = 0; i + 1 < args.Length; i += 2)
    options[args[i]] = args[i + 1];

string? Opt(string name) => options.TryGetValue(name, out var v) ? v : null;
var source = P.ParseEngine(Opt(P.ArgEngine));
var model = Opt(P.ArgModel);
var runtime = Opt(P.ArgRuntime);
var cublas = Opt(P.ArgCublas) ?? runtime;
var input = Opt(P.ArgInput);
var output = Opt(P.ArgOutput);
if (source is null || model is null || runtime is null || cublas is null || input is null || output is null)
{
    Console.WriteLine(P.ErrorPrefix + "Неверные аргументы: " + string.Join(' ', args));
    return P.ExitBadArguments;
}

try
{
    var total = Stopwatch.StartNew();
    var engine = source switch
    {
        TextSource.Parakeet => SherpaTransducerEngine.Parakeet(model),
        TextSource.GigaAm => SherpaTransducerEngine.GigaAm(model),
        _ => throw new TranscriptionUnavailableException($"Движок {source} не поддерживается"),
    };

    var vadModel = Path.Combine(runtime, "silero_vad.onnx");
    NativeRuntime.EnsureFiles(runtime, cublas,
        engine.RequiredFiles.Select(f => Path.Combine(model, f)).Append(vadModel));
    NativeRuntime.Setup(runtime, cublas);

    Console.WriteLine(P.StagePrefix + "Поиск пауз…");
    var samples = WavReader.Read(input);
    var totalMs = samples.LongLength * 1000 / WavReader.SampleRate;
    var chunks = VadChunker.Split(samples, vadModel);
    var vadSec = total.Elapsed.TotalSeconds;

    Console.WriteLine(P.StagePrefix + "Загрузка модели…");
    var segments = new List<TranscribedSegment>(chunks.Count);
    var loadSec = 0.0;
    using (var session = await engine.LoadAsync(CancellationToken.None))
    {
        loadSec = total.Elapsed.TotalSeconds - vadSec;
        Console.WriteLine(P.StagePrefix + "Распознавание");
        Console.WriteLine(P.FormatProgress(0, totalMs));
        foreach (var chunk in chunks)
        {
            var part = samples[chunk.Start..chunk.End];
            var startMs = (long)chunk.Start * 1000 / WavReader.SampleRate;
            var endMs = (long)chunk.End * 1000 / WavReader.SampleRate;
            var words = session.Recognize(part, startMs);
            segments.Add(new TranscribedSegment(startMs, endMs, words));
            Console.WriteLine(P.FormatProgress(endMs, totalMs));
        }
    }

    Console.WriteLine($"{P.StagePrefix}Готово: аудио и паузы {vadSec:F1} с, загрузка {loadSec:F1} с, распознавание {total.Elapsed.TotalSeconds - vadSec - loadSec:F1} с, кусков {chunks.Count}");
    var result = new TranscriptionResult(source.Value, engine.ModelName, totalMs, total.Elapsed, segments);
    await File.WriteAllTextAsync(output, JsonSerializer.Serialize(result, TranscriptionJson.Options));
    return P.ExitOk;
}
catch (TranscriptionUnavailableException ex)
{
    Console.WriteLine(P.ErrorPrefix + ex.Message);
    return P.ExitGpuUnavailable;
}
catch (Exception ex)
{
    Console.WriteLine(P.ErrorPrefix + ex.GetType().Name + ": " + ex.Message);
    return P.ExitError;
}
