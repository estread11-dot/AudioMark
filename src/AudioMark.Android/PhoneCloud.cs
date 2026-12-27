using Android.Content;
using AudioMark.Core;

namespace AudioMark.Mobile;

/// <summary>Синхронизация с «облаком» на компьютере: одна на всё приложение, переживает поворот экрана.</summary>
internal static class PhoneCloud
{
    public static bool Busy { get; private set; }
    /// <summary>Что сейчас происходит или чем кончилась последняя попытка.</summary>
    public static string Status { get; private set; } = "";
    public static event Action? Changed;
    /// <summary>Компьютер передал пароль: закрытые отрезки можно открыть, список пора перечитать.</summary>
    public static bool NewPasswords { get; private set; }

    /// <summary>Папка отрезков с компьютера: внутри собственной папки приложения, синхронизация распоряжается ею целиком.</summary>
    private static string Folder(Context c) => System.IO.Path.Combine(c.GetExternalFilesDir(null)!.AbsolutePath, "cloud");

    /// <summary>Вызывается из главного потока. Возвращает результат или null, если синхронизировать не удалось.</summary>
    public static async Task<CloudSyncResult?> SyncAsync(Context context)
    {
        if (Busy) return null;
        Busy = true;
        Status = "Ищу компьютер…";
        Changed?.Invoke();
        var app = context.ApplicationContext!;
        try
        {
            string code = Prefs.CloudCode(app), address = Prefs.CloudAddress(app), folder = Folder(app);
            var progress = new Progress<string>(s => { if (Busy) { Status = s; Changed?.Invoke(); } });
            var r = await Task.Run(() => CloudClient.SyncAsync(code, address, folder, progress, CancellationToken.None));
            Prefs.SetCloudAddress(app, r.Address);
            NewPasswords = false;
            foreach (var p in r.Passwords.Where(p => !TrackPasswords.All.Contains(TrackPassword.Normalize(p))))
            {
                Prefs.AddTrackPassword(app, p);
                NewPasswords = true;
            }
            Status = r.Downloaded == 0 && r.Removed == 0
                ? $"Всё актуально. Компьютер: {r.Server}."
                : $"Получено файлов: {r.Downloaded}" + (r.Removed > 0 ? $", убрано: {r.Removed}" : "") + $". Компьютер: {r.Server}.";
            return r;
        }
        catch (Exception ex)
        {
            Status = ex is CloudCodeException or System.IO.IOException ? ex.Message : "Не удалось синхронизировать: " + ex.Message;
            return null;
        }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }
}
