using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// «AudioMark Плеер»: слева список экспортированных отрезков с поиском, справа плеер,
/// текст отрезка с подсветкой звучащей фразы и ссылка на YouTube с отметкой времени.
/// </summary>
public sealed class PlayerWindow : ThemedWindow
{
    private readonly MediaPlayer _mp = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private List<TrackItem> _all = new();
    private TrackItem? _cur;
    private bool _playing, _updating, _scanning, _scanAgain;
    private double _duration;
    private int _shownWords;
    // режим «голосовой движок»: текст отрезка читает синтезатор Windows вместо записи
    private System.Speech.Synthesis.SpeechSynthesizer? _tts;
    private int _ttsFrom, _ttsWord = -1;
    private List<int> _ttsOffsets = new();
    private bool _ttsMuted;
    private bool TtsMode => App.Settings.TtsVoice.Length > 0 && _words.Count > 0;
    // естественный голос (Piper): фразы синтезируются на лету
    private readonly NeuralSpeaker _neural = new();
    // «облако»: раздача отрезков телефону и планшету, пока плеер открыт
    private readonly CloudHost _cloud = new();
    private readonly List<string> _opened = new(); // файлы, открытые двойным щелчком не из папок библиотеки
    private string? _pendingOpen;
    private NeuralVoiceInfo? NeuralVoice => NeuralVoiceInfo.Find(App.Settings.TtsVoice) is { Installed: true } v ? v : null;
    private bool NeuralMode => TtsMode && NeuralVoice is not null;
    private readonly List<(double Time, System.Windows.Documents.Run Run)> _words = new();

