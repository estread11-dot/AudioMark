using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Необязательная обработка звука с предварительным прослушиванием.</summary>
public sealed class EffectsDialog : ThemedWindow
{
    private readonly EffectSettings _fx;
    public EffectSettings? Result { get; private set; }

    public EffectsDialog(Window owner, EffectSettings current, Func<EffectSettings?, Task> preview, Action stopPreview)
    {
        _fx = current.Clone();
        SetupDialog(owner, "Обработка звука", 600);
        var body = new StackPanel();
        body.Children.Add(Ui.Text("Все эффекты необязательны и по умолчанию выключены. Они не изменяют исходник и монтаж: обработка применяется только при экспорте и предпрослушивании, её можно отключить в любой момент.", 12.5, true));

        (CheckBox, Slider) Line(string title, bool on, Action<bool> setOn, double min, double max, double value, Action<double> setValue, Func<double, string> fmt, double tick = 0.5)
        {
            var g = new Grid { Margin = new Thickness(0, 5, 0, 5) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
            var cb = new CheckBox { Content = title, IsChecked = on };
            var sl = new Slider { Minimum = min, Maximum = max, Value = value, IsEnabled = on, TickFrequency = tick, IsSnapToTickEnabled = true, LargeChange = tick * 2, SmallChange = tick };
            var lbl = Ui.Text(fmt(value), 13);
            lbl.HorizontalAlignment = HorizontalAlignment.Right;
            cb.Checked += (_, _) => { setOn(true); sl.IsEnabled = true; };
            cb.Unchecked += (_, _) => { setOn(false); sl.IsEnabled = false; };
            sl.ValueChanged += (_, e) => { setValue(e.NewValue); lbl.Text = fmt(e.NewValue); };
            g.Children.Add(cb);
            g.Children.Add(sl.At(0, 1));
            g.Children.Add(lbl.At(0, 2));
            body.Children.Add(g);
            return (cb, sl);
        }

        body.Children.Add(Ui.Header("Громкость"));
        Line("Регулировка громкости", _fx.GainEnabled, v => _fx.GainEnabled = v, -20, 20, _fx.GainDb, v => _fx.GainDb = v, v => $"{v:+0.0;-0.0;0} дБ");
        var norm = new ComboBox();
        norm.Items.Add("Выключена");
        norm.Items.Add("По пику (до −1 дБ, без изменения динамики)");
        norm.Items.Add("По громкости (EBU R128, −16 LUFS)");
        norm.SelectedIndex = (int)_fx.Normalize;
        norm.SelectionChanged += (_, _) => _fx.Normalize = (NormalizeMode)norm.SelectedIndex;
        body.Children.Add(Ui.Row("Нормализация", norm, 230));

        body.Children.Add(Ui.Header("Начало и конец каждого файла"));
        Line("Плавное нарастание", _fx.FadeInEnabled, v => _fx.FadeInEnabled = v, 0.1, 10, _fx.FadeInSec, v => _fx.FadeInSec = v, v => $"{v:0.0} с", 0.1);
        Line("Плавное затухание", _fx.FadeOutEnabled, v => _fx.FadeOutEnabled = v, 0.1, 10, _fx.FadeOutSec, v => _fx.FadeOutSec = v, v => $"{v:0.0} с", 0.1);

        body.Children.Add(Ui.Header("Чистка речи"));
        Line("Мягкое шумоподавление", _fx.DenoiseEnabled, v => _fx.DenoiseEnabled = v, 2, 18, _fx.DenoiseDb, v => _fx.DenoiseDb = v, v => $"{v:0} дБ", 1);
        var (eqCb, _) = Line("Эквалайзер: срез низких частот", _fx.EqEnabled, v => _fx.EqEnabled = v, 0, 160, _fx.EqLowCutHz, v => _fx.EqLowCutHz = (int)v, v => v < 1 ? "выкл." : $"{v:0} Гц", 10);
        var g2 = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        g2.ColumnDefinitions.Add(new ColumnDefinition());
        g2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(86) });
        Slider Eq(string title, double value, Action<double> set, int row)
        {
            g2.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
            var sl = new Slider { Minimum = -8, Maximum = 8, Value = value, TickFrequency = 0.5, IsSnapToTickEnabled = true, IsEnabled = _fx.EqEnabled };
            var lbl = Ui.Text($"{value:+0.0;-0.0;0} дБ", 13);
            lbl.HorizontalAlignment = HorizontalAlignment.Right;
            sl.ValueChanged += (_, e) => { set(e.NewValue); lbl.Text = $"{e.NewValue:+0.0;-0.0;0} дБ"; };
            g2.Children.Add(Ui.Text(title, 13, true).Margin(27, 0, 0, 0).At(row, 0));
            g2.Children.Add(sl.At(row, 1));
            g2.Children.Add(lbl.At(row, 2));
            return sl;
        }
        var s1 = Eq("«Гул» 250 Гц", _fx.EqMudDb, v => _fx.EqMudDb = v, 0);
        var s2 = Eq("Разборчивость 3,2 кГц", _fx.EqPresenceDb, v => _fx.EqPresenceDb = v, 1);
        eqCb.Checked += (_, _) => s1.IsEnabled = s2.IsEnabled = true;
        eqCb.Unchecked += (_, _) => s1.IsEnabled = s2.IsEnabled = false;
        body.Children.Add(g2);

