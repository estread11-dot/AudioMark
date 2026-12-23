using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Обновление плеера с GitHub: при запуске проверяется последняя версия, установщик скачивается в фоне
/// и запускается, когда плеер закрывают (или сразу, если пользователь так выбрал).
/// </summary>
public sealed class PlayerUpdate
{
    private static string Dir => Path.Combine(Path.GetDirectoryName(Updater.UpdateDir)!, "update-player");

    public static Version Current { get; } = Assembly.GetExecutingAssembly().GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);
    /// <summary>Плеер установлен установщиком, а не запущен из папки сборки.</summary>
    public static bool IsInstalled => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    /// <summary>Скачанная и проверенная новая версия.</summary>
    public UpdateInfo? Ready { get; private set; }
    public event Action? Changed;

    private string? _installer;
    private bool _busy, _launched;

    /// <summary>Тихая проверка при запуске. Нет сети или GitHub недоступен — плеер просто работает дальше.</summary>
    public async Task StartAsync()
    {
        if (!App.Settings.AutoUpdate || App.Settings.Transient || !IsInstalled) return;
        await Task.Delay(4000);
        await CheckAsync(null);
    }

    /// <summary>Проверяет и скачивает обновление. Возвращает, чем всё кончилось, — для окна настроек.</summary>
    public async Task<string> CheckAsync(IProgress<string>? progress)
    {
        if (!IsInstalled) return "Эта копия запущена из папки сборки, поэтому сама себя не обновляет.";
        if (Ready is not null) return $"Версия {Ready.Version} уже скачана.";
        if (_busy) return "Проверка уже идёт.";
        _busy = true;
        try
        {
            progress?.Report("Проверяю…");
            var info = await Task.Run(() => Updater.LatestAsync(Current, Updater.PlayerAsset, default));
            if (info is null) return "У вас последняя версия.";
            var loading = progress is null ? null : new Progress<OpProgress>(p => progress.Report($"Скачиваю версию {info.Version}: {p.Fraction * 100:0}%"));
            _installer = await Task.Run(() => Updater.DownloadAsync(info, loading, default, Dir));
            Ready = info;
            Changed?.Invoke();
            return $"Версия {info.Version} скачана.";
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or System.Text.Json.JsonException or IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return "Не удалось проверить обновления: " + ex.Message;
        }
        finally { _busy = false; }
    }

    /// <summary>Отложить до следующего запуска.</summary>
    public void Postpone()
    {
        Ready = null;
        Changed?.Invoke();
    }

    /// <summary>Запускает скачанный установщик. Вызывается при закрытии плеера.</summary>
    public void Launch(bool relaunch)
    {
        if (_launched || Ready is null || _installer is null || !File.Exists(_installer)) return;
        _launched = true;
        // /SILENT — без вопросов, с окном хода установки; папка и режим берутся от прежней установки
        string args = "/SILENT /SUPPRESSMSGBOXES /NORESTART /SP- /CLOSEAPPLICATIONS" + (relaunch ? " /RELAUNCH=1" : "");
        try { Process.Start(new ProcessStartInfo(_installer, args) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException) { /* отказ в правах — предложим при следующем запуске */ }
    }
}
