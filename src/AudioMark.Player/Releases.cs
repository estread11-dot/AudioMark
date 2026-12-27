using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using AudioMark.Core;
using AudioMark.Core.Telegram;

namespace AudioMark.App;

/// <summary>Подключённый ключ: откуда плеер получает выпуски и куда складывает.</summary>
public sealed class ReleaseSource
{
    /// <summary>Ключ слушателя, зашифрован средствами Windows.</summary>
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Folder { get; set; } = "";
    /// <summary>Чем кончилась последняя проверка.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string Status { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public bool Failed { get; set; }
}

/// <summary>Получение выпусков по ключу: при запуске и раз в несколько часов плеер сам скачивает новое.</summary>
public sealed class ReleaseHost
{
    private static string FilePath => Path.Combine(PlayerSettings.Dir, "releases.json");
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(3) };
    private readonly CancellationTokenSource _stop = new();

    public List<ReleaseSource> Sources { get; private set; } = [];
    public bool Busy { get; private set; }
    public string Status { get; private set; } = "";
    public event Action? Changed;
    /// <summary>В папках появилось или исчезло что-то: список пора перечитать.</summary>
    public event Action? Received;

    public ReleaseHost() => _timer.Tick += (_, _) => _ = CheckAsync();

    public void Start()
    {
        try { if (File.Exists(FilePath)) Sources = JsonSerializer.Deserialize<List<ReleaseSource>>(File.ReadAllText(FilePath)) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { /* ключ вставят заново */ }
        _timer.Start();
        Changed?.Invoke();
        if (Sources.Count > 0) _ = CheckAsync();
    }

    public void Stop()
    {
        _timer.Stop();
        _stop.Cancel();
    }

    private void Save() => File.WriteAllText(FilePath, JsonSerializer.Serialize(Sources));

    private void Say(string text) { Status = text; Changed?.Invoke(); }

    /// <summary>Подключает ключ. Возвращает, почему не вышло; null — всё хорошо, началась загрузка.</summary>
    public async Task<string?> AddAsync(string text)
    {
        if (ListenerKey.Parse(text) is not { } key) return "Это не ключ AudioMark, или он скопирован не целиком. Ключ начинается с AM1.";
        if (Busy) return "Подождите: сейчас идёт проверка.";
        ReleaseIndex index;
        Busy = true;
        Say("Проверяю ключ…");
        try { index = await Task.Run(() => ReleaseClient.FetchIndexAsync(key, _stop.Token)) ?? throw new InvalidDataException("Ключ верный, но владелец ещё ничего не отправил. Попробуйте позже."); }
        catch (Exception ex) when (Known(ex)) { return TelegramText.Explain(ex); }
        finally { Busy = false; Say(""); }
        // тот же источник с новым ключом: папка и скачанное остаются
        var source = Sources.FirstOrDefault(s => Secret.Unprotect(s.Key) is { } old && ListenerKey.Parse(old)?.ChatId == key.ChatId);
        if (source is null)
        {
            string name = FileNaming.Sanitize(index.Title.Length > 0 ? index.Title : "Выпуски"), root = Path.Combine(PlayerSettings.ReleasesDir, name);
            string folder = root;
            for (int n = 2; Sources.Any(s => s.Folder.Equals(folder, StringComparison.OrdinalIgnoreCase)); n++) folder = $"{root} {n}";
            Sources.Add(source = new ReleaseSource { Folder = folder });
        }
        source.Key = Secret.Protect(key.Text());
        source.Title = index.Title;
        Save();
        Directory.CreateDirectory(source.Folder);
        if (!App.Settings.Folders.Any(f => source.Folder.StartsWith(f.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase) || f.Equals(source.Folder, StringComparison.OrdinalIgnoreCase)))
        {
            App.Settings.Folders.Add(source.Folder);
            App.Settings.Save();
        }
        await CheckAsync();
        return source.Failed ? source.Status : null;
    }

    /// <summary>Перестаёт следить за выпусками. Скачанное остаётся.</summary>
    public void Remove(ReleaseSource source)
    {
        Sources.Remove(source);
        Save();
        Changed?.Invoke();
    }

    public async Task CheckAsync()
    {
        if (Busy || Sources.Count == 0) return;
        Busy = true;
        bool news = false;
        try
        {
            foreach (var s in Sources.ToList())
            {
                s.Failed = false;
                try
                {
                    if (Secret.Unprotect(s.Key) is not { } text || ListenerKey.Parse(text) is not { } key) throw new KeyRejectedException("Ключ не читается. Вставьте его заново.");
                    var progress = new Progress<string>(Say);
                    var r = await Task.Run(() => ReleaseClient.SyncAsync(key, s.Folder, progress, _stop.Token));
                    if (r is null) { s.Status = "Пока ничего не отправлено."; continue; }
                    foreach (var p in r.Passwords.Where(p => !TrackPasswords.All.Contains(TrackPassword.Normalize(p)))) PasswordStore.Add(p);
                    s.Title = r.Title;
                    s.Status = $"Отрезков: {r.Total}. " + (r.Added + r.Removed == 0 ? "Нового нет." : $"Новых: {r.Added}" + (r.Removed > 0 ? $", убрано: {r.Removed}" : "") + ".");
                    news |= r.Added + r.Removed > 0;
                }
                catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
                catch (Exception ex) when (Known(ex)) { s.Failed = true; s.Status = TelegramText.Explain(ex); news = true; }
            }
        }
        finally
        {
            Busy = false;
            Say("");
            if (news && !_stop.IsCancellationRequested) Received?.Invoke();
        }
    }

    private static bool Known(Exception ex) => ex is KeyRejectedException or BotError or HttpRequestException or TaskCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or JsonException;
}