        body.Children.Add(Ui.Header("Предварительное прослушивание (20 секунд от курсора или выделение)"));
        var pv = new StackPanel { Orientation = Orientation.Horizontal };
        var status = Ui.Text("", 12.5, true).Margin(12, 0, 0, 0);
        async void Run(EffectSettings? fx, string label)
        {
            status.Text = fx is null ? "" : "Подготовка…";
            try { await preview(fx); status.Text = label; }
            catch (Exception ex) { status.Text = "Ошибка: " + ex.Message; }
        }
        var b1 = Ui.Button("С обработкой", () => Run(_fx.Clone(), "Звучит: с обработкой"), false, "play");
        b1.Margin = new Thickness(0);
        pv.Children.Add(b1);
        pv.Children.Add(Ui.Button("Оригинал", () => Run(null, "Звучит: оригинал"), false, "play"));
        pv.Children.Add(Ui.Button("Стоп", () => { stopPreview(); status.Text = ""; }, false, "stop"));
        pv.Children.Add(status);
        body.Children.Add(pv);

        var ok = Ui.Button("Применить при экспорте", () => { Result = _fx; Close(); }, true);
        SetBody(body, Ui.Button("Выключить всё", () => { Result = new EffectSettings(); Close(); }), ok, Ui.Button("Отмена", Close));
        Closed += (_, _) => stopPreview();
    }
}

/// <summary>Ручная правка реплики: текст, время, пометка «требует проверки».</summary>
public sealed class CueDialog : ThemedWindow
{
    public bool Delete { get; private set; }
    public (long Start, long End, string Text, bool Review)? Result { get; private set; }

