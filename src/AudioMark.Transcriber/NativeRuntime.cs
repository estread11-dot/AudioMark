using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioMark.Transcriber;

namespace AudioMark.Transcriber;

/// <summary>
/// Подключает CUDA-сборку sherpa-onnx из папки runtime: библиотека C API грузится по полному пути, зависимости
/// (cuDNN, cuBLAS) ищутся через PATH процесса, в начало которого добавлены runtime и папка cuBLAS.
/// </summary>
internal static class NativeRuntime
{
    private const string CApi = "sherpa-onnx-c-api";

    public static void Setup(string runtimeFolder, string cublasFolder)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        Environment.SetEnvironmentVariable("PATH", runtimeFolder + ";" + cublasFolder + ";" + path);

        NativeLibrary.SetDllImportResolver(typeof(SherpaOnnx.OfflineRecognizer).Assembly, (name, _, _) =>
            name.StartsWith(CApi, StringComparison.OrdinalIgnoreCase)
                ? NativeLibrary.Load(Path.Combine(runtimeFolder, CApi + ".dll"))
                : IntPtr.Zero);
    }

    /// <summary>
    /// sherpa-onnx молча переходит на процессор, если CUDA не поднялась. Проверяем, что провайдер CUDA ONNX Runtime
    /// действительно загружен в процесс, иначе — ошибка (требование: никакого тихого перехода на CPU).
    /// </summary>
    public static void EnsureCudaProviderLoaded()
    {
        using var process = Process.GetCurrentProcess();
        var loaded = process.Modules.Cast<ProcessModule>()
            .Any(m => string.Equals(m.ModuleName, "onnxruntime_providers_cuda.dll", StringComparison.OrdinalIgnoreCase));
        if (!loaded)
            throw new TranscriptionUnavailableException(
                $"{TranscriberProtocol.GpuOnlyMessage}: провайдер CUDA ONNX Runtime не загрузился");
    }

    /// <summary>Проверка до создания распознавателя: драйвер CUDA и файлы на месте — понятная ошибка вместо нативного сбоя.</summary>
    public static void EnsureFiles(string runtimeFolder, string cublasFolder, IEnumerable<string> modelFiles)
    {
        if (!File.Exists(Path.Combine(Environment.SystemDirectory, "nvcuda.dll")))
            throw new TranscriptionUnavailableException($"{TranscriberProtocol.GpuOnlyMessage}: не найден драйвер CUDA (nvcuda.dll)");

        foreach (var dll in new[] { "sherpa-onnx-c-api.dll", "onnxruntime.dll", "onnxruntime_providers_cuda.dll", "cudnn64_9.dll" })
        {
            if (!File.Exists(Path.Combine(runtimeFolder, dll)))
                throw new TranscriptionUnavailableException($"{TranscriberProtocol.GpuOnlyMessage}: нет библиотеки {dll} в {runtimeFolder}");
        }

        if (!File.Exists(Path.Combine(cublasFolder, "cublas64_13.dll")))
            throw new TranscriptionUnavailableException($"{TranscriberProtocol.GpuOnlyMessage}: нет библиотеки cublas64_13.dll");

        foreach (var file in modelFiles)
        {
            if (!File.Exists(file))
                throw new TranscriptionUnavailableException($"Нет файла модели: {file}");
        }
    }
}
