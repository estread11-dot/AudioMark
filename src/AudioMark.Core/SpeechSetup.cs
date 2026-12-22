using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.IO.Compression;

namespace AudioMark.Core;

public enum SpeechArchive { None, Zip, TarBz2 }

/// <summary>Скачиваемый файл: официальный источник, точный размер и SHA-256.</summary>
/// <param name="Pick">Имена файлов, которые берутся из архива (маска с одной «*»).</param>
public sealed record SpeechDownload(string Url, long Size, string Sha256, SpeechArchive Archive = SpeechArchive.None, string[]? Pick = null)
{
    public string FileName => Url[(Url.LastIndexOf('/') + 1)..];
}

/// <summary>Компонент распознавания: что скачать, куда положить и по каким файлам видно, что он на месте.</summary>
public sealed record SpeechPart(string Title, string Folder, SpeechDownload[] Downloads, string[] Files)
{
    public long Size => Downloads.Sum(d => d.Size);
}

public sealed record SpeechSetupProgress(string Message, long Received, long Total);

/// <summary>
/// Скачивание компонентов распознавания речи в собственную папку AudioMark: только официальные адреса с закреплёнными
/// версиями, проверка размера и SHA-256 каждого файла, докачка после обрыва. Из архивов берутся только нужные файлы.
/// </summary>
public static class SpeechSetup
{
    private const string Sherpa = "https://github.com/k2-fsa/sherpa-onnx/releases/download/";
    private const string Parakeet = "https://huggingface.co/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v3/resolve/1a468a35cbba69418f126de829e75261dea4a4e4/";
    private const string Nvidia = "https://developer.download.nvidia.com/compute/";

    private static readonly string[] SherpaDlls = ["sherpa-onnx-c-api.dll", "onnxruntime.dll", "onnxruntime_providers_cuda.dll", "onnxruntime_providers_shared.dll"];
    private static readonly string[] CudnnDlls =
    [
        "cudnn64_9.dll", "cudnn_adv64_9.dll", "cudnn_cnn64_9.dll", "cudnn_engines_precompiled64_9.dll", "cudnn_engines_runtime_compiled64_9.dll",
        "cudnn_engines_tensor_ir64_9.dll", "cudnn_ext64_9.dll", "cudnn_graph64_9.dll", "cudnn_heuristic64_9.dll", "cudnn_ops64_9.dll"
    ];
    private static readonly string[] CublasDlls = ["cublas64_13.dll", "cublasLt64_13.dll"];

    public static readonly SpeechPart Runtime = new("Библиотеки распознавания (sherpa-onnx с CUDA)", "runtime",
        [new(Sherpa + "v1.13.8/sherpa-onnx-v1.13.8-cuda-13.x-cudnn-9.x-onnxruntime1.28.2-win-x64-cuda.tar.bz2", 478110488,
            "1702e4a1ee68a07422469a7ec1d304a54b43a345ad888daf8e0b0257004a3273", SpeechArchive.TarBz2, SherpaDlls)],
        SherpaDlls);

    public static readonly SpeechPart Vad = new("Поиск пауз (Silero VAD)", "runtime",
        [new(Sherpa + "asr-models/silero_vad.onnx", 643854, "9e2449e1087496d8d4caba907f23e0bd3f78d91fa552479bb9c23ac09cbb1fd6")],
        ["silero_vad.onnx"]);

    public static readonly SpeechPart Cudnn = new("NVIDIA cuDNN 9.26", "runtime",
        [new(Nvidia + "cudnn/redist/cudnn/windows-x86_64/cudnn-windows-x86_64-9.26.0.51_cuda13-archive.zip", 1279656673,
            "f8610d403685c918e690de5b1ec68da0b4b1358a6be62627591362b7eb811644", SpeechArchive.Zip, ["cudnn*.dll"])],
        CudnnDlls);

    public static readonly SpeechPart Cublas = new("NVIDIA cuBLAS 13.8", "runtime",
        [new(Nvidia + "cuda/redist/libcublas/windows-x86_64/libcublas-windows-x86_64-13.8.0.4-archive.zip", 422415931,
            "0974318e9861a61cb9091cf7de8d4c2880e9787fe311cb4bcbd08865663c5f43", SpeechArchive.Zip, CublasDlls)],
        CublasDlls);

