using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

    /// <summary>Работает ли сейчас VPN: с ним телефон часто не видит компьютер.</summary>
    public static bool VpnActive()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces().Any(n => n.OperationalStatus == OperationalStatus.Up
                && (n.NetworkInterfaceType == NetworkInterfaceType.Ppp
                    || Regex.IsMatch(n.Name + " " + n.Description, @"mullvad|wireguard|wintun|openvpn|tap-windows|nordlynx|\bvpn\b", RegexOptions.IgnoreCase)));
        }
        catch (NetworkInformationException) { return false; }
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
            if (CloudHost.VpnActive())
            {
                var warning = Ui.Text("Сейчас на компьютере включён VPN, и телефон может его не увидеть. Разрешите в VPN доступ к локальной сети " +
                                      "(в Mullvad: Settings → VPN settings → Local network sharing) или выключите VPN на время синхронизации.", 13);
                warning.SetResourceReference(TextBlock.ForegroundProperty, "Review");
                details.Children.Add(warning.Margin(0, 0, 0, 12));
            }
            var addresses = CloudHost.Addresses();
            var columns = new Grid();
            columns.ColumnDefinitions.Add(new ColumnDefinition());
            columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var left = new StackPanel { Margin = new Thickness(0, 0, 18, 0) };
            columns.Children.Add(left);
            var qr = new Border { Child = QrImage(Cloud.PairingLink(App.Settings.CloudCode, addresses), 200), Background = Brushes.White, Padding = new Thickness(4), CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Top };
            Grid.SetColumn(qr, 1);
            columns.Children.Add(qr);
            details.Children.Add(columns);

            left.Children.Add(Ui.Text("На телефоне: AudioMark Плеер → «Облако» → «Сканировать QR-код» и наведите камеру на этот квадрат. Набирать ничего не нужно.", 13));
            left.Children.Add(Ui.Text("Или вручную по коду:", 13, true).Margin(0, 12, 0, 0));
            var code = new TextBox { Text = App.Settings.CloudCode, IsReadOnly = true, FontSize = 24, FontWeight = FontWeights.SemiBold, BorderThickness = new Thickness(0), Padding = new Thickness(0), Margin = new Thickness(0, 2, 0, 0) };
            code.SetResourceReference(BackgroundProperty, "Bg");
            left.Children.Add(code);
            if (addresses.Count > 0) left.Children.Add(Ui.Text($"Адрес, если компьютер не найдётся сам: {string.Join(" или ", addresses)}", 12, true));
            var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
            var copy = Ui.Button("Скопировать код", () => Clipboard.SetText(App.Settings.CloudCode), false, "copy");
            copy.Margin = new Thickness(0);
            row.Children.Add(copy);
            row.Children.Add(Ui.Button("Новый код", () =>
            {
                if (!Dialogs.Confirm(this, "Новый код", "Заменить код? Устройствам, подключённым по старому коду, придётся подключиться заново.", "Заменить")) return;
                App.Settings.CloudCode = Cloud.NewCode();
                App.Settings.Save();
                host.Apply();
            }));
            left.Children.Add(row);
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
        // VPN включили или выключили, сменился адрес — предупреждение и QR-код обновляются сами
        NetworkAddressChangedEventHandler network = (_, _) => Dispatcher.BeginInvoke(Fill);
        NetworkChange.NetworkAddressChanged += network;
        Closed += (_, _) => { host.Changed -= Fill; NetworkChange.NetworkAddressChanged -= network; };
        SetBody(body, Ui.Button("Готово", Close, true));
        Fill();
    }

    /// <summary>QR-код для телефона: чёрное на белом при любой теме — так камера читает его надёжнее.</summary>
    private static System.Windows.Controls.Image QrImage(string text, double size)
    {
        var hints = new Dictionary<ZXing.EncodeHintType, object>
        {
            [ZXing.EncodeHintType.ERROR_CORRECTION] = ZXing.QrCode.Internal.ErrorCorrectionLevel.M,
            [ZXing.EncodeHintType.MARGIN] = 3,
        };
        var matrix = new ZXing.QrCode.QRCodeWriter().encode(text, ZXing.BarcodeFormat.QR_CODE, 0, 0, hints);
        var pixels = new byte[matrix.Width * matrix.Height];
        for (int y = 0; y < matrix.Height; y++)
            for (int x = 0; x < matrix.Width; x++)
                pixels[y * matrix.Width + x] = matrix[x, y] ? (byte)0 : (byte)255;
        var image = new System.Windows.Controls.Image
        {
            Width = size, Height = size,
            Source = BitmapSource.Create(matrix.Width, matrix.Height, 96, 96, PixelFormats.Gray8, null, pixels, matrix.Width),
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }
}