    private readonly ListBox _list = new();
    private readonly TextBox _search = new() { Padding = new Thickness(10, 6, 10, 6) };
    private readonly TextBlock _count = Ui.Text("", 12, true);
    private readonly TextBlock _hint = Ui.Text("", 13, true);
    private readonly PlayerUpdate _update = new();
    private bool _relaunch; // «Установить сейчас»: после обновления плеер откроется снова
    private readonly Button _unlock; // «Ввести пароль», пока есть закрытые отрезки
    private readonly TextBlock _title = Ui.Text("Выберите отрезок слева", 24, false, true);
    private readonly TextBlock _sub = Ui.Text("", 13, true);
    private readonly TextBlock _time = Ui.Text("00:00 / 00:00", 14);
    private readonly TextBlock _timeLeft = Ui.Text("00:00", 14); // «прошло» под дорожкой — в новых видах
    // части карточки управления, которые разные виды кнопок расставляют по-своему
    private readonly Border _card;
    private readonly Button _prev, _next;
    private readonly StackPanel _transport, _opts;
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1, IsMoveToPointEnabled = true, IsEnabled = false, Focusable = false };
    private readonly Slider _vol = new() { Minimum = 0, Maximum = 1, Width = 110, Focusable = false };
    private readonly Button _play;
    private readonly Button _calendarBtn = new(), _dayChip = new() { Style = (Style)Application.Current.FindResource("AccentButton") };
    private readonly CalendarView _calendar = new();
    private readonly ReleaseHost _releases = new();
    private readonly DockPanel _listPage;
    private DateOnly? _day; // выбранный в календаре выпуск; null — показаны все
    private readonly StackPanel _text = new() { Margin = new Thickness(4, 0, 10, 4) };
    private readonly ScrollViewer _textScroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox _link = new() { IsReadOnly = true };
    private readonly Button _copyLink, _copyNow, _openLink, _copyText;

    public PlayerWindow()
    {
        Title = "AudioMark Плеер";
        Width = Math.Clamp(App.Settings.Width, 900, SystemParameters.VirtualScreenWidth);
        Height = Math.Clamp(App.Settings.Height, 560, SystemParameters.VirtualScreenHeight);
        MinWidth = 900;
        MinHeight = 560;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(390) });
        root.ColumnDefinitions.Add(new ColumnDefinition());

        // ---------- список отрезков ----------
        var left = new Border { BorderThickness = new Thickness(0, 0, 1, 0), Padding = new Thickness(14, 14, 8, 12) };
        left.SetResourceReference(Border.BackgroundProperty, "Panel");
        left.SetResourceReference(Border.BorderBrushProperty, "Border");
        var ld = new DockPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 6, 8) };
        var hl = Ui.Text("ОТРЕЗКИ", 12, false, true);
        hl.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        head.Children.Add(_count.Dock(Dock.Right));
        head.Children.Add(hl);
        ld.Children.Add(head.Dock(Dock.Top));
        _search.ToolTip = "Поиск по названию, лекции и тексту (Ctrl+F)";
        var searchRow = new DockPanel { Margin = new Thickness(0, 0, 6, 10) };
        _calendarBtn.Content = Icons.Make("calendar", 18);
        _calendarBtn.Width = 42;
        _calendarBtn.Padding = new Thickness(0);
        _calendarBtn.Margin = new Thickness(8, 0, 0, 0);
        _calendarBtn.ToolTip = "Календарь выпусков: выбрать отрезки по дню";
        System.Windows.Automation.AutomationProperties.SetName(_calendarBtn, "Календарь выпусков");
        _calendarBtn.Click += (_, _) => ShowCalendar(true);
        searchRow.Children.Add(_calendarBtn.Dock(Dock.Right));
        var searchHost = new Grid();
        searchRow.Children.Add(searchHost);
        var searchHint = Ui.Text("Поиск по названию и тексту", 13, true).Margin(12, 0, 0, 0);
        searchHint.IsHitTestVisible = false;
        searchHost.Children.Add(_search);
        searchHost.Children.Add(searchHint);
        _search.TextChanged += (_, _) => { searchHint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; FillList(); };
        ld.Children.Add(searchRow.Dock(Dock.Top));
        _dayChip.Margin = new Thickness(0, 0, 6, 8);
        _dayChip.Visibility = Visibility.Collapsed;
        _dayChip.ToolTip = "Показать отрезки всех выпусков";
        _dayChip.Click += (_, _) => { _day = null; FillList(); };
        ld.Children.Add(_dayChip.Dock(Dock.Top));

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 6, 0) };
        var foldersBtn = Ui.Button("Папки…", ManageFolders, false, "open");
        foldersBtn.Margin = new Thickness(0);
        bottom.Children.Add(foldersBtn);
        bottom.Children.Add(Ui.Button("Обновить", () => _ = RescanAsync(), false, "loop"));
        var theme = new ComboBox { Width = 132, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Тема оформления" };
        foreach (var (key, title) in App.Themes) theme.Items.Add(new ComboBoxItem { Content = title, Tag = key });
        theme.SelectedIndex = Math.Max(0, Array.FindIndex(App.Themes, t => t.Key == App.Settings.Theme));
        theme.SelectionChanged += (_, _) => { App.ApplyTheme((string)((ComboBoxItem)theme.SelectedItem).Tag); App.Settings.Save(); RebuildText(); };
        bottom.Children.Add(theme);
        ld.Children.Add(bottom.Dock(Dock.Bottom));
        var cloudBtn = Ui.Button("Облако", () => new CloudDialog(this, _cloud).ShowDialog(), false, "cloud");
        cloudBtn.Margin = new Thickness(0, 10, 6, 0);
        cloudBtn.ToolTip = "Отрезки на телефоне и планшете: синхронизация по домашнему Wi‑Fi";
        void CloudState() => ((TextBlock)((StackPanel)cloudBtn.Content).Children[1]).Text =
            _cloud.Running ? "Облако для телефона: включено" : "Облако для телефона: выключено";
        _cloud.Changed += CloudState;
        CloudState();
        var settingsBtn = new Button { Content = Icons.Make("gear", 17), ToolTip = "Настройки", Width = 40, Padding = new Thickness(0), Margin = new Thickness(6, 0, 0, 0) };
        settingsBtn.Click += (_, _) => new SettingsDialog(this).ShowDialog();
        System.Windows.Automation.AutomationProperties.SetName(settingsBtn, "Настройки"); // у кнопки только значок
        var releasesBtn = Ui.Button("Выпуски по ключу", () => new ReleasesDialog(this, _releases).ShowDialog(), false, "link");
        releasesBtn.Margin = new Thickness(0, 8, 6, 0);
        releasesBtn.ToolTip = "Получать отрезки от владельца записей: вставьте его ключ";
        _releases.Changed += () => ((TextBlock)((StackPanel)releasesBtn.Content).Children[1]).Text =
            _releases.Busy && _releases.Status.Length > 0 ? (_releases.Status.Length > 42 ? _releases.Status[..41] + "…" : _releases.Status)
            : _releases.Sources.Any(s => s.Failed) ? "Выпуски: проверьте ключ" : _releases.Sources.Count > 0 ? "Выпуски по ключу: подключены" : "Выпуски по ключу";
        _releases.Received += () => _ = RescanAsync();
        var cloudRow = new DockPanel { Margin = cloudBtn.Margin };
        cloudBtn.Margin = new Thickness(0);
        cloudRow.Children.Add(settingsBtn.Dock(Dock.Right));
        cloudRow.Children.Add(cloudBtn);
        ld.Children.Add(cloudRow.Dock(Dock.Bottom));
        ld.Children.Add(releasesBtn.Dock(Dock.Bottom));
        _unlock = new Button { Margin = new Thickness(0, 0, 6, 8), Visibility = Visibility.Collapsed };
        _unlock.Click += (_, _) => AskPassword(null);
        ld.Children.Add(_unlock.Dock(Dock.Top));
        var updateBtn = Ui.Button("", OfferUpdate, true);
        updateBtn.Margin = new Thickness(0, 0, 6, 8);
        updateBtn.Visibility = Visibility.Collapsed;
        ld.Children.Add(updateBtn.Dock(Dock.Top));
        _update.Changed += () =>
        {
            updateBtn.Visibility = _update.Ready is null ? Visibility.Collapsed : Visibility.Visible;
            updateBtn.Content = $"Доступна версия {_update.Ready?.Version} — установить";
        };
        _hint.Margin = new Thickness(4, 8, 10, 0);
        _hint.Visibility = Visibility.Collapsed;
        ld.Children.Add(_hint.Dock(Dock.Top));
        ld.Children.Add(_list);
        var pages = new Grid();
        pages.Children.Add(ld);
        pages.Children.Add(_calendar);
        _listPage = ld;
        _calendar.Visibility = Visibility.Collapsed;
        _calendar.Closed += () => ShowCalendar(false);
        _calendar.Picked += day => { _day = day; _search.Text = ""; ShowCalendar(false); FillList(); };
        left.Child = pages;
        root.Children.Add(left);
        _list.SelectionChanged += (_, _) => { 
            if (_list.SelectedItem is not ListBoxItem { Tag: TrackItem t } || ReferenceEquals(t, _cur)) return;
            if (t.Locked) Dispatcher.BeginInvoke(() => AskPassword(t)); // окно открывается, когда список закончит выбор
            else _ = LoadTrackAsync(t, true);
        };

        // ---------- правая часть ----------
        var right = new Grid { Margin = new Thickness(22, 16, 22, 18) };
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition());
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new StackPanel { Margin = new Thickness(2, 0, 0, 12) };
        _title.FontFamily = (FontFamily)FindResource("DisplayFont");
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        _title.TextWrapping = TextWrapping.NoWrap;
        header.Children.Add(_title);
        header.Children.Add(_sub.Margin(0, 3, 0, 0));
        right.Children.Add(header);

        // плеер
        var card = _card = new Border();
        card.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
        card.SetResourceReference(Border.BorderThicknessProperty, "CardBorderThickness");
        card.SetResourceReference(Border.BorderBrushProperty, "Border");
        var pg = new Grid();
        pg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pg.ColumnDefinitions.Add(new ColumnDefinition());
        pg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < 4; r++) pg.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var transport = _transport = new StackPanel { Orientation = Orientation.Horizontal };
        Button Skip(string tip, Action a)
        {
            var b = new Button { ToolTip = tip, Focusable = false };
            b.Click += (_, _) => a();
            return b;
        }
        transport.Children.Add(_prev = Skip("Предыдущий отрезок", () => Step(-1)));
        _play = new Button { ToolTip = "Воспроизвести / пауза (Пробел)", Focusable = false, IsEnabled = false };
        _play.Click += (_, _) => TogglePlay();
        transport.Children.Add(_play);
        transport.Children.Add(_next = Skip("Следующий отрезок", () => Step(1)));
        pg.Children.Add(transport);
        _seek.VerticalAlignment = VerticalAlignment.Center;
        _seek.ValueChanged += (_, e) =>
        {
            if (_updating || _cur is null) return;
            _mp.Position = TimeSpan.FromSeconds(e.NewValue);
            UpdateTime(e.NewValue);
        };
        pg.Children.Add(_seek);
        _time.FontFamily = (FontFamily)FindResource("MonoFont");
        pg.Children.Add(_time);
        _timeLeft.FontFamily = _time.FontFamily;
        pg.Children.Add(_timeLeft);

        var opts = _opts = new StackPanel { Orientation = Orientation.Horizontal };
        var volIcon = new ContentControl { Content = Icons.Make("volume", 17), Focusable = false, VerticalAlignment = VerticalAlignment.Center };
        volIcon.SetResourceReference(ForegroundProperty, "TextDim");
        opts.Children.Add(volIcon);
        _vol.Value = App.Settings.Volume;
        _vol.Margin = new Thickness(8, 0, 22, 0);
        _vol.ValueChanged += (_, e) => { _mp.Volume = e.NewValue; App.Settings.Volume = e.NewValue; if (_tts is not null && !_ttsMuted) _tts.Volume = (int)(e.NewValue * 100); if (!_ttsMuted) _neural.Volume = (float)e.NewValue; };
        opts.Children.Add(_vol);
        opts.Children.Add(Ui.Text("Скорость", 12.5, true).Margin(0, 0, 8, 0));
        var speed = new ComboBox { Width = 86 };
        foreach (double v in new[] { 0.75, 1.0, 1.25, 1.5, 2.0 }) speed.Items.Add(new ComboBoxItem { Content = $"×{v:0.##}", Tag = v });
        speed.SelectedIndex = Math.Max(0, Array.IndexOf(new[] { 0.75, 1.0, 1.25, 1.5, 2.0 }, App.Settings.Speed));
        speed.SelectionChanged += (_, _) => { App.Settings.Speed = (double)((ComboBoxItem)speed.SelectedItem).Tag; _mp.SpeedRatio = App.Settings.Speed; };
        opts.Children.Add(speed);
        opts.Children.Add(Ui.Text("Голос", 12.5, true).Margin(22, 0, 8, 0));
        var voice = new ComboBox { Width = 230, ToolTip = "Кто звучит: сама запись (автор) или синтезатор речи Windows, читающий текст отрезка" };
        voice.Items.Add(new ComboBoxItem { Content = "Автор (запись)", Tag = "" });
        foreach (var nv in NeuralVoiceInfo.All)
            voice.Items.Add(new ComboBoxItem { Content = nv.Engine + ": " + nv.Title + (nv.Installed ? "" : $" — скачать, {nv.SizeMb} МБ"), Tag = nv.Key });
        foreach (var v in InstalledVoices()) voice.Items.Add(new ComboBoxItem { Content = "Windows: " + v, Tag = v });
        voice.SelectedIndex = 0;
        for (int i = 1; i < voice.Items.Count; i++) if ((string)((ComboBoxItem)voice.Items[i]).Tag == App.Settings.TtsVoice) voice.SelectedIndex = i;
        if (NeuralVoiceInfo.Find(App.Settings.TtsVoice) is { Installed: false }) voice.SelectedIndex = 0; // голос удалён с диска
        if (voice.SelectedIndex == 0) App.Settings.TtsVoice = "";
        bool voiceBusy = false;
        voice.SelectionChanged += async (_, _) =>
        {
            if (voiceBusy) return;
            StopAll();
            var chosen = (ComboBoxItem)voice.SelectedItem;
            string key = (string)chosen.Tag;
            if (NeuralVoiceInfo.Find(key) is { Installed: false } toGet)
            {
                // голос ещё не скачан: загружаем по этому выбору пользователя, прежний режим пока остаётся
                voiceBusy = true;
                voice.IsEnabled = false;
                try
                {
                    var prog = new Progress<double>(p => ShowInfo($"Загрузка голоса «{toGet.Title}»: {p * 100:0}%"));
                    await Task.Run(() => toGet.DownloadAsync(prog, default));
                    foreach (ComboBoxItem it in voice.Items)
                        if (NeuralVoiceInfo.Find((string)it.Tag) is { Installed: true } got) it.Content = got.Engine + ": " + got.Title;
                }
                catch (Exception ex)
                {
                    SetStatus("Не удалось скачать голос: " + ex.Message);
                    for (int i = 0; i < voice.Items.Count; i++) if ((string)((ComboBoxItem)voice.Items[i]).Tag == App.Settings.TtsVoice) voice.SelectedIndex = i;
                    return;
                }
                finally { voiceBusy = false; voice.IsEnabled = true; }
            }
            App.Settings.TtsVoice = key;
            App.Settings.Save();
            _seek.IsEnabled = _cur is not null && !TtsMode;
            ShowInfo(App.Settings.TtsVoice.Length == 0 ? "Звучит запись — голос автора."
                : NeuralVoiceInfo.Find(App.Settings.TtsVoice) is { } nv2 ? $"Текст читает синтезированный голос «{nv2.Title}» — это не автор; запись при этом не звучит. Лицензия голоса: {nv2.License}."
                : "Текст читает голосовой движок Windows. Это синтезированный голос, не автор; запись при этом не звучит.");
        };
        opts.Children.Add(voice);
        var auto = new CheckBox { Content = "Играть подряд", IsChecked = App.Settings.AutoNext, Margin = new Thickness(22, 0, 0, 0), ToolTip = "После конца отрезка сразу начинать следующий из списка" };
        auto.Checked += (_, _) => App.Settings.AutoNext = true;
        auto.Unchecked += (_, _) => App.Settings.AutoNext = false;
        opts.Children.Add(auto);
        pg.Children.Add(opts);
        card.Child = pg;
        Grid.SetRow(card, 1);
        right.Children.Add(card);

        // текст
        var textCard = new Border { Padding = new Thickness(14, 10, 6, 10), Margin = new Thickness(0, 12, 0, 12) };
        textCard.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
        textCard.SetResourceReference(Border.BorderThicknessProperty, "CardBorderThickness");
        textCard.SetResourceReference(Border.BackgroundProperty, "InputBg");
        textCard.SetResourceReference(Border.BorderBrushProperty, "Border");
        var td = new DockPanel();
        var th = new DockPanel { Margin = new Thickness(4, 0, 10, 8) };
        _copyText = Ui.Button("Скопировать текст", CopyText, false, "copy");
        _copyText.MinHeight = 28;
        _copyText.Padding = new Thickness(10, 2, 10, 2);
        _copyText.IsEnabled = false;
        th.Children.Add(_copyText.Dock(Dock.Right));
        var tl = Ui.Text("ТЕКСТ", 12, false, true);
        tl.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        th.Children.Add(tl);
        td.Children.Add(th.Dock(Dock.Top));
        _textScroll.Content = _text;
        td.Children.Add(_textScroll);
        textCard.Child = td;
        Grid.SetRow(textCard, 2);
        right.Children.Add(textCard);

        // ссылка
        var linkCard = new Border { Padding = new Thickness(16, 12, 16, 12) };
        linkCard.SetResourceReference(Border.CornerRadiusProperty, "CardRadius");
        linkCard.SetResourceReference(Border.BorderThicknessProperty, "CardBorderThickness");
        linkCard.SetResourceReference(Border.BackgroundProperty, "Panel");
        linkCard.SetResourceReference(Border.BorderBrushProperty, "Border");
        var lg = new Grid();
        lg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lg.ColumnDefinitions.Add(new ColumnDefinition());
        lg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var ll = Ui.Text("Ссылка на YouTube", 13, false, true).Margin(0, 0, 12, 0);
        lg.Children.Add(ll);
        lg.Children.Add(_link.At(0, 1));
        var lb = new StackPanel { Orientation = Orientation.Horizontal };
        _copyLink = Ui.Button("Скопировать", () => Copy(_link.Text, "Ссылка на начало отрезка скопирована."), true, "copy");
        _copyLink.ToolTip = "Ссылка открывает ролик с начала этого отрезка";
        _copyNow = Ui.Button("На текущий момент", () => { if (_cur?.LinkAt(TtsMode && _ttsWord >= 0 ? _words[_ttsWord].Time : _mp.Position.TotalSeconds) is { } l) Copy(l, "Скопирована ссылка на текущий момент: " + l); });
        _copyNow.ToolTip = "Ссылка на то место ролика, которое звучит сейчас";
        _openLink = Ui.Button("Открыть", OpenLink, false, "link");
        _openLink.ToolTip = "Открыть ролик в браузере с начала отрезка";
        foreach (var b in new[] { _copyLink, _copyNow, _openLink }) { b.IsEnabled = false; lb.Children.Add(b); }
        lg.Children.Add(lb.At(0, 2));
        linkCard.Child = lg;
        Grid.SetRow(linkCard, 3);
        right.Children.Add(linkCard);

        root.Children.Add(right.At(0, 1));
        Content = root;
        ApplyLook();

        _mp.Volume = App.Settings.Volume;
        _mp.MediaOpened += (_, _) =>
        {
            _duration = _mp.NaturalDuration.HasTimeSpan ? _mp.NaturalDuration.TimeSpan.TotalSeconds : _cur?.DurationSec ?? 0;
            _updating = true;
            _seek.Maximum = Math.Max(0.1, _duration);
            _updating = false;
            _seek.IsEnabled = !TtsMode;
            UpdateTime(_mp.Position.TotalSeconds);
        };
        _mp.MediaEnded += (_, _) =>
        {
            if (App.Settings.AutoNext && Step(1)) return;
            _mp.Pause();
            _mp.Position = TimeSpan.Zero;
            SetPlaying(false);
        };
        _mp.MediaFailed += (_, e) =>
        {
            SetPlaying(false);
            SetStatus("Не удалось открыть звук: " + e.ErrorException?.Message);
        };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();

        PreviewKeyDown += OnKey;
        Closed += (_, _) =>
        {
            _timer.Stop();
            StopTts();
            _tts?.Dispose();
            _neural.Dispose();
            _cloud.Dispose();
            _releases.Stop();
            SileroEngine.Shutdown();
            _mp.Close();
            // расшифрованный звук защищённых отрезков не должен оставаться на диске после закрытия плеера
            try { if (Directory.Exists(PlayerSettings.CacheDir)) Directory.Delete(PlayerSettings.CacheDir, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* файл ещё занят — удалится при следующем закрытии */ }
            if (WindowState == WindowState.Normal) { App.Settings.Width = Width; App.Settings.Height = Height; }
            App.Settings.Save();
            _update.Launch(_relaunch);
        };
        Loaded += (_, _) =>
        {
            _ = RescanAsync();
            if (!App.Settings.Transient) _cloud.Apply(); // служебный запуск не открывает сеть
            if (!App.Settings.Transient) _releases.Start();
            _ = _update.StartAsync();
        };
    }

    // ---------- обновление ----------

    public Task<string> CheckUpdateAsync(IProgress<string> progress) => _update.CheckAsync(progress);

    private void OfferUpdate()
    {
        if (_update.Ready is not { } info) return;
        string notes = info.Notes.Length > 900 ? info.Notes[..900] + "…" : info.Notes;
        int choice = Dialogs.Choose(this, "Доступно обновление", $"Версия {info.Version} скачана (у вас {PlayerUpdate.Current}).\n\n{notes}",
            "Установить сейчас", "При закрытии плеера", "Не сейчас");
        if (choice == 0) { _relaunch = true; Close(); }
        else if (choice != 1) _update.Postpone();
    }

    // ---------- библиотека ----------

    private async Task RescanAsync()
    {
        if (_scanning) { _scanAgain = true; return; }
        _scanning = true;
        _count.Text = "поиск…";
        try
        {
            var folders = App.Settings.Folders.ToList();
            var opened = _opened.ToList();
            do
            {
                _scanAgain = false; // пока шёл поиск, могли ввести пароль или сменить папки
                _all = await Task.Run(() => WithOpened(TrackLibrary.Scan(folders), opened));
                folders = App.Settings.Folders.ToList();
                opened = _opened.ToList();
            } while (_scanAgain);
        }
        catch (Exception ex) { SetStatus("Не удалось прочитать папки: " + ex.Message); }
        finally { _scanning = false; }
        FillList();
        if (_pendingOpen is { } pending) { _pendingOpen = null; ShowFile(pending); }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Добавляет к найденным отрезки, открытые не из папок библиотеки.</summary>
    private static List<TrackItem> WithOpened(List<TrackItem> found, IEnumerable<string> opened)
    {
        foreach (var path in opened)
            if (!found.Any(t => SamePath(t.AudioPath, path)) && TrackLibrary.TryReadPackage(path) is { } item)
            {
                item.Files = [path];
                found.Insert(0, item);
            }
        return found;
    }

    /// <summary>Открывает файл .amtrack, переданный Windows, и выходит на передний план.</summary>
    public void OpenFile(string path)
    {
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (!IsLoaded || _scanning) _pendingOpen = path; // откроется после поиска отрезков
        else ShowFile(path);
    }

    private void ShowFile(string path)
    {
        var item = _all.FirstOrDefault(t => SamePath(t.AudioPath, path));
        if (item is null)
        {
            if (TrackLibrary.TryReadPackage(path) is not { } read) { SetStatus("Не удалось открыть файл: это не отрезок AudioMark или он повреждён."); return; }
            item = read;
            item.Files = [path];
            _opened.Add(path);
            _all.Insert(0, item);
        }
        _search.Text = ""; // отрезок должен быть виден в списке
        if (_day is not null && item.Day != _day) _day = null;
        ShowCalendar(false);
        if (ReferenceEquals(item, _cur)) { if (!_playing) TogglePlay(); return; }
        FillList();
        if (_list.Items.OfType<ListBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, item)) is { } row)
        {
            _list.SelectedItem = row; // выбор в списке запускает воспроизведение
            _list.ScrollIntoView(row);
        }
    }

    private static readonly ControlTemplate PlainItem = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='ListBoxItem'><ContentPresenter/></ControlTemplate>");

    private void ShowCalendar(bool on)
    {
        _calendar.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        _listPage.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) _calendar.Show(_all, _day);
    }

    private void FillList()
    {
        string q = _search.Text.Trim();
        if (_day is not null && !_all.Any(t => t.Day == _day)) _day = null; // отрезки этого выпуска удалили
        var shown = ReleaseCalendar.Sorted(_all.Where(t => (_day is null || t.Day == _day) && TrackLibrary.Matches(t, q)), t => t);
        _dayChip.Visibility = _day is null ? Visibility.Collapsed : Visibility.Visible;
        if (_day is { } day)
        {
            _dayChip.Content = ReleaseDate.DayTitle(day) + "     ✕ показать все";
        }
        bool headers = shown.Select(t => t.Day).Distinct().Skip(1).Any();
        DateOnly? group = null;
        _list.Items.Clear();
        foreach (var t in shown)
        {
            if (headers && t.Day != group)
            {
                group = t.Day;
                // заголовок дня: не выбирается ни мышью, ни стрелками
                _list.Items.Add(new ListBoxItem { Content = Ui.Text(ReleaseDate.DayTitle(t.Day), 12.5, true, true).Margin(4, 8, 0, 2), IsEnabled = false, Focusable = false, IsHitTestVisible = false, Template = PlainItem });
            }
            var sp = new StackPanel();
            var name = Ui.Text(t.Title, 14, false, true);
            name.MaxHeight = 40;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            sp.Children.Add(name);
            if (t.Locked) sp.Children.Add(Ui.Text("Закрыт паролем — нажмите, чтобы ввести", 12, true, false, false).Margin(0, 2, 0, 0));
            if (t.Lecture.Length > 0)
            {
                var lec = Ui.Text(t.Lecture, 12, true, false, false);
                lec.TextTrimming = TextTrimming.CharacterEllipsis;
                sp.Children.Add(lec.Margin(0, 2, 0, 0));
            }
            var meta = Ui.Text((t.Range.Length > 0 ? t.Range + "  ·  " : "") + Clock(t.DurationSec) + (t.YoutubeUrl is null ? "" : "  ·  YouTube"), 11.5, true, false, false);
            meta.FontFamily = (FontFamily)FindResource("MonoFont");
            meta.TextTrimming = TextTrimming.CharacterEllipsis;
            if (!t.Locked) sp.Children.Add(meta.Margin(0, 3, 0, 0));
            var item = new ListBoxItem { Content = sp, Tag = t, ToolTip = t.ZipEntry is null ? t.AudioPath : t.AudioPath + " (пакет)" };
            _list.Items.Add(item);
            if (ReferenceEquals(t, _cur)) item.IsSelected = true;
        }
        _count.Text = q.Length > 0 || _day is not null ? $"{shown.Count} из {_all.Count}" : $"{_all.Count}";
        int locked = _all.Count(t => t.Locked);
        _unlock.Content = $"Ввести пароль (закрыто отрезков: {locked})";
        _unlock.Visibility = locked > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (_all.Count == 0)
        {
            _hint.Text = "Отрезков пока нет. Плеер показывает то, что экспортировано из AudioMark: звуковой файл и текстовый файл с тем же именем (или ZIP-пакет).\n\n" +
                         "Папки, в которых он ищет:\n" + (App.Settings.Folders.Count == 0 ? "(не заданы)" : string.Join("\n", App.Settings.Folders)) +
                         "\n\nДобавить другую папку — кнопка «Папки…».";
            _hint.Visibility = Visibility.Visible;
        }
        else if (shown.Count == 0) { _hint.Text = "По этому запросу ничего не найдено."; _hint.Visibility = Visibility.Visible; }
        else _hint.Visibility = Visibility.Collapsed;
    }

    /// <summary>Спрашивает пароль. После верного список перечитывается, а отрезок, на который нажали, сразу играет.</summary>
    public void AskPassword(TrackItem? track, Window? over = null)
    {
        List<string> files = track is not null ? [track.AudioPath] : _all.Where(t => t.Locked).Select(t => t.AudioPath).ToList();
        var dlg = new PasswordDialog(over ?? this, files, track?.Title);
        dlg.ShowDialog();
        if (dlg.Accepted)
        {
            if (track is not null) _pendingOpen = track.AudioPath;
            _ = RescanAsync();
        }
        else if (track is not null) // выбор возвращается к тому, что играет
            _list.SelectedItem = _list.Items.OfType<ListBoxItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, _cur));
    }

    /// <summary>Забывает пароли: закрытые ими отрезки перестают открываться, расшифрованный звук удаляется с диска.</summary>
    public async void ForgetPasswords()
    {
        PasswordStore.Forget();
        await RescanAsync();
        if (_cur is not null && _all.Any(t => t.Locked && SamePath(t.AudioPath, _cur.AudioPath))) ClearTrack();
        ClearCache();
    }

    private void ClearTrack()
    {
        StopAll();
        _mp.Close();
        _cur = null;
        _duration = 0;
        _title.Text = "Выберите отрезок слева";
        _sub.Text = _link.Text = "";
        RebuildText();
        UpdateTime(0);
        foreach (var b in new[] { _play, _copyLink, _copyNow, _openLink, _copyText }) b.IsEnabled = false;
        _seek.IsEnabled = false;
    }

    private static void ClearCache()
    {
        if (!Directory.Exists(PlayerSettings.CacheDir)) return;
        foreach (var file in Directory.GetFiles(PlayerSettings.CacheDir))
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* этот звук ещё играет — удалится при закрытии */ }
    }

    private void ManageFolders()
    {
        var dlg = new FoldersDialog(this, App.Settings.Folders);
        dlg.ShowDialog();
        if (dlg.Result is null) return;
        App.Settings.Folders = dlg.Result;
        App.Settings.Save();
        _ = RescanAsync();
    }

    // ---------- воспроизведение ----------

    private async Task LoadTrackAsync(TrackItem t, bool autoplay)
    {
        _cur = t;
        StopTts();
        _ttsWord = -1;
        _mp.Stop();
        SetPlaying(false);
        _seek.IsEnabled = false;
        _duration = t.DurationSec;
        _title.Text = t.Title;
        _sub.Text = string.Join("  ·  ", new[] { t.Lecture, t.Range.Length > 0 ? "в оригинале " + t.Range : "", Clock(t.DurationSec) }.Where(s => s.Length > 0));
        _sub.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        RebuildText();
        bool hasLink = t.YoutubeUrl is not null;
        _link.Text = t.YoutubeUrl ?? "Ссылки нет: отрезок сделан из локальной записи без указания ролика";
        _copyLink.IsEnabled = _openLink.IsEnabled = hasLink;
        _copyNow.IsEnabled = hasLink && t.SourceStartSec is not null;
        _copyText.IsEnabled = true;
        _play.IsEnabled = true;
        UpdateTime(0);
        try
        {
            string path = await Task.Run(() => TrackLibrary.ResolveAudio(t, PlayerSettings.CacheDir));
            if (!ReferenceEquals(_cur, t)) return; // пока извлекали, выбрали другой отрезок
            _mp.Open(new Uri(path));
            _mp.SpeedRatio = App.Settings.Speed;
            if (autoplay)
            {
                if (TtsMode) StartTts(0);
                else { _mp.Play(); SetPlaying(true); }
            }
        }
        catch (Exception ex)
        {
            SetStatus("Не удалось открыть звук: " + ex.Message);
        }
    }

    private void ShowInfo(string text)
    {
        _sub.Text = text;
        _sub.SetResourceReference(TextBlock.ForegroundProperty, "Selection");
    }

    // ---------- голосовой движок ----------

    /// <summary>Русские голоса синтезатора речи, установленные в Windows.</summary>
    private static List<string> InstalledVoices()
    {
        try
        {
            using var s = new System.Speech.Synthesis.SpeechSynthesizer();
            return s.GetInstalledVoices().Where(v => v.Enabled && v.VoiceInfo.Culture.TwoLetterISOLanguageName == "ru").Select(v => v.VoiceInfo.Name).Distinct().OrderBy(n => n).ToList();
        }
        catch (Exception) { return new List<string>(); } // синтезатор недоступен — остаётся только запись
    }

    private void StartTts(int fromWord)
    {
        StopTts();
        if (_words.Count == 0) return;
        if (NeuralVoice is { } nvoice)
        {
            // фразы: до конца предложения или до 40 слов — так интонация естественнее, чем по одной реплике
            _ttsFrom = Math.Clamp(fromWord, 0, _words.Count - 1);
            var phrases = new List<NeuralSpeaker.Phrase>();
            var cur = new List<string>();
            int first = _ttsFrom;
            for (int i = _ttsFrom; i < _words.Count; i++)
            {
                string w = _words[i].Run.Text;
                cur.Add(w);
                string t = w.TrimEnd('»', '"', ')', '”');
                if (t.EndsWith('.') || t.EndsWith('?') || t.EndsWith('!') || t.EndsWith('…') || cur.Count >= 40 || i == _words.Count - 1)
                {
                    phrases.Add(new NeuralSpeaker.Phrase(string.Join(' ', cur), first, cur.Select(x => x.Length).ToArray()));
                    cur = new List<string>();
                    first = i + 1;
                }
            }
            _ttsWord = _ttsFrom;
            _neural.Volume = _ttsMuted ? 0f : (float)App.Settings.Volume;
            _neural.Start(nvoice, phrases, (float)App.Settings.Speed);
            SetPlaying(true);
            return;
        }
        try
        {
            if (_tts is null)
            {
                _tts = new System.Speech.Synthesis.SpeechSynthesizer();
                _tts.SetOutputToDefaultAudioDevice();
                _tts.SpeakProgress += (_, e) =>
                {
                    // позиция в читаемой строке → номер слова
                    int lo = 0, hi = _ttsOffsets.Count - 1, k = 0;
                    while (lo <= hi) { int mid = (lo + hi) / 2; if (_ttsOffsets[mid] <= e.CharacterPosition) { k = mid; lo = mid + 1; } else hi = mid - 1; }
                    _ttsWord = _ttsFrom + k;
                };
                _tts.SpeakCompleted += (_, e) =>
                {
                    if (e.Cancelled || !TtsMode) return;
                    SetPlaying(false);
                    _ttsWord = -1;
                    if (App.Settings.AutoNext) Step(1);
                };
            }
            _tts.SelectVoice(App.Settings.TtsVoice);
            _tts.Rate = App.Settings.Speed switch { <= 0.8 => -2, <= 1.05 => 0, <= 1.3 => 2, <= 1.6 => 4, _ => 7 };
            _tts.Volume = _ttsMuted ? 0 : (int)(App.Settings.Volume * 100);
            _ttsFrom = Math.Clamp(fromWord, 0, _words.Count - 1);
            _ttsOffsets = new List<int>();
            var sb = new System.Text.StringBuilder();
            for (int i = _ttsFrom; i < _words.Count; i++)
            {
                _ttsOffsets.Add(sb.Length);
                sb.Append(_words[i].Run.Text).Append(' ');
            }
            _ttsWord = _ttsFrom;
            _tts.SpeakAsync(sb.ToString());
            SetPlaying(true);
        }
        catch (Exception ex)
        {
            SetPlaying(false);
            SetStatus("Голосовой движок недоступен: " + ex.Message);
        }
    }

    private void StopTts()
    {
        _neural.Stop();
        try { if (_tts is not null) { if (_tts.State == System.Speech.Synthesis.SynthesizerState.Paused) _tts.Resume(); _tts.SpeakAsyncCancelAll(); } }
        catch (Exception) { /* движок уже остановлен */ }
    }

    private void StopAll()
    {
        StopTts();
        _mp.Pause();
        SetPlaying(false);
    }

    private int WordAt(double sec)
    {
        int lo = 0, hi = _words.Count - 1, idx = 0;
        while (lo <= hi) { int mid = (lo + hi) / 2; if (_words[mid].Time <= sec + 0.03) { idx = mid; lo = mid + 1; } else hi = mid - 1; }
        return idx;
    }

    private void SetStatus(string text)
    {
        _sub.Text = text;
        _sub.SetResourceReference(TextBlock.ForegroundProperty, "Review");
    }

    private void SetPlaying(bool playing)
    {
        _playing = playing;
        _play.Content = Icons.Make(playing ? "pause" : "play", App.Settings.Look is "round" or "capsule" ? 28 : 24);
    }

    /// <summary>Вид кнопок: стили берутся из Looks/*.xaml, а где что стоит в карточке управления — решается здесь.</summary>
    public void ApplyLook()
    {
        bool classic = App.Settings.Look == "classic", minimal = App.Settings.Look == "minimal";

        void Dress(Button b, string style, double w = double.NaN, double h = double.NaN, Thickness? margin = null)
        {
            b.SetResourceReference(StyleProperty, style);
            // в «Классике» размеры задаются здесь, в остальных видах — в самом стиле
            if (double.IsNaN(w)) { b.ClearValue(WidthProperty); b.ClearValue(HeightProperty); b.ClearValue(MarginProperty); b.ClearValue(Control.PaddingProperty); }
            else { b.Width = w; b.Height = h; b.Margin = margin ?? new Thickness(1, 0, 1, 0); }
        }
        if (classic)
        {
            Dress(_play, "AccentButton", 56, 50, new Thickness(6, 0, 6, 0));
            _play.Padding = new Thickness(0);
            Dress(_prev, "ToolBtn", 40, 40);
            Dress(_next, "ToolBtn", 40, 40);
        }
        else
        {
            Dress(_play, "PlayButton");
            Dress(_prev, "PrevButton");
            Dress(_next, "NextButton");
        }
        double skip = minimal ? 20 : 22;
        _prev.Content = Icons.Make(classic ? "undo" : "prev", classic ? 18 : skip);
        _next.Content = Icons.Make(classic ? "redo" : "next", classic ? 18 : skip);
        SetPlaying(_playing);

        foreach (var (slider, style) in new[] { (_seek, "SeekSlider"), (_vol, "VolumeSlider") })
            if (classic) slider.ClearValue(StyleProperty);
            else slider.SetResourceReference(StyleProperty, style);

        static void Put(UIElement el, int row, int col, int span = 1)
        {
            Grid.SetRow(el, row);
            Grid.SetColumn(el, col);
            Grid.SetColumnSpan(el, span);
        }
        if (classic)
        {
            // одна строка: кнопки, дорожка, время; ниже — настройки звука
            Put(_transport, 0, 0);
            _transport.HorizontalAlignment = HorizontalAlignment.Left;
            _transport.Margin = new Thickness(0);
            Put(_seek, 0, 1);
            _seek.Margin = new Thickness(16, 0, 16, 0);
            Put(_time, 0, 2);
            _time.HorizontalAlignment = HorizontalAlignment.Left;
            _timeLeft.Visibility = Visibility.Collapsed;
            Put(_opts, 1, 0, 3);
            _opts.HorizontalAlignment = HorizontalAlignment.Left;
            _opts.Margin = new Thickness(0, 10, 0, 0);
        }
        else
        {
            // сверху дорожка во всю ширину с временем по краям, под ней кнопки по центру
            Put(_seek, 0, 0, 3);
            _seek.Margin = new Thickness(0);
            Put(_timeLeft, 1, 0, 2);
            _timeLeft.HorizontalAlignment = HorizontalAlignment.Left;
            _timeLeft.Visibility = Visibility.Visible;
            Put(_time, 1, 2);
            _time.HorizontalAlignment = HorizontalAlignment.Right;
            Put(_transport, 2, 0, 3);
            _transport.HorizontalAlignment = HorizontalAlignment.Center;
            _transport.Margin = new Thickness(0, 2, 0, 0);
            Put(_opts, 3, 0, 3);
            _opts.HorizontalAlignment = HorizontalAlignment.Center;
            _opts.Margin = new Thickness(0, 14, 0, 0);
        }

        // карточка управления: в «Минимализме» без подложки
        if (minimal) _card.Background = Brushes.Transparent;
        else _card.SetResourceReference(Border.BackgroundProperty, "PanelAlt");
        _card.Padding = minimal ? new Thickness(4, 6, 4, 6) : classic ? new Thickness(18, 14, 18, 12) : new Thickness(22, 14, 22, 16);
        UpdateTime(_cur is null ? 0 : _mp.Position.TotalSeconds);
    }

    private void TogglePlay()
    {
        if (_cur is null) return;
        if (NeuralMode)
        {
            if (_neural.IsActive && _playing && !_neural.Paused) { _neural.Pause(); SetPlaying(false); }
            else if (_neural.IsActive && _neural.Paused) { _neural.Resume(); SetPlaying(true); }
            else StartTts(Math.Max(0, _ttsWord));
            return;
        }
        if (TtsMode)
        {
            if (_tts is not null && _playing && _tts.State == System.Speech.Synthesis.SynthesizerState.Speaking) { _tts.Pause(); SetPlaying(false); }
            else if (_tts is not null && _tts.State == System.Speech.Synthesis.SynthesizerState.Paused) { _tts.Resume(); SetPlaying(true); }
            else StartTts(Math.Max(0, _ttsWord));
            return;
        }
        if (_playing) { _mp.Pause(); SetPlaying(false); }
        else { _mp.Play(); SetPlaying(true); }
    }

    /// <summary>Переход к соседнему отрезку списка. Возвращает false, если соседа нет.</summary>
    private bool Step(int dir)
    {
        int i = _list.SelectedIndex + dir;
        while (i >= 0 && i < _list.Items.Count && _list.Items[i] is not ListBoxItem { Tag: TrackItem { Locked: false } }) i += dir; // закрытые паролем и заголовки дней пропускаются
        if (_list.Items.Count == 0 || i < 0 || i >= _list.Items.Count) return false;
        _list.SelectedIndex = i;
        (_list.Items[i] as ListBoxItem)?.BringIntoView();
        return true;
    }

    private void SeekTo(double sec, bool play)
    {
        if (_cur is null) return;
        if (TtsMode)
        {
            // движок читает с выбранного слова
            if (play || _playing) StartTts(WordAt(sec)); else _ttsWord = WordAt(sec);
            Tick();
            return;
        }
        _mp.Position = TimeSpan.FromSeconds(Math.Clamp(sec, 0, Math.Max(0, _duration - 0.05)));
        if (play && !_playing) { _mp.Play(); SetPlaying(true); }
        Tick();
    }

    private void Tick()
    {
        if (_cur is null) return;
        if (NeuralMode && _neural.IsActive)
        {
            int nw = _neural.CurrentWord;
            if (nw >= 0) _ttsWord = Math.Min(nw, _words.Count - 1);
            if (_neural.Error is { } err) { _neural.Stop(); SetPlaying(false); SetStatus("Естественный голос недоступен: " + err); }
            else if (_neural.Finished)
            {
                _neural.Stop();
                SetPlaying(false);
                _ttsWord = -1;
                if (App.Settings.AutoNext) { Step(1); return; }
            }
        }
        if (TtsMode)
        {
            // время берётся от читаемого слова: шкала и ссылка «на текущий момент» остаются привязаны к записи
            double tp = _ttsWord >= 0 && _ttsWord < _words.Count ? _words[_ttsWord].Time : 0;
            _updating = true;
            _seek.Value = Math.Min(tp, _seek.Maximum);
            _updating = false;
            UpdateTime(tp);
            SetActiveWord(_ttsWord);
            return;
        }
        double pos = _mp.Position.TotalSeconds;
        if (!Mouse.LeftButton.HasFlag(MouseButtonState.Pressed) || !_seek.IsMouseOver)
        {
            _updating = true;
            _seek.Value = Math.Min(pos, _seek.Maximum);
            _updating = false;
        }
        UpdateTime(pos);
        Highlight(pos);
    }

    private void UpdateTime(double pos)
    {
        _timeLeft.Text = Clock(pos);
        _time.Text = App.Settings.Look == "classic" ? $"{Clock(pos)} / {Clock(_duration)}" : Clock(_duration);
    }

    private static string Clock(double sec)
    {
        long t = (long)Math.Max(0, Math.Floor(sec));
        return t >= 3600 ? $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 60:00}:{t % 60:00}";
    }

    // ---------- текст ----------

    private void RebuildText()
    {
        _text.Children.Clear();
        _words.Clear();
        _shownWords = 0;
        if (_cur is null) return;
        double size = 17;
        if (_cur.HasTimings)
        {
            // Каждое слово — отдельный фрагмент со своим временем: звучащее подсвечивается, щелчок по нему перематывает.
            // Каждое предложение начинается с новой строки, после долгой паузы — с пустым промежутком.
            foreach (var line in Sentences.Lines(_cur.Cues))
            {
                var para = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = size, LineHeight = size * 1.6, Margin = new Thickness(9, line.AfterPause ? 12 : 0, 9, 4) };
                _text.Children.Add(para);
                foreach (var w in line.Words)
                {
                    double t = w.Time;
                    var run = new System.Windows.Documents.Run(w.Text) { Cursor = Cursors.Hand };
                    run.MouseLeftButtonUp += (_, _) => SeekTo(t, true);
                    para.Inlines.Add(run);
                    para.Inlines.Add(new System.Windows.Documents.Run(" "));
                    _words.Add((t, run));
                }
            }
            if (!_cur.HasWordTimings)
                _text.Children.Add(Ui.Text("Слова появляются приблизительно: у этого отрезка известно время фраз, но не отдельных слов. Точное время слов дают расшифровка звука в AudioMark (F10) и автоматические субтитры YouTube; оно теряется у реплик, текст которых правили вручную.", 12, true).Margin(9, 4, 9, 4));
        }
        else
        {
            foreach (var line in Sentences.Split(string.Join(" ", _cur.Lines)))
                _text.Children.Add(new TextBlock { Text = line, TextWrapping = TextWrapping.Wrap, FontSize = size, LineHeight = size * 1.5, Margin = new Thickness(9, 2, 9, 4) });
            if (_cur.Lines.Count == 0) _text.Children.Add(Ui.Text("У этого отрезка нет текста.", 14, true).Margin(9, 4, 9, 4));
            else _text.Children.Add(Ui.Text("Подсветки звучащих слов нет: рядом со звуком не найден файл субтитров. При экспорте из AudioMark отметьте VTT или ZIP-пакет.", 12, true).Margin(9, 12, 9, 4));
        }
        _shownWords = _words.Count;
        _textScroll.ScrollToTop();
    }

    private void Highlight(double pos)
    {
        if (_words.Count == 0) return;
        // последнее слово, которое уже началось (двоичный поиск: слов может быть несколько тысяч)
        int lo = 0, hi = _words.Count - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_words[mid].Time <= pos + 0.03) { idx = mid; lo = mid + 1; } else hi = mid - 1;
        }
        SetActiveWord(idx);
    }

    /// <summary>
    /// Текст «печатается» вслед за голосом: видны только уже прозвучавшие слова. Место под весь текст занято заранее
    /// (будущие слова прозрачны), поэтому строки не прыгают. Пока отрезок не запущен, текст виден целиком.
    /// </summary>
    private void SetActiveWord(int idx)
    {
        int shown = idx <= 0 && !_playing ? _words.Count : Math.Clamp(idx + 1, 0, _words.Count);
        if (shown == _shownWords) return;
        for (int i = Math.Min(shown, _shownWords); i < Math.Max(shown, _shownWords) && i < _words.Count; i++)
        {
            if (i < shown) _words[i].Run.ClearValue(System.Windows.Documents.TextElement.ForegroundProperty);
            else _words[i].Run.Foreground = Brushes.Transparent;
        }
        _shownWords = shown;
        if (_playing && idx >= 0 && idx < _words.Count) _words[idx].Run.BringIntoView();
    }

    private void CopyText()
    {
        if (_cur is null) return;
        string text = _cur.HasTimings ? string.Join(Environment.NewLine, _cur.Cues.Select(c => c.Text)) : string.Join(Environment.NewLine, _cur.Lines);
        Copy(text, "Текст отрезка скопирован.");
    }

    private void Copy(string text, string done)
    {
        try
        {
            Clipboard.SetText(text);
            _sub.Text = done;
            _sub.SetResourceReference(TextBlock.ForegroundProperty, "Selection");
        }
        catch (System.Runtime.InteropServices.ExternalException) { SetStatus("Буфер обмена сейчас занят другой программой."); }
    }

    private void OpenLink()
    {
        if (_cur?.YoutubeUrl is not { } url || !url.StartsWith("https://youtu.be/", StringComparison.Ordinal)) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { SetStatus("Не удалось открыть браузер: " + ex.Message); }
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _calendar.Visibility == Visibility.Visible) { ShowCalendar(false); e.Handled = true; return; }
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) { ShowCalendar(false); _search.Focus(); _search.SelectAll(); e.Handled = true; return; }
        if (Keyboard.FocusedElement is TextBox tb && !tb.IsReadOnly)
        {
            if (e.Key == Key.Escape) { _search.Text = ""; _list.Focus(); e.Handled = true; }
            return;
        }
        switch (e.Key)
        {
            case Key.Space: TogglePlay(); e.Handled = true; break;
            case Key.Left: SeekTo(_mp.Position.TotalSeconds - 5, false); e.Handled = true; break;
            case Key.Right: SeekTo(_mp.Position.TotalSeconds + 5, false); e.Handled = true; break;
        }
    }

    // ---------- служебный снимок окна (AudioMarkPlayer.exe --shot файл.png) ----------

    public async void RunDevShot(string path)
    {
        try
        {
            _mp.Volume = 0; // служебная проверка идёт без звука
            _mp.IsMuted = true;
            _ttsMuted = true;
            string byKey = "";
            if (Environment.GetEnvironmentVariable("AUDIOMARK_KEY") is { Length: > 0 } key && PlayerSettings.TestProfile is not null)
            {
                // получение по ключу: испорченный ключ, верный ключ, повторная проверка
                var dlg = new ReleasesDialog(this, _releases) { Left = 0, Top = 0 };
                dlg.Show();
                async Task<string> Try(string text)
                {
                    dlg.KeyBox.Text = text;
                    dlg.Connect.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                    for (int i = 0; i < 300 && (!dlg.Connect.IsEnabled || _releases.Busy || _scanning); i++) await Task.Delay(50);
                    return dlg.Result.Text;
                }
                byKey = $"испорченный ключ: {await Try(key[..^4])} | верный: {await Try(key)}";
                await _releases.CheckAsync();
                byKey += $" | повторно: {_releases.Sources[0].Status} | закрытых: {_all.Count(t => t.Locked)}\n";
                await Task.Delay(300);
                var body = (FrameworkElement)dlg.Content;
                var shot = new RenderTargetBitmap((int)body.ActualWidth + 44, (int)body.ActualHeight + 34, 96, 96, PixelFormats.Pbgra32);
                var board = new DrawingVisual();
                using (var dc = board.RenderOpen())
                {
                    dc.DrawRectangle(dlg.Background, null, new Rect(0, 0, shot.Width, shot.Height));
                    dc.DrawRectangle(new VisualBrush(body) { Stretch = Stretch.None }, null, new Rect(22, 16, body.ActualWidth, body.ActualHeight));
                }
                shot.Render(board);
                var png = new PngBitmapEncoder();
                png.Frames.Add(BitmapFrame.Create(shot));
                using (var fs = File.Create(Path.ChangeExtension(path, ".key.png"))) png.Save(fs);
                dlg.Close();
            }
            for (int i = 0; i < 100 && (_scanning || _all.Count == 0); i++) await Task.Delay(100);
            if (_list.SelectedItem is null) _list.SelectedItem = _list.Items.OfType<ListBoxItem>().LastOrDefault(i => i.Tag is TrackItem { Locked: false });
            await Task.Delay(3500);
            void Shot(string file)
            {
            var root = (FrameworkElement)Content;
            root.UpdateLayout();
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Background, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
                dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(0, 0, root.ActualWidth, root.ActualHeight));
            }
            var rtb = new RenderTargetBitmap((int)root.ActualWidth, (int)root.ActualHeight, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using (var fs = File.Create(file)) enc.Save(fs);
            }
            Shot(path);
            // календарь: открыть, выбрать последний выпуск, перейти к следующему отрезку, вернуть все
            ShowCalendar(true);
            await Task.Delay(300);
            Shot(Path.ChangeExtension(path, ".calendar.png"));
            var days = ReleaseCalendar.Days(_all);
            var last = days.Keys.Max();
            _calendar.Pick(last);
            await Task.Delay(300);
            Shot(Path.ChangeExtension(path, ".day.png"));
            int inDay = _list.Items.OfType<ListBoxItem>().Count(i => i.Tag is TrackItem t && t.Day == last), rows = _list.Items.Count;
            string count = _count.Text;
            _day = null;
            FillList();
            int titles = _list.Items.OfType<ListBoxItem>().Count(i => i.Tag is null);
            string calendar = $"выпусков {days.Count}; {last}: отрезков {days[last]}, в списке {inDay} из строк {rows}, счётчик «{count}»; без отбора строк {_list.Items.Count}, заголовков {titles}";
            File.WriteAllText(path + ".txt", $"{byKey}{calendar}\nголос: {(NeuralMode ? "естественный " + NeuralVoice!.Title : TtsMode ? "движок Windows " + App.Settings.TtsVoice : "автор (запись)")}; голосов движка найдено: {InstalledVoices().Count}; отрезков: {_all.Count}; выбран: {_cur?.Title}; играет: {_playing}; позиция: {_mp.Position.TotalSeconds:0.0} с; длительность: {_duration:0.0} с; подсвечено слово №{(_shownWords - 1) + 1} «{((_shownWords - 1) >= 0 ? _words[(_shownWords - 1)].Run.Text.Trim() : "")}» из {_words.Count}; точное время слов: {_cur?.HasWordTimings}; ссылка: {_link.Text}");
        }
        catch (Exception ex) { File.WriteAllText(path + ".txt", "FAIL: " + ex); }
        Close();
    }

    /// <summary>Список папок библиотеки.</summary>
    private sealed class FoldersDialog : ThemedWindow
    {
        public List<string>? Result { get; private set; }
        private readonly List<string> _folders;
        private readonly StackPanel _rows = new();

        public FoldersDialog(Window owner, IEnumerable<string> folders)
        {
            _folders = folders.ToList();
            SetupDialog(owner, "Папки с отрезками", 640);
            var body = new StackPanel();
            body.Children.Add(Ui.Text("Плеер ищет отрезки в этих папках и во всех вложенных. Звук и текст одного отрезка могут лежать в разных папках — главное, чтобы у них было одинаковое имя.", 13, true).Margin(0, 0, 0, 10));
            body.Children.Add(_rows);
            var add = Ui.Button("Добавить папку…", () =>
            {
                var d = new Microsoft.Win32.OpenFolderDialog { Title = "Папка с отрезками" };
                if (d.ShowDialog(this) == true && !_folders.Contains(d.FolderName, StringComparer.OrdinalIgnoreCase)) { _folders.Add(d.FolderName); Fill(); }
            }, false, "open");
            add.Margin = new Thickness(0, 8, 0, 0);
            add.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.Add(add);
            SetBody(body, Ui.Button("Готово", () => { Result = _folders; Close(); }, true), Ui.Button("Отмена", Close));
            Fill();
        }

        private void Fill()
        {
            _rows.Children.Clear();
            foreach (var f in _folders.ToList())
            {
                var g = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                g.ColumnDefinitions.Add(new ColumnDefinition());
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var t = Ui.Text(f + (Directory.Exists(f) ? "" : "   (папки пока нет)"), 13, !Directory.Exists(f), false, false);
                t.TextTrimming = TextTrimming.CharacterEllipsis;
                g.Children.Add(t);
                g.Children.Add(Ui.Button("Убрать", () => { _folders.Remove(f); Fill(); }).At(0, 1));
                _rows.Children.Add(g);
            }
            if (_folders.Count == 0) _rows.Children.Add(Ui.Text("Папок нет.", 13, true));
        }
    }
}
