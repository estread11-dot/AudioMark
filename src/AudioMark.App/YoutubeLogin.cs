using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace AudioMark.App;

/// <summary>
/// Хранение входа в YouTube, выполненного в окне программы. На диске данные лежат зашифрованными
/// средствами Windows (DPAPI, только для текущего пользователя); открытый файл для yt-dlp создаётся
/// на время загрузки и удаляется сразу после неё.
/// </summary>
public static class YoutubeAuthStore
{
    private static string EncPath => Path.Combine(AppSettings.Dir, "youtube-login.bin");
    private static string TempDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMark", "session");
    private static string TempPath => Path.Combine(TempDir, "yt-cookies.txt");
    public static string WebViewDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMark", "webview");

    public static bool HasLogin => File.Exists(EncPath);
    public static DateTime? SavedAt => HasLogin ? File.GetLastWriteTime(EncPath) : null;

    public static void Save(string netscapeCookies)
    {
        var data = ProtectedData.Protect(Encoding.UTF8.GetBytes(netscapeCookies), null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(EncPath, data);
    }

    /// <summary>Создаёт временный открытый файл для yt-dlp. Возвращает путь или null, если входа нет.</summary>
    public static string? Materialize()
    {
        if (!HasLogin) return null;
        try
        {
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(EncPath), null, DataProtectionScope.CurrentUser);
            Directory.CreateDirectory(TempDir);
            File.WriteAllBytes(TempPath, plain);
            return TempPath;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException)
        {
            return null;
        }
    }

    public static void CleanupTemp()
    {
        try { if (File.Exists(TempPath)) File.Delete(TempPath); } catch (IOException) { /* занят — удалится при выходе */ }
    }

    public static void Clear()
    {
        CleanupTemp();
        try { if (File.Exists(EncPath)) File.Delete(EncPath); } catch (IOException) { /* не критично */ }
    }
}

/// <summary>Окно входа в аккаунт Google/YouTube. Пароль вводится на странице Google — программа его не видит.</summary>
public sealed class YoutubeLoginWindow : ThemedWindow
{
    private readonly WebView2 _web = new();
    private readonly TextBlock _status = Ui.Text("Загрузка страницы входа…", 13, true);
    public bool Saved { get; private set; }
    public string StatusText => _status.Text;
    public string? CurrentUrl => _web.CoreWebView2?.Source;

    public YoutubeLoginWindow(Window owner)
    {
        Title = "Вход в аккаунт YouTube";
        Width = 1040;
        Height = Math.Min(820, SystemParameters.WorkArea.Height - 60);
        MinWidth = 720;
        MinHeight = 520;
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var dock = new DockPanel();
        var bar = new DockPanel { Margin = new Thickness(14, 10, 14, 12), LastChildFill = true };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(Ui.Button("Готово — я вошёл", SaveLogin, true));
        buttons.Children.Add(Ui.Button("Выйти из аккаунта", SignOut));
        buttons.Children.Add(Ui.Button("Закрыть", Close));
        bar.Children.Add(buttons.Dock(Dock.Right));
        bar.Children.Add(_status);
        dock.Children.Add(bar.Dock(Dock.Bottom));
        var hint = Ui.Text("Войдите в свой аккаунт Google как в обычном браузере. Когда откроется YouTube и справа вверху появится значок вашего аккаунта, нажмите «Готово — я вошёл».", 12.5, true)
            .Margin(14, 10, 14, 8);
        dock.Children.Add(hint.Dock(Dock.Top));
        dock.Children.Add(_web);
        Content = dock;
        Loaded += async (_, _) => await InitAsync();
        Closed += (_, _) => _web.Dispose();
    }

    private async Task InitAsync()
    {
        try
        {
            Directory.CreateDirectory(YoutubeAuthStore.WebViewDir);
            var env = await CoreWebView2Environment.CreateAsync(null, YoutubeAuthStore.WebViewDir);
            await _web.EnsureCoreWebView2Async(env);
            _web.CoreWebView2.Settings.AreDevToolsEnabled = false;
            _web.CoreWebView2.Settings.IsPasswordAutosaveEnabled = false;
            _web.CoreWebView2.NewWindowRequested += (_, e) => { e.Handled = true; _web.CoreWebView2.Navigate(e.Uri); };
            _web.CoreWebView2.NavigationCompleted += async (_, _) => await UpdateStatusAsync();
            _web.CoreWebView2.Navigate("https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F");
        }
        catch (Exception ex)
        {
            _status.Text = "Не удалось открыть встроенный браузер (нужен компонент Microsoft Edge WebView2): " + ex.Message;
        }
    }

    private async Task<List<CoreWebView2Cookie>> GetCookiesAsync()
    {
        var all = new List<CoreWebView2Cookie>();
        foreach (var url in new[] { "https://www.youtube.com", "https://accounts.google.com" })
            all.AddRange(await _web.CoreWebView2.CookieManager.GetCookiesAsync(url));
        return all.GroupBy(c => (c.Domain, c.Path, c.Name)).Select(g => g.First()).ToList();
    }

    private static bool LooksSignedIn(IEnumerable<CoreWebView2Cookie> cookies) =>
        cookies.Any(c => c.Domain.Contains("youtube.com") && c.Name is "SAPISID" or "__Secure-3PAPISID" or "LOGIN_INFO");

    private async Task UpdateStatusAsync()
    {
        try
        {
            bool signed = LooksSignedIn(await GetCookiesAsync());
            _status.Text = signed
                ? "Вход выполнен. Нажмите «Готово — я вошёл»."
                : "Вход ещё не выполнен. Войдите в аккаунт на странице выше.";
        }
        catch (Exception) { /* страница ещё загружается */ }
    }

    private async void SaveLogin()
    {
        try
        {
            if (_web.CoreWebView2 is null) return;
            var cookies = await GetCookiesAsync();
            if (!LooksSignedIn(cookies))
            {
                Dialogs.Info(this, Title, "Похоже, вход ещё не выполнен: YouTube не выдал данные аккаунта. Завершите вход на странице и дождитесь, пока откроется YouTube.");
                return;
            }
            var sb = new StringBuilder("# Netscape HTTP Cookie File\n");
            foreach (var c in cookies)
            {
                long exp = c.IsSession ? 0 : new DateTimeOffset(c.Expires.ToUniversalTime()).ToUnixTimeSeconds();
                sb.Append(c.IsHttpOnly ? "#HttpOnly_" : "").Append(c.Domain).Append('\t')
                  .Append(c.Domain.StartsWith('.') ? "TRUE" : "FALSE").Append('\t')
                  .Append(c.Path).Append('\t').Append(c.IsSecure ? "TRUE" : "FALSE").Append('\t')
                  .Append(exp).Append('\t').Append(c.Name).Append('\t').Append(c.Value).Append('\n');
            }
            YoutubeAuthStore.Save(sb.ToString());
            Saved = true;
            Close();
        }
        catch (Exception ex)
        {
            Dialogs.Error(this, Title, "Не удалось сохранить вход: " + ex.Message);
        }
    }

    private void SignOut()
    {
        if (!Dialogs.Confirm(this, Title, "Выйти из аккаунта в AudioMark? Сохранённый вход будет удалён с этого компьютера. На ваш обычный браузер это не влияет.", "Выйти")) return;
        YoutubeAuthStore.Clear();
        try
        {
            _web.CoreWebView2?.CookieManager.DeleteAllCookies();
            _web.CoreWebView2?.Navigate("https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F");
        }
        catch (Exception) { /* браузер не инициализирован */ }
        _status.Text = "Вы вышли из аккаунта. Сохранённый вход удалён.";
    }
}
