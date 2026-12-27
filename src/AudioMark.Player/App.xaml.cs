using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using AudioMark.Core;

namespace AudioMark.App;

public partial class App : Application
{
    public static PlayerSettings Settings { get; private set; } = new();
    public static event Action? ThemeChanged;

    public static readonly (string Key, string Title)[] Themes =
    [
        ("Coffee", "Кофе и терракота"), ("Spruce", "Ель и янтарь"), ("Midnight", "Полночь и лаванда"),
        ("Claude", "Крем и терракота (светлая)"), ("Paper", "Бумага и чернила (светлая)")
    ];

    /// <summary>Виды кнопок плеера (стили — Looks/*.xaml, «Классика» — общие стили без добавок).</summary>
    public static readonly (string Key, string Title, string Hint)[] Looks =
    [
        ("classic", "Классика", "прямоугольные кнопки, как раньше"),
        ("round", "Круглые", "большая круглая кнопка по центру"),
        ("capsule", "Капсулы", "крупные скруглённые «пилюли» и толстая дорожка"),
        ("minimal", "Минимализм", "тонкие линии, без рамок")
    ];

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, a) =>
        {
            a.Handled = true;
            Dialogs.Error(Current?.MainWindow, "Непредвиденная ошибка", a.Exception.Message);
        };
        Settings = PlayerSettings.Load();
        PasswordStore.Dir = PlayerSettings.Dir;
        // проверка с учебным Telegram: действует только вместе с отдельной папкой настроек
        if (PlayerSettings.TestProfile is not null && Environment.GetEnvironmentVariable("AUDIOMARK_BOTAPI") is { Length: > 0 } server) AudioMark.Core.Telegram.BotApi.Server = server;
        PasswordStore.Load();
        // служебный запуск на тестовой библиотеке: папки заданы в командной строке, настройки пользователя не изменяются
        int fa = Array.IndexOf(e.Args, "--folders");
        if (fa >= 0 && fa + 1 < e.Args.Length)
        {
            Settings.Folders = e.Args[fa + 1].Split(';', StringSplitOptions.RemoveEmptyEntries).ToList();
            Settings.Transient = true;
        }
        // служебная проверка режима голосового движка: --voice "имя голоса" (настройки пользователя не изменяются)
        int va = Array.IndexOf(e.Args, "--voice");
        if (va >= 0 && va + 1 < e.Args.Length) { Settings.TtsVoice = e.Args[va + 1]; Settings.Transient = true; }
        // служебный снимок другого вида кнопок: --look capsule (настройки пользователя не изменяются)
        int la = Array.IndexOf(e.Args, "--look");
        if (la >= 0 && la + 1 < e.Args.Length) { Settings.Look = e.Args[la + 1]; Settings.Transient = true; }
        ApplyTheme(Settings.Theme, false);
        ApplyLook(Settings.Look);
        // служебная проверка синтеза без звука: --tts-test файл.wav [ключ голоса]
        int tt = Array.IndexOf(e.Args, "--tts-test");
        if (tt >= 0 && tt + 1 < e.Args.Length)
        {
            string outWav = e.Args[tt + 1];
            try
            {
                var voice = NeuralVoiceInfo.Find(e.Args.Length > tt + 2 ? e.Args[tt + 2] : "piper:ruslan")!;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var (first, rate) = NeuralSpeaker.Synthesize(voice, "Всем добрый вечер, друзья.", 1f);
                double load = sw.Elapsed.TotalSeconds;
                sw.Restart();
                string text = "Итак, первый вопрос. Пишет Андрей: стоит ли начинать утро с холодного душа? Смотрите, Андрей, тут всё зависит от самочувствия. Если сердце здоровое, то контраст вполне полезен.";
                var (samples, _) = NeuralSpeaker.Synthesize(voice, text, 1f);
                double gen = sw.Elapsed.TotalSeconds;
                using (var writer = new NAudio.Wave.WaveFileWriter(outWav, new NAudio.Wave.WaveFormat(rate, 16, 1)))
                    writer.WriteSamples(samples, 0, samples.Length);
                File.WriteAllText(outWav + ".txt", $"голос {voice.Title}: установлен {voice.Installed}; частота {rate} Гц; первая фраза (с загрузкой модели) {load:0.00} с; {samples.Length / (double)rate:0.0} с речи синтезировано за {gen:0.00} с (×{samples.Length / (double)rate / gen:0} быстрее реального времени)");
            }
            catch (Exception ex) { File.WriteAllText(outWav + ".txt", "FAIL: " + ex); }
            Shutdown();
            return;
        }
        // файл .amtrack от Windows (двойной щелчок или «Открыть с помощью»)
        string? file = e.Args.FirstOrDefault(a => TrackPackage.IsPackage(a) && File.Exists(a));
        if (file is not null) file = Path.GetFullPath(file);
        var instance = new SingleInstance(Settings.Transient || PlayerSettings.TestProfile is not null ? ".test" : "");
        if (file is not null && !instance.IsFirst && instance.Send(file)) { Shutdown(); return; }
        var w = new PlayerWindow();
        MainWindow = w;
        w.Show();
        if (file is not null) w.OpenFile(file);
        if (instance.IsFirst) instance.Listen(path => Dispatcher.BeginInvoke(() => w.OpenFile(path)));
        if (!Settings.Transient && PlayerSettings.TestProfile is null) TrackFileType.ApplyPlayer(Settings.OpenTrackFiles); // значок файлов .amtrack
        int shot = Array.IndexOf(e.Args, "--shot");
        if (shot >= 0 && shot + 1 < e.Args.Length) w.RunDevShot(e.Args[shot + 1]);
    }

    public static void ApplyTheme(string name, bool notify = true)
    {
        if (!Themes.Any(t => t.Key == name)) name = "Coffee";
        Current.Resources.MergedDictionaries[0] = new ResourceDictionary { Source = new Uri($"Themes/{name}.xaml", UriKind.Relative) };
        Settings.Theme = name;
        if (notify) ThemeChanged?.Invoke();
    }

    /// <summary>Подключает стили выбранного вида кнопок поверх общих; открытое окно меняется сразу.</summary>
    public static void ApplyLook(string key)
    {
        if (!Looks.Any(l => l.Key == key)) key = "classic";
        var merged = Current.Resources.MergedDictionaries;
        if (merged.FirstOrDefault(d => d.Source?.OriginalString.StartsWith("Looks/") == true) is { } old) merged.Remove(old);
        if (key != "classic")
            merged.Add(new ResourceDictionary { Source = new Uri($"Looks/{char.ToUpperInvariant(key[0])}{key[1..]}.xaml", UriKind.Relative) });
        Settings.Look = key;
    }
}