    public static readonly SpeechPart ParakeetModel = new("Модель NVIDIA Parakeet TDT 0.6B v3", "parakeet-tdt-0.6b-v3",
        [
            new(Parakeet + "encoder.onnx", 41766257, "3eed7ce424bf8339ad09233533c687e2dbd07e74ccf5027b5e7344019ea373b0"),
            new(Parakeet + "encoder.weights", 2435420160, "3af3f51af5f2d01dbbf5af47d42c7962a2c205f11004254bb4f2b979862f39a8"),
            new(Parakeet + "decoder.onnx", 47233743, "d593cdb0e571f5a457ec2219af9968cbf6b0e8198e8f7839b40a8754593bf68c"),
            new(Parakeet + "joiner.onnx", 25286330, "b9b0bcf88ac571902e69a6536223ed2d94885e981b85045410f1403d53121a63"),
            new(Parakeet + "tokens.txt", 93939, "d58544679ea4bc6ac563d1f545eb7d474bd6cfa467f0a6e2c1dc1c7d37e3c35d")
        ],
        ["encoder.onnx", "encoder.weights", "decoder.onnx", "joiner.onnx", "tokens.txt"]);

    public static readonly SpeechPart GigaAmModel = new("Модель GigaAM v4 (по желанию)", "gigaam-v4",
        [new(Sherpa + "asr-models/sherpa-onnx-nemo-transducer-punct-giga-am-v4-ru-en-2026-11-28.tar.bz2", 166999918,
            "e4221f872c942dd8b552df3c855eb7a7a01ab11893a0aceae7578bef2b5b2b23", SpeechArchive.TarBz2,
            ["encoder.int8.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt"])],
        ["encoder.int8.onnx", "decoder.onnx", "joiner.onnx", "tokens.txt"]);

    /// <summary>Есть ли драйвер видеокарты NVIDIA: без него распознавание не запустится.</summary>
    public static bool HasNvidia => File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll"));

    /// <summary>Что нужно движку. cuBLAS не качается, если он уже есть в установленном CUDA Toolkit 13.</summary>
    public static IEnumerable<SpeechPart> PartsFor(SpeechEngine engine)
    {
        yield return Runtime;
        yield return Vad;
        yield return Cudnn;
        if (Transcriber.CudaToolkitBin is null) yield return Cublas;
        yield return engine.Key == "gigaam" ? GigaAmModel : ParakeetModel;
    }

    public static bool IsPresent(SpeechPart part, string root) => part.Files.All(f => File.Exists(Path.Combine(root, part.Folder, f)));

    /// <summary>Скачивает и раскладывает всё, чего ещё нет в <paramref name="root"/>.</summary>
    public static async Task InstallAsync(IEnumerable<SpeechPart> parts, string root, HttpClient http,
        IProgress<SpeechSetupProgress>? progress, CancellationToken ct)
    {
        var pending = parts.Where(p => !IsPresent(p, root)).ToList();
        long total = pending.Sum(p => p.Size), done = 0;
        string temp = Path.Combine(root, ".download");
        Directory.CreateDirectory(temp);
        foreach (var part in pending)
        {
            string target = Path.Combine(root, part.Folder);
            Directory.CreateDirectory(target);
            foreach (var d in part.Downloads)
            {
                string file = Path.Combine(temp, d.FileName);
                long before = done;
                // уже разложенный обычный файл повторно не качается
                if (d.Archive == SpeechArchive.None && new FileInfo(Path.Combine(target, d.FileName)) is { Exists: true } have && have.Length == d.Size)
                {
                    done += d.Size;
                    continue;
                }
                await DownloadAsync(d, file, http, n => progress?.Report(new($"Скачивание: {part.Title}", before + n, total)), ct).ConfigureAwait(false);
                done += d.Size;
                progress?.Report(new($"Установка: {part.Title}", done, total));
                await PlaceAsync(d, file, target, ct).ConfigureAwait(false);
            }
            var missing = part.Files.Where(f => !File.Exists(Path.Combine(target, f))).ToList();
            if (missing.Count > 0) throw new IOException($"{part.Title}: после установки нет файлов {string.Join(", ", missing)}.");
        }
        try { Directory.Delete(temp, true); } catch (IOException) { /* остатки не мешают */ }
    }

