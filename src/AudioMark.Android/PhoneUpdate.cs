using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Widget;
using AudioMark.Core;

namespace AudioMark.Mobile;

/// <summary>
/// Обновление приложения с GitHub. Приложение само узнаёт о новой версии, но скачивает её только по нажатию;
/// установку Android подтверждает у пользователя. Чужой файл не встанет: Android требует ту же подпись.
/// </summary>
internal static class PhoneUpdate
{
    private const long CheckEveryMs = 6 * 60 * 60 * 1000;

    /// <summary>Новая версия, если она есть.</summary>
    public static UpdateInfo? Found { get; private set; }
    public static bool Busy { get; private set; }
    /// <summary>Подпись кнопки обновления в списке.</summary>
    public static string Status { get; private set; } = "";
    public static event Action? Changed;

    public static Version Current(Context c) =>
        Updater.ParseVersion(c.PackageManager!.GetPackageInfo(c.PackageName!, PackageInfoFlags.MetaData)!.VersionName ?? "") ?? new Version(0, 0, 0);

    /// <summary>Тихая проверка: не чаще раза в шесть часов.</summary>
    public static async Task CheckQuietly(Context c)
    {
        long now = Java.Lang.JavaSystem.CurrentTimeMillis();
        if (!Prefs.UpdateCheck(c) || Found is not null || Math.Abs(now - Prefs.UpdateCheckedAt(c)) < CheckEveryMs) return;
        await CheckAsync(c);
    }

    /// <summary>Проверяет, есть ли новая версия. Возвращает, чем кончилось, — для показа после нажатия.</summary>
    public static async Task<string> CheckAsync(Context c)
    {
        if (Busy) return "Проверка уже идёт.";
        Busy = true;
        try
        {
            var current = Current(c);
            Found = await Task.Run(() => Updater.LatestAsync(current, Updater.AndroidAsset, CancellationToken.None));
            Prefs.SetUpdateCheckedAt(c, Java.Lang.JavaSystem.CurrentTimeMillis());
            Status = Found is null ? "" : $"Доступна версия {Found.Version} — обновить";
            return Found is null ? $"У вас последняя версия: {current}." : $"Доступна версия {Found.Version}.";
        }
        catch (Exception ex) { return "Не удалось проверить обновления: " + ex.Message; }
        finally
        {
            Busy = false;
            Changed?.Invoke();
        }
    }

    /// <summary>Скачивает новую версию, проверяет контрольную сумму и передаёт её установщику Android.</summary>
    public static async Task InstallAsync(Context context)
    {
        if (Busy || Found is not { } info) return;
        Busy = true;
        var c = context.ApplicationContext!;
        try
        {
            Say("Скачиваю обновление…");
            var progress = new Progress<OpProgress>(p => { if (Busy) Say($"Скачиваю обновление: {p.Fraction * 100:0}%"); });
            string dir = System.IO.Path.Combine(c.CacheDir!.AbsolutePath, "update");
            string apk = await Task.Run(() => Updater.DownloadAsync(info, progress, CancellationToken.None, dir));
            Say("Открываю установщик…");
            await Task.Run(() => Commit(c, apk));
        }
        catch (Exception ex)
        {
            Toast.MakeText(c, "Не удалось обновить: " + ex.Message, ToastLength.Long)!.Show();
        }
        finally
        {
            Busy = false;
            Say($"Доступна версия {info.Version} — обновить");
        }
    }

    private static void Commit(Context c, string apk)
    {
        var installer = c.PackageManager!.PackageInstaller;
        int id = installer.CreateSession(new PackageInstaller.SessionParams(PackageInstallMode.FullInstall));
        using var session = installer.OpenSession(id);
        using (var source = System.IO.File.OpenRead(apk))
        using (var target = session.OpenWrite("base.apk", 0, source.Length))
        {
            source.CopyTo(target);
            session.Fsync(target);
        }
        var flags = PendingIntentFlags.UpdateCurrent;
        if (OperatingSystem.IsAndroidVersionAtLeast(31)) flags |= PendingIntentFlags.Mutable; // ответ дописывает сам Android
        var answer = PendingIntent.GetBroadcast(c, id, new Intent(c, typeof(InstallReceiver)), flags)!;
        session.Commit(answer.IntentSender!);
    }

    private static void Say(string text)
    {
        Status = text;
        Changed?.Invoke();
    }
}

/// <summary>Ответ установщика Android: просьба показать подтверждение или причина отказа. Снаружи приложения недоступен.</summary>
[BroadcastReceiver(Exported = false)]
internal sealed class InstallReceiver : BroadcastReceiver
{
    public override void OnReceive(Context? context, Intent? intent)
    {
        if (context is null || intent is null) return;
        var status = (PackageInstallStatus)intent.GetIntExtra(PackageInstaller.ExtraStatus, (int)PackageInstallStatus.Failure);
        if (status == PackageInstallStatus.PendingUserAction)
        {
#pragma warning disable CA1422 // прежний способ чтения работает на всех версиях
            if (intent.GetParcelableExtra(Intent.ExtraIntent) is Intent confirm) context.StartActivity(confirm.AddFlags(ActivityFlags.NewTask));
#pragma warning restore CA1422
        }
        else if (status is not (PackageInstallStatus.Success or PackageInstallStatus.FailureAborted))
            Toast.MakeText(context, "Android не установил обновление: " + intent.GetStringExtra(PackageInstaller.ExtraStatusMessage), ToastLength.Long)!.Show();
    }
}
