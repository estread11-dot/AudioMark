using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using AudioMark.Core;

namespace AudioMark.App;

public partial class App : Application
{
    public static AppSettings Settings { get; private set; } = new();
    public static event Action? ThemeChanged;

    public static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
    /// <summary>Программа установлена установщиком (рядом лежит деинсталлятор), а не запущена из папки сборки.</summary>
    public static bool IsInstalled => File.Exists(Path.Combine(AppContext.BaseDirectory, "unins000.exe"));

    public static string BuildDate => Meta("BuildDate") ?? "неизвестно";
    public static string BuildNumber => Meta("BuildNumber") ?? "неизвестно";

    private static string? Meta(string key) => Assembly.GetExecutingAssembly()
        .GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == key)?.Value;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandled;
        Settings = AppSettings.Load();
        Settings.ApplyYoutubeAuth();
        ApplyTheme(Settings.Theme, false);
        PasswordStore.Dir = AppSettings.Dir;
        PasswordStore.Load();
        if (!AppSettings.IsTest) TrackFileType.ApplyEditor(Settings.OpenTrackFiles, IsInstalled);
        // двойной щелчок по готовому отрезку: только его окно, без главного — открытая рядом лекция не затрагивается
        if (e.Args.FirstOrDefault(a => TrackPackage.IsPackage(a) && File.Exists(a)) is { } track)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            _ = OpenTrackOnly(track);
            return;
        }
        var w = new MainWindow();
        MainWindow = w;
        w.Show();
        var file = e.Args.FirstOrDefault(a => !a.StartsWith("--") && File.Exists(a));
        if (file is not null) w.OpenPathFromCommandLine(file);
        int shots = Array.IndexOf(e.Args, "--shots");
        if (shots >= 0 && shots + 1 < e.Args.Length)
        {
            var dir = e.Args[shots + 1];
            w.Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _ = w.RunDevScenario(dir));
        }
    }

    private async Task OpenTrackOnly(string path)
    {
        try { await TrackWindow.OpenAsync(null, path); }
        catch (Exception ex) { ReportError(ex); }
        finally { Shutdown(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        YoutubeAuthStore.CleanupTemp();
        TelegramSession.Close();
        base.OnExit(e);
    }

    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        ReportError(e.Exception);
    }

    private static void ReportError(Exception ex)
    {
        try
        {
            File.AppendAllText(Path.Combine(AppSettings.Dir, "errors.log"), $"{DateTime.Now:u}\n{ex}\n\n");
        }
        catch { /* журнал недоступен */ }
        Dialogs.Error(Current?.MainWindow, "Непредвиденная ошибка", ex.Message + "\n\nРабота продолжается; рекомендуется сохранить проект.");
    }

    /// <summary>Темы оформления: ключ, название в меню.</summary>
    public static readonly (string Key, string Title)[] Themes =
    [
        ("Coffee", "Кофе и терракота (тёмная)"),
        ("Spruce", "Ель и янтарь (тёмная)"),
        ("Midnight", "Полночь и лаванда (тёмная)"),
        ("Claude", "Крем и терракота (светлая, в духе Claude)"),
        ("Paper", "Бумага и чернила (светлая)"),
    ];

    public static void ApplyTheme(string name, bool notify = true)
    {
        if (!Themes.Any(t => t.Key == name)) name = "Coffee";
        var dict = new ResourceDictionary { Source = new Uri($"Themes/{name}.xaml", UriKind.Relative) };
        Current.Resources.MergedDictionaries[0] = dict;
        Settings.Theme = name;
        if (notify) ThemeChanged?.Invoke();
    }
}

public sealed class AppSettings
{
    public string Theme { get; set; } = "Coffee";
    public double SubtitleFontSize { get; set; } = 14;
    public string? AudioDir { get; set; }
    public string? TextDir { get; set; }
    public string? LastOpenDir { get; set; }
    public string? YoutubeDir { get; set; }
    public EncodeSettings Encode { get; set; } = new();
    public TextOptions Text { get; set; } = new();
    public double Volume { get; set; } = 1.0;
    public bool ShowTracksPanel { get; set; }
    public bool AutoWaveHeight { get; set; } = true;
    public double SubtitleLaneHeight { get; set; } = -1;
    /// <summary>Вход в YouTube: "" — без входа, "google" — вход в окне программы, "file" — файл cookies.txt, иначе имя браузера.</summary>
    public string YoutubeAuth { get; set; } = "";
    /// <summary>Скачивать ли субтитры YouTube вместе со звуком (по умолчанию нет: текст отрезка распознаётся в программе).</summary>
    public bool YoutubeSubtitles { get; set; }
    /// <summary>Локальная модель для разметки вопросов: «сервер|имя».</summary>
    public string? AiModel { get; set; }
    public string? SpeechEngine { get; set; }
    /// <summary>Проверять обновления на GitHub при запуске и устанавливать их при закрытии программы.</summary>
    public bool AutoUpdate { get; set; } = true;
    /// <summary>Метку, поставленную во время прослушивания, переносить в паузу, которая только что прозвучала.</summary>
    public bool MarkInPause { get; set; } = true;
    /// <summary>Открывать файлы .amtrack двойным щелчком в редакторе.</summary>
    public bool OpenTrackFiles { get; set; } = true;

    /// <param name="forUse">true — перед загрузкой: для входа в окне программы создаётся временный файл (удаляйте через YoutubeAuthStore.CleanupTemp).</param>
    public void ApplyYoutubeAuth(bool forUse = false)
    {
        YtDlp.CookiesFile = YoutubeAuth switch
        {
            "google" => forUse ? YoutubeAuthStore.Materialize() : null,
            _ => null
        };
        YtDlp.CookiesBrowser = null;
    }
    public List<string> Recent { get; set; } = new();
    public double WindowWidth { get; set; } = 1500;
    public double WindowHeight { get; set; } = 900;
    public bool Maximized { get; set; }

    public static string Dir
    {
        get
        {
            // AUDIOMARK_PROFILE — отдельная папка настроек для служебных проверок
            var d = Environment.GetEnvironmentVariable("AUDIOMARK_PROFILE") is { Length: > 0 } test ? test
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioMark");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    /// <summary>Служебная проверка: записи Windows о типах файлов не трогаются.</summary>
    public static bool IsTest => Environment.GetEnvironmentVariable("AUDIOMARK_PROFILE") is { Length: > 0 };

    private static string FilePath => Path.Combine(Dir, "settings.json");

    public static string DefaultDocs
    {
        get => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AudioMark");
    }

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
        }
        catch { /* повреждённые настройки — используем значения по умолчанию */ }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* не критично */ }
    }

    public void AddRecent(string path)
    {
        Recent.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        Recent.Insert(0, path);
        if (Recent.Count > 10) Recent.RemoveRange(10, Recent.Count - 10);
    }
}