/// <summary>Настройки плеера. Папки и тема по умолчанию берутся из настроек AudioMark.</summary>
public sealed class PlayerSettings
{
    public string Theme { get; set; } = "Coffee";
    /// <summary>Вид кнопок: classic, round, capsule или minimal.</summary>
    public string Look { get; set; } = "classic";
    public List<string> Folders { get; set; } = new();
    public double Volume { get; set; } = 1.0;
    public double Speed { get; set; } = 1.0;
    public bool AutoNext { get; set; }
    /// <summary>Имя голоса синтезатора; пусто — звучит запись (голос автора).</summary>
    public string TtsVoice { get; set; } = "";
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 820;
    /// <summary>Раздавать отрезки на телефон и планшет («облако» по домашней сети) и код подключения.</summary>
    public bool CloudEnabled { get; set; }
    public string CloudCode { get; set; } = "";
    /// <summary>Открывать ли файлы .amtrack двойным щелчком (значок у них есть всегда).</summary>
    public bool OpenTrackFiles { get; set; }
    /// <summary>Проверять обновления на GitHub при запуске и устанавливать их при закрытии плеера.</summary>
    public bool AutoUpdate { get; set; } = true;

    /// <summary>Настройки заданы для одного запуска и на диск не записываются.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Transient { get => PasswordStore.ReadOnly; set => PasswordStore.ReadOnly = value; }

    /// <summary>Отдельная папка настроек для служебных проверок (переменная AUDIOMARK_PROFILE).</summary>
    public static string? TestProfile => Environment.GetEnvironmentVariable("AUDIOMARK_PROFILE") is { Length: > 0 } p ? p : null;

    public static string Dir
    {
        get
        {
            var d = TestProfile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioMark");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    /// <summary>Сюда складываются отрезки, полученные по ключу.</summary>
    public static string ReleasesDir => Path.Combine(TestProfile ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AudioMark"), "Выпуски");

    private static string FilePath => Path.Combine(Dir, "player.json");
    public static string CacheDir => TestProfile is { } test ? Path.Combine(test, "player-cache") : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMark", "player-cache");

    public static PlayerSettings Load()
    {
        PlayerSettings? s = null;
        try
        {
            if (File.Exists(FilePath)) s = JsonSerializer.Deserialize<PlayerSettings>(File.ReadAllText(FilePath));
        }
        catch (Exception ex) when (ex is IOException or JsonException) { /* настройки по умолчанию */ }
        bool first = s is null;
        s ??= new PlayerSettings();
        // при первом запуске — папки «Аудио» и «Текст» и тема из настроек AudioMark
        try
        {
            var main = Path.Combine(Dir, "settings.json");
            if (first && File.Exists(main))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(main));
                foreach (var key in new[] { "AudioDir", "TextDir" })
                    if (doc.RootElement.TryGetProperty(key, out var v) && v.GetString() is { Length: > 0 } dir && !s.Folders.Contains(dir, StringComparer.OrdinalIgnoreCase))
                        s.Folders.Add(dir);
                if (doc.RootElement.TryGetProperty("Theme", out var t) && t.GetString() is { } theme) s.Theme = theme;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException) { /* не критично */ }
        if (first && s.Folders.Count == 0)
        {
            var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "AudioMark");
            s.Folders.Add(Path.Combine(docs, "Аудио"));
            s.Folders.Add(Path.Combine(docs, "Текст"));
        }
        return s;
    }

    public void Save()
    {
        if (Transient) return;
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true })); }
        catch (IOException) { /* не критично */ }
    }
}