/// <summary>Окно «Выпуски по ключу».</summary>
public sealed class ReleasesDialog : ThemedWindow
{
    internal TextBox KeyBox { get; } = new() { TextWrapping = TextWrapping.Wrap, MaxLength = 1000, FontSize = 14 };
    internal Button Connect { get; }
    internal TextBlock Result { get; } = Ui.Text("", 13);

    public ReleasesDialog(Window owner, ReleaseHost host)
    {
        SetupDialog(owner, "Выпуски по ключу", 620);
        var body = new StackPanel();
        body.Children.Add(Ui.Text("Вставьте ключ, который дал вам владелец записей. Плеер сам скачает отрезки и дальше будет проверять новые при каждом запуске. Ни Telegram, ни пароли для этого не нужны.", 13.5, true).Margin(0, 0, 0, 10));
        KeyBox.FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont");
        KeyBox.MinHeight = 62;
        System.Windows.Automation.AutomationProperties.SetName(KeyBox, "Ключ");
        body.Children.Add(KeyBox);
        body.Children.Add(Result.Margin(0, 8, 0, 0));
        var list = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        body.Children.Add(list);
        void Say(string text, bool bad = false)
        {
            Result.Text = text;
            Result.SetResourceReference(TextBlock.ForegroundProperty, bad ? "Review" : "TextDim");
        }

        var check = Ui.Button("Проверить сейчас", () => _ = host.CheckAsync());
        Connect = Ui.Button("Подключить", async () =>
        {
            Connect!.IsEnabled = false;
            var problem = await host.AddAsync(KeyBox.Text);
            Connect.IsEnabled = true;
            if (problem is null) { KeyBox.Text = ""; Say("✓ Ключ подошёл, отрезки в списке."); }
            else Say(problem, true);
        }, true);
        Connect.IsDefault = true;

        bool waiting = false;
        void Fill()
        {
            if (host.Busy) { Say(host.Status); waiting = true; }
            else if (waiting) { Say(""); waiting = false; } // проверка кончилась: итог — в строке источника
            check.IsEnabled = !host.Busy && host.Sources.Count > 0;
            check.Visibility = host.Sources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            list.Children.Clear();
            foreach (var s in host.Sources)
            {
                var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
                var off = Ui.Button("Отключить", () =>
                {
                    if (Dialogs.Confirm(this, "Отключить?", $"Плеер перестанет получать новые отрезки из «{s.Title}». Скачанные останутся в папке:\n{s.Folder}", "Отключить")) host.Remove(s);
                });
                off.IsEnabled = !host.Busy;
                row.Children.Add(off.Dock(Dock.Right));
                var text = new StackPanel();
                text.Children.Add(Ui.Text(s.Title, 14, false, true));
                var st = Ui.Text(s.Status.Length > 0 ? s.Status : "Ещё не проверялось.", 12.5, true);
                if (s.Failed) st.SetResourceReference(TextBlock.ForegroundProperty, "Review");
                text.Children.Add(st);
                row.Children.Add(text);
                list.Children.Add(row);
            }
        }
        host.Changed += Fill;
        Closed += (_, _) => host.Changed -= Fill;
        SetBody(body, check, Connect, Ui.Button("Закрыть", Close));
        Fill();
        Loaded += (_, _) => KeyBox.Focus();
    }
}