    public CueDialog(Window owner, Document doc, Cue cue, Action<long, long> playRange)
    {
        SetupDialog(owner, "Реплика субтитров", 620);
        int R = doc.SampleRate;
        var body = new StackPanel();
        if (cue.NeedsReview)
        {
            var warn = Ui.Text("Монтажная граница прошла внутри этой реплики. Программа не угадывает, какие слова остались: прослушайте участок и исправьте текст и время вручную.", 13);
            warn.SetResourceReference(TextBlock.ForegroundProperty, "Review");
            body.Children.Add(warn.Margin(0, 0, 0, 10));
        }
        var text = new TextBox { Text = cue.Text, AcceptsReturn = false, TextWrapping = TextWrapping.Wrap, MinHeight = 96, VerticalContentAlignment = VerticalAlignment.Top, FontSize = 15 };
        body.Children.Add(text);
        var start = new TextBox { Text = TimeFmt.HmsMs(doc.ToSec(cue.Start)), Width = 130, FontFamily = (FontFamily)FindResource("MonoFont") };
        var end = new TextBox { Text = TimeFmt.HmsMs(doc.ToSec(cue.End)), Width = 130, FontFamily = (FontFamily)FindResource("MonoFont") };
        var times = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        times.Children.Add(Ui.Text("Начало", 13, true).Margin(0, 0, 8, 0));
        times.Children.Add(start);
        times.Children.Add(Ui.Text("Конец", 13, true).Margin(18, 0, 8, 0));
        times.Children.Add(end);
        times.Children.Add(Ui.Button("Прослушать", () =>
        {
            if (TryTimes(out long a, out long b)) playRange(a, b);
        }, false, "play").Margin(18, 0, 0, 0));
        body.Children.Add(times);
        var src = EditEngine.SourceRanges(doc.State, cue.Start, cue.End);
        body.Children.Add(Ui.Text("Время в оригинальной лекции: " + string.Join("; ", src.Select(r => $"{TimeFmt.HmsMs(doc.ToSec(r.Start))}–{TimeFmt.HmsMs(doc.ToSec(r.End))}")), 12, true).Margin(0, 8, 0, 0));
        var review = new CheckBox { Content = "Требует ручной проверки", IsChecked = cue.NeedsReview, Margin = new Thickness(0, 10, 0, 0) };
        body.Children.Add(review);
        text.TextChanged += (_, _) => review.IsChecked = false;

        bool TryTimes(out long a, out long b)
        {
            a = b = 0;
            if (!TimeFmt.TryParse(start.Text, out double s) || !TimeFmt.TryParse(end.Text, out double e) || e <= s)
            {
                Dialogs.Info(this, Title, "Проверьте время: формат ЧЧ:ММ:СС.мс, конец должен быть позже начала.");
                return false;
            }
            a = Math.Clamp(doc.ToFrames(s), 0, doc.State.Length);
            b = Math.Clamp(doc.ToFrames(e), 0, doc.State.Length);
            return b > a;
        }

        var ok = Ui.Button("Сохранить", () =>
        {
            if (!TryTimes(out long a, out long b)) return;
            if (text.Text.Trim().Length == 0) { Dialogs.Info(this, Title, "Текст пуст. Чтобы убрать реплику, нажмите «Удалить реплику»."); return; }
            Result = (a, b, text.Text.Trim(), review.IsChecked == true);
            Close();
        }, true);
        ok.IsDefault = true;
        SetBody(body, Ui.Button("Удалить реплику", () => { Delete = true; Close(); }), ok, Ui.Button("Отмена", Close));
        Loaded += (_, _) => { text.Focus(); text.CaretIndex = text.Text.Length; };
    }
}

