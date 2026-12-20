using System.Diagnostics;
using System.IO;
using System.Windows;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Автообновление: при запуске программа спрашивает у GitHub последнюю версию, в фоне скачивает установщик
/// и запускает его при закрытии программы — работа не прерывается.
/// </summary>
public partial class MainWindow
{
    private UpdateInfo? _pendingUpdate;
    private string? _pendingInstaller;
    private bool _updateLaunched;

    private static Version CurrentVersion => Version.TryParse(App.Version, out var v) ? v : new Version(0, 0, 0);

    private async void StartAutoUpdate()
    {
        // из папки сборки (без установщика) программа себя не обновляет
        if (!App.Settings.AutoUpdate || !App.IsInstalled) return;
        try
        {
            await Task.Delay(4000);
            var info = await Task.Run(() => Updater.CheckAsync(CurrentVersion, default));
            if (info is null) return;
            string path = await Task.Run(() => Updater.DownloadAsync(info, null, default));
            _pendingUpdate = info;
            _pendingInstaller = path;
            if (!_busy) Notify($"Доступна версия {info.Version}: обновление скачано и установится само, когда вы закроете программу. Установить сейчас — «Справка → Проверить обновления».");
        }
        catch (Exception)
        {
            // нет сети, GitHub недоступен или файл не прошёл проверку — работаем дальше на текущей версии
        }
    }

    private async void CheckUpdatesManually()
    {
        if (_busy) return;
        if (!App.IsInstalled)
        {
            Dialogs.Info(this, "Обновления", $"Эта копия запущена из папки сборки, а не установлена установщиком, поэтому сама себя не обновляет.\n\nТекущая версия: {App.Version}.");
            return;
        }
        UpdateInfo? info = _pendingUpdate;
        string? path = _pendingInstaller;
        if (info is null)
        {
            bool ok = await RunOp("Проверка обновлений", async (p, ct) =>
            {
                p.Report(new OpProgress(0.02, "Проверка обновлений"));
                info = await Task.Run(() => Updater.CheckAsync(CurrentVersion, ct), ct);
                if (info is not null) path = await Task.Run(() => Updater.DownloadAsync(info, p, ct), ct);
            });
            if (!ok) return;
        }
        if (info is null || path is null)
        {
            Dialogs.Info(this, "Обновления", $"У вас последняя версия: {App.Version}.\n\n(Если нет подключения к интернету, проверка тоже сообщает, что обновлений нет.)");
            return;
        }
        _pendingUpdate = info;
        _pendingInstaller = path;
        string notes = info.Notes.Length > 900 ? info.Notes[..900] + "…" : info.Notes;
        int choice = Dialogs.Choose(this, "Доступно обновление",
            $"Версия {info.Version} скачана (у вас {App.Version}).\n\n{notes}", "Установить сейчас", "При закрытии программы", "Не обновлять");
        if (choice == 0)
        {
            if (!ConfirmDiscard()) return;
            _relaunchAfterUpdate = true;
            Close();
        }
        else if (choice == 2 || choice < 0)
        {
            _pendingUpdate = null;
            _pendingInstaller = null;
            Notify("Обновление отложено: при следующем запуске программа предложит его снова.");
        }
        else Notify($"Версия {info.Version} установится, когда вы закроете программу.");
    }

    private bool _relaunchAfterUpdate;

    /// <summary>Запускает скачанный установщик в тихом режиме. Вызывается при закрытии программы.</summary>
    private void LaunchPendingUpdate(bool relaunch)
    {
        if (_updateLaunched || _pendingInstaller is null || !File.Exists(_pendingInstaller)) return;
        _updateLaunched = true;
        try
        {
            // /SILENT — без вопросов, с окном хода установки; папка и режим установки берутся от прежней установки
            string args = "/SILENT /SUPPRESSMSGBOXES /NORESTART /SP- /CLOSEAPPLICATIONS" + (relaunch || _relaunchAfterUpdate ? " /RELAUNCH=1" : "");
            Process.Start(new ProcessStartInfo(_pendingInstaller, args) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // пользователь отказал в повышении прав или файл недоступен — обновимся при следующем запуске
        }
    }
}