    private static async Task DownloadAsync(SpeechDownload d, string file, HttpClient http, Action<long> report, CancellationToken ct)
    {
        if (File.Exists(file) && new FileInfo(file).Length == d.Size && await HashAsync(file, ct).ConfigureAwait(false) == d.Sha256)
        {
            report(d.Size);
            return;
        }
        string partial = file + ".part";
        long have = File.Exists(partial) ? new FileInfo(partial).Length : 0;
        if (have > d.Size) { File.Delete(partial); have = 0; }
        if (have < d.Size)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, d.Url);
            if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.StatusCode != HttpStatusCode.PartialContent) have = 0; // докачка не поддержана — сначала
            await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var target = new FileStream(partial, have > 0 ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
            var buffer = new byte[1 << 20];
            long reported = 0;
            int read;
            while ((read = await source.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await target.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                have += read;
                if (have - reported >= 1 << 20) { reported = have; report(have); }
            }
        }
        long length = new FileInfo(partial).Length;
        // недокачанный файл остаётся: следующая попытка продолжит с того же места
        if (length < d.Size) throw new IOException($"Скачивание {d.FileName} прервалось. Нажмите «Скачать» ещё раз — оно продолжится.");
        if (length > d.Size || await HashAsync(partial, ct).ConfigureAwait(false) != d.Sha256)
        {
            File.Delete(partial);
            throw new IOException($"Файл {d.FileName} повреждён или подменён: контрольная сумма не совпала. Скачайте ещё раз.");
        }
        File.Move(partial, file, true);
        report(d.Size);
    }

    private static async Task<string> HashAsync(string file, CancellationToken ct)
    {
        await using var s = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(s, ct).ConfigureAwait(false)).ToLowerInvariant();
    }

    /// <summary>Кладёт скачанный файл или нужные файлы из архива в папку компонента; архив удаляется.</summary>
    private static async Task PlaceAsync(SpeechDownload d, string file, string target, CancellationToken ct)
    {
        if (d.Archive == SpeechArchive.None)
        {
            File.Move(file, Path.Combine(target, d.FileName), true);
            return;
        }
        if (d.Archive == SpeechArchive.Zip)
        {
            await Task.Run(() =>
            {
                using var zip = ZipFile.OpenRead(file);
                foreach (var e in zip.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (e.Name.Length > 0 && Wanted(d, e.Name)) e.ExtractToFile(Path.Combine(target, e.Name), true);
                }
            }, ct).ConfigureAwait(false);
        }
        else
        {
            // .tar.bz2 распаковывает tar из Windows — во временную папку, откуда берутся только нужные файлы
            string unpack = file + ".dir";
            if (Directory.Exists(unpack)) Directory.Delete(unpack, true);
            Directory.CreateDirectory(unpack);
            var r = await ProcessRunner.RunAsync(Path.Combine(Environment.SystemDirectory, "tar.exe"), ["-xf", file, "-C", unpack], ct).ConfigureAwait(false);
            if (r.ExitCode != 0) throw new IOException("Не удалось распаковать архив: " + ProcessRunner.LastLines(r.StdErr));
            foreach (var f in Directory.EnumerateFiles(unpack, "*", SearchOption.AllDirectories))
                if (Wanted(d, Path.GetFileName(f))) File.Move(f, Path.Combine(target, Path.GetFileName(f)), true);
            Directory.Delete(unpack, true);
        }
        File.Delete(file);
    }

    private static bool Wanted(SpeechDownload d, string name) => (d.Pick ?? []).Any(p =>
    {
        int star = p.IndexOf('*');
        return star < 0
            ? name.Equals(p, StringComparison.OrdinalIgnoreCase)
            : name.Length >= p.Length - 1 && name.StartsWith(p[..star], StringComparison.OrdinalIgnoreCase) && name.EndsWith(p[(star + 1)..], StringComparison.OrdinalIgnoreCase);
    });
}