/// <summary>Импорт по ссылке (yt-dlp). Единственная функция приложения, использующая сеть.</summary>
public sealed class YoutubeDialog : ThemedWindow
{
    private readonly TextBox _url = new();
    private readonly TextBox _dir;
    private readonly ComboBox _formats = new() { IsEnabled = false };
    private readonly TextBlock _info = Ui.Text("Вставьте ссылку и нажмите «Получить сведения».", 13, true);
    private readonly TextBlock _subs = Ui.Text("", 13);
    private readonly TextBlock _status = Ui.Text("", 12.5, true);
    private readonly ProgressBar _bar = new() { Minimum = 0, Maximum = 1, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 8, 0, 0) };
    private readonly CheckBox _allowed = new()
    {
        Content = new TextBlock { Text = "Подтверждаю: этот материал разрешено скачивать (собственная запись, открытая лицензия, согласие автора или доступ по моей подписке)", TextWrapping = TextWrapping.Wrap, MaxWidth = 590 }
    };
    private readonly CheckBox _withSubs = new() { Content = "Скачать также субтитры YouTube" };
    private readonly Button _fetch, _download;
    private CancellationTokenSource? _cts;
    private YtInfo? _yt;

    public YtResult? Result { get; private set; }

    public YoutubeDialog(Window owner)
    {
        SetupDialog(owner, "Импорт по ссылке", 680);
        var body = new StackPanel();
        body.Children.Add(Ui.Text("Программа получает звуковую дорожку; звук сохраняется как есть, без перекодирования. Текст отмеченных отрезков распознаётся в самой программе, субтитры YouTube — по желанию.", 12.5, true).Margin(0, 0, 0, 10));
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(_url);
        _fetch = Ui.Button("Получить сведения", Fetch);
        g.Children.Add(_fetch.At(0, 1));
        body.Children.Add(Ui.Row("Ссылка", g, 110));
        body.Children.Add(_info.Margin(110, 8, 0, 8));
        body.Children.Add(Ui.Row("Качество звука", _formats, 110));
        body.Children.Add(_subs.Margin(110, 8, 0, 4));
        _withSubs.IsChecked = App.Settings.YoutubeSubtitles;
        _withSubs.ToolTip = "Обычно не нужно: текст отмеченного отрезка программа распознаёт сама (точнее и со временем каждого слова)";
        body.Children.Add(_withSubs.Margin(110, 0, 0, 8));
        var (fp, fb) = Ui.FolderPicker(App.Settings.YoutubeDir ?? Path.Combine(AppSettings.DefaultDocs, "Импорт"), this);
        _dir = fb;
        body.Children.Add(Ui.Row("Сохранить в", fp, 110));

        // Вход в YouTube — для роликов, доступных только вошедшим (например, спонсорам канала)
        var auth = new ComboBox();
        (string Key, string Title)[] modes =
        [
            ("", "Без входа (обычные открытые ролики)"),
            ("google", "Аккаунт Google — вход в окне программы")
        ];
        foreach (var (k, t) in modes) auth.Items.Add(new ComboBoxItem { Content = t, Tag = k });
        auth.SelectedIndex = Math.Max(0, Array.FindIndex(modes, m => m.Key == App.Settings.YoutubeAuth));
        body.Children.Add(Ui.Row("Вход в YouTube", auth, 110));
        var loginBtn = Ui.Button("Войти в аккаунт…", () => { }, false, "link");
        loginBtn.Margin = new Thickness(110, 4, 0, 2);
        loginBtn.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(loginBtn);
        var authNote = Ui.Text("", 12, true).Margin(110, 2, 0, 0);
        body.Children.Add(authNote);
        void ApplyAuth()
        {
            string key = (string)((ComboBoxItem)auth.SelectedItem).Tag;
            App.Settings.YoutubeAuth = key;
            App.Settings.ApplyYoutubeAuth(true);
            loginBtn.Visibility = key == "google" ? Visibility.Visible : Visibility.Collapsed;
            loginBtn.Content = YoutubeAuthStore.HasLogin ? "Сменить аккаунт или выйти…" : "Войти в аккаунт…";
            authNote.Text = key switch
            {
                "google" => YoutubeAuthStore.HasLogin
                    ? $"Вход сохранён {YoutubeAuthStore.SavedAt:dd.MM.yyyy HH:mm} и хранится на этом компьютере в зашифрованном виде. Если YouTube перестанет пускать — войдите заново."
                    : "Нажмите «Войти в аккаунт…»: откроется страница Google, где вы входите сами. Пароль программа не видит.",
                _ => "Для роликов «только для спонсоров» выберите «Аккаунт Google — вход в окне программы»."
            };
        }
        loginBtn.Click += (_, _) =>
        {
            new YoutubeLoginWindow(this).ShowDialog();
            ApplyAuth();
        };
        Closed += (_, _) => YoutubeAuthStore.CleanupTemp();
        auth.SelectionChanged += (_, _) => ApplyAuth();
        ApplyAuth();

        body.Children.Add(_allowed.Margin(0, 12, 0, 0));
        body.Children.Add(_bar);
        body.Children.Add(_status.Margin(0, 6, 0, 0));
        _download = Ui.Button("Загрузить и открыть", Download, true);
        _download.IsEnabled = false;
        _allowed.Checked += (_, _) => UpdateButtons();
        _allowed.Unchecked += (_, _) => UpdateButtons();
        SetBody(body, _download, Ui.Button("Закрыть", Close));
        Closed += (_, _) => _cts?.Cancel();
        Loaded += (_, _) =>
        {
            if (!YtDlp.IsAvailable)
                _info.Text = "Не найден yt-dlp.exe. Положите его в папку tools рядом с AudioMark.exe или установите так, чтобы он был доступен в PATH. Остальные функции работают без него.";
            _url.Focus();
        };
    }

    private void UpdateButtons() => _download.IsEnabled = _yt is not null && _formats.SelectedItem is not null && _allowed.IsChecked == true && _cts is null;

    private async void Fetch()
    {
        var url = _url.Text.Trim();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            _info.Text = "Это не похоже на ссылку. Пример: https://www.youtube.com/watch?v=…";
            return;
        }
        _cts = new CancellationTokenSource();
        _fetch.IsEnabled = false;
        _yt = null;
        _formats.Items.Clear();
        _formats.IsEnabled = false;
        _subs.Text = "";
        _info.Text = "Получение сведений…";
        UpdateButtons();
        try
        {
            var info = await Task.Run(() => YtDlp.FetchInfoAsync(url, _cts.Token));
            if (info.AudioFormats.Count == 0) throw new InvalidOperationException("По ссылке не найдено отдельных звуковых дорожек.");
            _yt = info;
            _info.Text = $"{info.Title}\n{info.Uploader} · {TimeFmt.Hms(info.Duration)}";
            foreach (var f in info.AudioFormats)
                _formats.Items.Add(new ComboBoxItem { Content = (_formats.Items.Count == 0 ? "Лучшее · " : "") + f, Tag = f });
            _formats.SelectedIndex = 0;
            _formats.IsEnabled = true;
            _subs.Text = info.SubtitleSummary;
            _subs.SetResourceReference(TextBlock.ForegroundProperty, info.BestSubtitleKind == SubtitleKind.Author ? "Selection" : "MarkerBrush");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _info.Text = "Не удалось получить сведения.\n" + ex.Message; }
        finally
        {
            _cts = null;
            _fetch.IsEnabled = true;
            UpdateButtons();
        }
    }

    private async void Download()
    {
        if (_yt is null || (_formats.SelectedItem as ComboBoxItem)?.Tag is not YtFormat fmt) return;
        var dir = _dir.Text.Trim();
        if (dir.Length == 0) return;
        _cts = new CancellationTokenSource();
        _fetch.IsEnabled = false;
        UpdateButtons();
        _bar.Visibility = Visibility.Visible;
        _bar.Value = 0;
        var progress = new Progress<OpProgress>(p =>
        {
            _bar.Value = p.Fraction;
            _status.Text = $"{p.Message} — {p.Fraction * 100:0}%";
        });
        try
        {
            App.Settings.YoutubeDir = dir;
            bool withSubs = _withSubs.IsChecked == true;
            App.Settings.YoutubeSubtitles = withSubs;
            var yt = _yt;
            Result = await Task.Run(() => YtDlp.DownloadAsync(yt, fmt, dir, progress, _cts.Token, withSubs));
            Close();
        }
        catch (OperationCanceledException) { _status.Text = "Загрузка отменена."; }
        catch (Exception ex) { _status.Text = "Ошибка: " + ex.Message; }
        finally
        {
            _cts = null;
            _fetch.IsEnabled = true;
            _bar.Visibility = Visibility.Collapsed;
            UpdateButtons();
        }
    }
}

