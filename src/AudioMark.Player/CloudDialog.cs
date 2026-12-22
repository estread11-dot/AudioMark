using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Сервер «облака», который живёт, пока открыт плеер, и его журнал.</summary>
public sealed class CloudHost : IDisposable
{
    private CloudServer? _server;
    public string? Error { get; private set; }
    public bool Running => _server is not null;
    public List<string> Journal { get; } = new();
    public event Action? Changed;

    /// <summary>Включает или выключает раздачу по настройкам.</summary>
    public void Apply()
    {
        _server?.Dispose();
        _server = null;
        Error = null;
        var s = App.Settings;
        if (s.CloudEnabled && Cloud.IsValidCode(s.CloudCode))
        {
            var server = new CloudServer(() => TrackLibrary.Scan(App.Settings.Folders.ToList()), s.CloudCode);
            var ui = System.Windows.Application.Current.Dispatcher;
            server.Log += line => ui.BeginInvoke(() =>
            {
                Journal.Add($"{DateTime.Now:HH:mm}  {line}");
                if (Journal.Count > 6) Journal.RemoveAt(0);
                Changed?.Invoke();
            });
            try { server.Start(); _server = server; }
            catch (SocketException) { server.Dispose(); Error = $"Порт {Cloud.Port} занят — возможно, открыт ещё один плеер AudioMark."; }
        }
        Changed?.Invoke();
    }

    /// <summary>Адреса компьютера в домашней сети — для ввода на телефоне вручную.</summary>
    public static List<string> Addresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up
                            && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
                .Select(n => n.GetIPProperties())
                .Where(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(System.Net.IPAddress.Any)))
                .SelectMany(p => p.UnicastAddresses)
                .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                .Select(a => a.Address.ToString()).Distinct().ToList();
        }
        catch (NetworkInformationException) { return []; }
    }

    public void Dispose() => _server?.Dispose();
}

/// <summary>Окно «Облако»: включение раздачи, код подключения и подсказки.</summary>
public sealed class CloudDialog : ThemedWindow
{
    public CloudDialog(Window owner, CloudHost host)
    {
        SetupDialog(owner, "Облако AudioMark", 640);
        var body = new StackPanel();
        body.Children.Add(Ui.Text(
            "Телефон и планшет забирают отрезки прямо с этого компьютера по домашней сети Wi‑Fi. Посторонних серверов нет, " +
            "всё передаваемое зашифровано, без кода подключиться нельзя.", 13, true).Margin(0, 0, 0, 12));
        var on = new CheckBox { Content = "Раздавать отрезки на телефон и планшет", IsChecked = App.Settings.CloudEnabled };
        body.Children.Add(on);
        var details = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };
        body.Children.Add(details);

        void Fill()
        {
            details.Children.Clear();
            if (host.Error is { } error)
            {
                var e = Ui.Text(error, 13);
                e.SetResourceReference(TextBlock.ForegroundProperty, "Review");
                details.Children.Add(e);
            }
            if (!host.Running) return;
            details.Children.Add(Ui.Text("Код для телефона и планшета (вводится один раз):", 13, true));
            var code = new TextBox { Text = App.Settings.CloudCode, IsReadOnly = true, FontSize = 26, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0, 2, 0, 0) };
            code.SetResourceReference(BackgroundProperty, "Bg");
            details.Children.Add(code);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 10) };
            var copy = Ui.Button("Скопировать код", () => Clipboard.SetText(App.Settings.CloudCode), false, "copy");
            copy.Margin = new Thickness(0);
            row.Children.Add(copy);
            row.Children.Add(Ui.Button("Новый код", () =>
            {
                if (!Dialogs.Confirm(this, "Новый код", "Заменить код? Устройствам, подключённым по старому коду, придётся ввести новый.", "Заменить")) return;
                App.Settings.CloudCode = Cloud.NewCode();
                App.Settings.Save();
                host.Apply();
            }));
            details.Children.Add(row);
            var addresses = CloudHost.Addresses();
            details.Children.Add(Ui.Text(
                "На телефоне: откройте AudioMark Плеер → «Облако» → введите код. Компьютер найдётся сам" +
                (addresses.Count > 0 ? $"; если нет — впишите адрес {string.Join(" или ", addresses)}." : "."), 13));
            details.Children.Add(Ui.Text(
                "• Раздача работает, пока этот плеер открыт.\n" +
                "• При первом включении Windows спросит разрешение на доступ к сети — разрешите для частных сетей.\n" +
                "• Если на компьютере включён VPN (например, Mullvad), разрешите в нём доступ к локальной сети.\n" +
                "• Телефон, планшет и компьютер должны быть в одной сети Wi‑Fi.", 12, true).Margin(0, 10, 0, 0));
            if (host.Journal.Count > 0)
                details.Children.Add(Ui.Text(string.Join("\n", host.Journal), 12, true).Margin(0, 12, 0, 0));
        }

        on.Click += (_, _) =>
        {
            App.Settings.CloudEnabled = on.IsChecked == true;
            if (App.Settings.CloudEnabled && !Cloud.IsValidCode(App.Settings.CloudCode)) App.Settings.CloudCode = Cloud.NewCode();
            App.Settings.Save();
            host.Apply();
        };
        host.Changed += Fill;
        Closed += (_, _) => host.Changed -= Fill;
        SetBody(body, Ui.Button("Готово", Close, true));
        Fill();
    }
}