public sealed class AboutDialog : ThemedWindow
{
    public AboutDialog(Window owner)
    {
        SetupDialog(owner, "О программе", 560);
        var body = new StackPanel();
        var head = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 14) };
        try
        {
            var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri("pack://application:,,,/AudioMark.ico"),
                System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            var frame = dec.Frames.OrderByDescending(f => f.PixelWidth).First();
            head.Children.Add(new Image { Source = frame, Width = 84, Height = 84, Margin = new Thickness(0, 0, 18, 0) });
        }
        catch { /* без картинки */ }
        var ht = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = Ui.Text("AudioMark", 30, false, true);
        name.FontFamily = (FontFamily)FindResource("DisplayFont");
        ht.Children.Add(name);
        ht.Children.Add(Ui.Text($"Версия {App.Version} · сборка {App.BuildNumber}", 13.5, true));
        head.Children.Add(ht);
        body.Children.Add(head);
        body.Children.Add(Ui.Text("Аудиоредактор для ручного монтажа длинных лекций по звуковой волне и синхронизированным субтитрам: нарезка на смысловые треки, сохранение фрагментов вместе с текстом и таймкодами оригинала.", 13.5));

        void Line(string k, string v) => body.Children.Add(Ui.Row(k, Ui.Text(v, 13.5), 170));
        body.Children.Add(Ui.Header("Сборка"));
        Line("Дата сборки", App.BuildDate);
        Line("Цифровая подпись", "отсутствует (сборка не подписана)");
        body.Children.Add(Ui.Header("Разработка"));
        Line("ИИ-модель", "Claude Fable 5.2 (идентификатор claude-fable-5-2), Anthropic — в среде Claude Code");
        Line("Режим рассуждения", "достоверно неизвестен: среда разработки не сообщила модели этот параметр");
        body.Children.Add(Ui.Header("Технологии"));
        Line("Платформа", $"C#, WPF, .NET {Environment.Version} (самодостаточная сборка для Windows x64)");
        Line("Мультимедиа", "FFmpeg и ffprobe (декодирование, кодирование AAC/MP3/FLAC/WAV, эффекты)");
        Line("Воспроизведение", "NAudio (WinMM)");
        Line("Импорт по ссылке", "yt-dlp (внешний инструмент, используется только по запросу); вход в аккаунт — Microsoft Edge WebView2");
        Line("Распознавание речи", "sherpa-onnx с моделями NVIDIA Parakeet v3 и GigaAM v4 (локально, на видеокарте NVIDIA)");
        Line("Разметка вопросов", "локальные модели через Ollama или LM Studio");
        Line("Отрисовка", "WPF/Direct3D с аппаратным ускорением; волна — из кеша пиков с уровнями детализации");
        Line("Обновления", App.IsInstalled ? (App.Settings.AutoUpdate ? "автоматически с GitHub (выключается в меню «Справка»)" : "автоматическая проверка выключена") : "эта копия запущена из папки сборки и не обновляется");
        body.Children.Add(Ui.Text("Лицензии зависимостей находятся в папке licenses рядом с программой. Записи и субтитры программа никуда не отправляет. В сеть она обращается только за обновлениями (страница релизов на GitHub; о вас ничего не передаётся, проверку можно выключить) и по вашей команде — при импорте по ссылке. Без интернета всё остальное работает как обычно.", 12, true).Margin(0, 14, 0, 0));
        SetBody(body, Ui.Button("Закрыть", Close, true));
    }
}

/// <summary>Общее смещение субтитров.</summary>
public sealed class OffsetDialog : ThemedWindow
{
    public double? Seconds { get; private set; }

    public OffsetDialog(Window owner)
    {
        SetupDialog(owner, "Смещение субтитров", 480);
        var body = new StackPanel();
        body.Children.Add(Ui.Text("Сдвигает все реплики относительно звука. Положительное значение — текст появляется позже, отрицательное — раньше. Операцию можно отменить (Ctrl+Z).", 13, true).Margin(0, 0, 0, 10));
        var box = new TextBox { Text = "0,0", Width = 120, HorizontalAlignment = HorizontalAlignment.Left };
        body.Children.Add(Ui.Row("Смещение, секунд", box, 170));
        var ok = Ui.Button("Сдвинуть", () =>
        {
            if (double.TryParse(box.Text.Trim().Replace(',', '.').Replace("+", "").Replace('−', '-'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && Math.Abs(v) < 36000)
            {
                Seconds = v;
                Close();
            }
            else Dialogs.Info(this, Title, "Введите число секунд, например 1,5 или −0,3.");
        }, true);
        ok.IsDefault = true;
        SetBody(body, ok, Ui.Button("Отмена", Close));
        Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
    }
}
