using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Связь окна фрагмента с главным окном: прослушивание и сохранение правок текста.</summary>
public sealed class PreviewHost
{
    public required Action<long, long> Play { get; init; }
    public required Action Stop { get; init; }
    /// <summary>Текущая позиция воспроизведения на монтажной шкале или −1.</summary>
    public required Func<long> Position { get; init; }
    public required Func<IReadOnlyDictionary<int, string>, bool> ApplyText { get; init; }
    /// <summary>Распознать речь на участке и положить текст в проект. Возвращает число фраз. null — распознавание недоступно.</summary>
    public Func<long, long, IProgress<OpProgress>, CancellationToken, Task<int>>? Recognize { get; init; }
    /// <summary>Распознавать самому, если у отрезка нет текста со временем слов. Для готового файла — нет: текст в нём мог быть исправлен вручную.</summary>
    public bool AutoRecognize { get; init; } = true;
    /// <summary>Чего не хватает для распознавания (пустая строка — всё на месте).</summary>
    public Func<string>? RecognizeMissing { get; init; }
    /// <summary>Открыть окно скачивания компонентов распознавания (аргумент — окно-владелец).</summary>
    public Action<Window>? SetupSpeech { get; init; }
}

/// <summary>
/// Окно отрезка: одна дорожка с метками начала и конца и курсором, под ней прокрутка и кнопки, ниже — текст с правкой на
/// месте. Дорожка показывает всю запись, если она есть, поэтому метки можно и раздвигать, и сдвигать.
/// </summary>
public sealed class SegmentEditor
{
    /// <param name="Before">Слова реплики до начала отрезка: они видны в проекте, но в отрезок не входят.</param>
    /// <param name="After">Слова реплики после конца отрезка.</param>
    private sealed record RowItem(Cue Cue, string Shown, string Before, string After, TextBox Box, Border Frame);

    private readonly List<RowItem> _rows = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly Document _doc;
    private readonly PreviewHost _host;
    private readonly ScrollBar _bar = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _time = Ui.Text("", 16), _head = Ui.Text("", 12.5, true);
    private readonly Button _pause;
    private readonly StackPanel _list = new();
    private Cue? _focused, _current;
    private bool _scrolling, _wasPlaying;

    /// <summary>Начало и конец отрезка на шкале записи.</summary>
    public long A { get; private set; }
    public long B { get; private set; }
    public event Action? RangeChanged;
    /// <summary>Дорожка с прокруткой и кнопками.</summary>
    public FrameworkElement TrackPanel { get; }
    /// <summary>Текст отрезка.</summary>
    public FrameworkElement TextPanel { get; }
    internal TimelineView Track { get; } = new() { Compact = true };
    internal Button PauseButton => _pause;

    public SegmentEditor(Document doc, long a0, long b0, PreviewHost host, FrameworkElement? note = null)
    {
        _doc = doc;
        _host = host;
        A = a0;
        B = b0;
        var mono = (FontFamily)Application.Current.FindResource("MonoFont");

        // ---------- дорожка ----------
        Track.Height = 210;
        Track.Doc = doc;
        Track.AutoHeight = App.Settings.AutoWaveHeight;
        Track.SetCursor(A, true, false);
        Track.SetMarks(A, B);
        Track.UserSeek += p => { if (Playing) PlayFrom(p); };
        Track.MarkDropped += () => SetRange(Track.MarkIn, Track.MarkOut);
        Track.MarkMoved += _ => { if (Playing) PauseHere(); };
        Track.ViewChanged += SyncBar;
        Track.ToolTip = "Метки «начало» и «конец» двигаются мышью. Щелчок ставит курсор. Колёсико — прокрутка, Ctrl+колёсико — масштаб";
        ToolTipService.SetInitialShowDelay(Track, 1500);
        bool shown = false;
        Track.SizeChanged += (_, _) => { if (!shown && Track.ActualWidth > 50) { shown = true; ShowSegment(); } };
        doc.Changed += OnDocChanged;
        Track.Unloaded += (_, _) => { doc.Changed -= OnDocChanged; _timer.Stop(); };
        Track.Loaded += (_, _) => _timer.Start();

        var bar = new DockPanel { Height = 24 };
        RepeatButton Arrow(string icon, string tip, double part)
        {
            var b = new RepeatButton { Style = (Style)Application.Current.FindResource("ToolBtn"), Width = 30, Height = 22, Delay = 350, Interval = 90, Content = Icons.Make(icon, 15), ToolTip = tip };
            b.Click += (_, _) => Track.ScrollBy(Track.ActualWidth * part);
            return b;
        }
        bar.Children.Add(Arrow("left", "Немного назад", -0.1).Dock(Dock.Left));
        bar.Children.Add(Arrow("right", "Немного вперёд", 0.1).Dock(Dock.Right));
        bar.Children.Add(_bar);
        _bar.ValueChanged += (_, e) => { if (!_scrolling) Track.SetView(e.NewValue, Track.Fpp); };
        var frame = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Child = Track, ClipToBounds = true };
        frame.SetResourceReference(Border.BorderBrushProperty, "Border");

        var buttons = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        Button Add(Button b, double left = 6) { b.Margin = new Thickness(left, 0, 0, 0); buttons.Children.Add(b.Dock(Dock.Left)); return b; }
        Add(Ui.Button("Прослушать отрезок", () => { Track.SetCursor(A, true, true); PlayFrom(A); }, false, "play"), 0);
        _pause = Add(Ui.Button("С курсора", TogglePause, false, "play"));
        _pause.Width = 132;
        _pause.ToolTip = "Пауза и продолжение с курсора (Пробел). Курсор можно передвинуть и слушать с нового места";
        Add(Ui.Button("Стоп", host.Stop, false, "stop"));
        _time.FontFamily = mono;
        buttons.Children.Add(_time.Margin(16, 0, 0, 0).Dock(Dock.Left));
        var whole = Ui.Button("Весь отрезок", ShowSegment);
        whole.ToolTip = "Показать отрезок от метки до метки";
        buttons.Children.Add(whole.Dock(Dock.Right));
        var closer = Ui.Button("+", () => Track.ZoomCentered(1.6));
        var wider = Ui.Button("−", () => Track.ZoomCentered(1 / 1.6));
        closer.ToolTip = "Крупнее (Ctrl+колёсико)";
        wider.ToolTip = "Мельче (Ctrl+колёсико)";
        closer.MinWidth = wider.MinWidth = 40;
        buttons.Children.Add(closer.Dock(Dock.Right));
        buttons.Children.Add(wider.Dock(Dock.Right));
        buttons.Children.Add(Ui.Text("Масштаб", 12.5, true).Margin(14, 0, 0, 0).Dock(Dock.Right));
        if (note is not null) buttons.Children.Add(note.Dock(Dock.Right));

        var top = new StackPanel();
        top.Children.Add(frame);
        top.Children.Add(bar);
        top.Children.Add(buttons);
        TrackPanel = top;

        // ---------- текст ----------
        BuildRows();
        var headRow = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        SetUpRecognition(headRow);
        headRow.Children.Add(_head);
        var text = new DockPanel();
        text.Children.Add(headRow.Dock(Dock.Top));
        text.Children.Add(new ScrollViewer { Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) });
        TextPanel = text;
        text.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F5 && _focused is not null) { Listen(Math.Max(A, _focused.Start), Math.Min(B, _focused.End)); e.Handled = true; }
        };
        _timer.Tick += (_, _) => Tick();
        Tick();
    }

    // ---------- прослушивание ----------

    private bool Playing => _host.Position() >= 0;

    /// <summary>
    /// Играет с указанного места. До метки конца — останавливается на ней: слышно ровно то, что попадёт в файл.
    /// За меткой играет дальше, чтобы можно было послушать, что там.
    /// </summary>
    internal void PlayFrom(long from) => Listen(from >= _doc.State.Length ? A : from, from < B || from >= _doc.State.Length ? B : _doc.State.Length);

    private void Listen(long from, long to)
    {
        if (to > from) _host.Play(from, to);
        Tick();
    }

    /// <summary>Останавливает звук и оставляет курсор там, где запись остановилась.</summary>
    internal void PauseHere()
    {
        long p = _host.Position();
        _host.Stop();
        if (p >= 0) Track.SetCursor(p, true, false);
        Tick();
    }

    internal void TogglePause()
    {
        if (Playing) PauseHere(); else PlayFrom(Track.CursorPos);
    }

    /// <summary>Пробел — пауза и продолжение, стрелки двигают курсор. True — клавиша использована.</summary>
    public bool HandleKey(Key key)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || Keyboard.FocusedElement is TextBoxBase or ComboBox or ComboBoxItem) return false;
        if (key == Key.Space) { TogglePause(); return true; }
        if (key is not (Key.Left or Key.Right) || !Track.IsKeyboardFocusWithin) return false;
        Track.SetCursor((Playing ? _host.Position() : Track.CursorPos) + (key == Key.Left ? -1 : 1) * _doc.SampleRate / 2);
        if (Playing) PlayFrom(Track.CursorPos);
        return true;
    }

    private void Tick()
    {
        long p = _host.Position();
        bool playing = p >= 0;
        Track.SetPlayPosition(p, true);
        long at = playing ? p : Track.CursorPos;
        string Clock(long f) => TimeFmt.HmsMs(_doc.ToSec(f))[3..^2];
        _time.Text = at < A ? $"до начала {Clock(A - at)}" : at > B ? $"после конца {Clock(at - B)}" : $"{Clock(at - A)} из {Clock(B - A)}";
        if (playing != _wasPlaying || _pause.Tag is null)
        {
            _wasPlaying = playing;
            _pause.Tag = this;
            var fresh = Ui.Button(playing ? "Пауза" : "С курсора", () => { }, false, playing ? "pause" : "play");
            var content = fresh.Content;
            fresh.Content = null;
            _pause.Content = content;
        }
        var now = playing ? _rows.Select(r => r.Cue).FirstOrDefault(c => c.Start <= p && p < c.End) : null;
        if (ReferenceEquals(now, _current)) return;
        _current = now;
        foreach (var r in _rows)
        {
            if (ReferenceEquals(r.Cue, now)) { r.Frame.SetResourceReference(Border.BorderBrushProperty, "Playhead"); r.Frame.BringIntoView(); }
            else r.Frame.BorderBrush = Brushes.Transparent;
        }
    }

    // ---------- вид дорожки ----------

    /// <summary>Отрезок целиком и немного записи по краям; если кроме отрезка ничего нет — он во всю ширину.</summary>
    private void ShowSegment()
    {
        double w = Track.ActualWidth;
        if (w < 50) return;
        if (A == 0 && B == _doc.State.Length) { Track.ZoomAll(); return; }
        double fpp = (B - A) / (w * 0.6);
        Track.SetView(A - w * 0.2 * fpp, fpp);
    }

    private void SyncBar()
    {
        _scrolling = true;
        double view = Track.ViewFrames;
        _bar.Maximum = Math.Max(0, _doc.State.Length - view + 24 * Track.Fpp);
        if (_doc.State.Length <= view) _bar.Maximum = 0;
        _bar.ViewportSize = view;
        _bar.LargeChange = view * 0.9;
        _bar.SmallChange = view * 0.05;
        _bar.Value = Track.ScrollFrames;
        _bar.IsEnabled = _bar.Maximum > 0; // кроме отрезка ничего нет — прокручивать нечего
        _scrolling = false;
    }

    private void OnDocChanged() => Track.OnStateChanged();

    internal void SetRange(long a, long b)
    {
        if ((a, b) == (A, B)) return;
        bool wider = a < A - _doc.SampleRate / 4 || b > B + _doc.SampleRate / 4;
        if (Edits() is { Count: > 0 } edits) _host.ApplyText(edits); // исправленное не теряется, когда список строится заново
        bool startMoved = a != A;
        A = a;
        B = b;
        Track.SetMarks(A, B);
        // курсор встаёт к сдвинутой границе: сразу можно послушать, как теперь начинается или кончается отрезок
        if (startMoved) Track.SetCursor(A, true, false);
        else if (Track.CursorPos < A || Track.CursorPos >= B) Track.SetCursor(Math.Max(A, B - 3L * _doc.SampleRate), true, false);
        BuildRows();
        if (wider && _host.Recognize is not null) _head.Text = "Отрезок стал длиннее. Если добавились новые слова, нажмите «Распознать текст заново».";
        RangeChanged?.Invoke();
    }

    // ---------- текст ----------

    private void BuildRows()
    {
        _list.Children.Clear();
        _rows.Clear();
        _focused = _current = null;
        var mono = (FontFamily)Application.Current.FindResource("MonoFont");
        foreach (var cue in _doc.State.CuesOverlapping(A, B))
        {
            var c = cue;
            var (shown, before, after) = Visible(c);
            if (shown.Length == 0) continue; // от реплики в отрезок не попало ни слова
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var pb = new Button { Style = (Style)Application.Current.FindResource("ToolBtn"), Width = 32, Height = 30, Content = Icons.Make("play", 13), ToolTip = "Прослушать эту реплику", VerticalAlignment = VerticalAlignment.Top };
            pb.Click += (_, _) => { long from = Math.Max(A, c.Start); Track.SetCursor(from); Listen(from, Math.Min(B, c.End)); };
            var time = Ui.Text(TimeFmt.Hms(_doc.ToSec(Math.Max(A, c.Start) - A))[3..] + (c.NeedsReview ? "\n⚠" : ""), 12, true);
            time.FontFamily = mono;
            time.VerticalAlignment = VerticalAlignment.Top;
            time.Margin = new Thickness(4, 8, 0, 0);
            if (c.NeedsReview) time.SetResourceReference(TextBlock.ForegroundProperty, "Review");
            var box = new TextBox { Text = shown, TextWrapping = TextWrapping.Wrap, FontSize = App.Settings.SubtitleFontSize, VerticalContentAlignment = VerticalAlignment.Top };
            box.GotKeyboardFocus += (_, _) => _focused = c;
            g.Children.Add(pb);
            g.Children.Add(time.At(0, 1));
            g.Children.Add(box.At(0, 2));
            var frame = new Border { Child = g, BorderThickness = new Thickness(3, 0, 0, 0), BorderBrush = Brushes.Transparent, Padding = new Thickness(4, 2, 0, 2), Margin = new Thickness(0, 0, 0, 3) };
            _list.Children.Add(frame);
            _rows.Add(new RowItem(c, shown, before, after, box, frame));
        }
        _head.Text = _rows.Count == 0
            ? "На этом отрезке пока нет текста — будет сохранён только звук и сведения о диапазоне."
            : "Текст отрезка. Прослушайте и исправьте ошибки прямо здесь (F5 — прослушать реплику, в которой стоит курсор).";
    }

    /// <summary>
    /// Распознавание речи только этого отрезка. Запускается само один раз — пока у отрезка нет текста со временем слов;
    /// готовый текст хранится в проекте и при следующем открытии не пересчитывается.
    /// </summary>
    private void SetUpRecognition(DockPanel row)
    {
        if (_host.Recognize is null) return;
        CancellationTokenSource? recCts = null;
        Button? recognize = null, download = null;
        async Task Run()
        {
            if (recCts is not null) return;
            if (_host.RecognizeMissing?.Invoke() is { Length: > 0 } missing)
            {
                _head.Text = "Распознавание речи пока недоступно, не хватает: " + missing + ".";
                if (download is not null) download.Visibility = Visibility.Visible;
                return;
            }
            if (download is not null) download.Visibility = Visibility.Collapsed;
            var cts = recCts = new CancellationTokenSource();
            recognize!.IsEnabled = _list.IsEnabled = false;
            Track.IsEnabled = false; // границы не двигаются, пока идёт распознавание
            try
            {
                var prog = new Progress<OpProgress>(p => { if (ReferenceEquals(recCts, cts)) _head.Text = "Распознаю речь отрезка: " + (p.Message ?? "идёт работа") + "…"; });
                _head.Text = "Распознаю речь отрезка…";
                int n = await _host.Recognize!(A, B, prog, cts.Token);
                recCts = null;
                BuildRows();
                _head.Text = $"Текст распознан ({n} фраз). " + _head.Text;
            }
            catch (OperationCanceledException) { /* окно закрыто */ }
            catch (Exception ex) { recCts = null; _head.Text = "Распознать текст не удалось: " + ex.Message; }
            finally { recCts = null; recognize.IsEnabled = _list.IsEnabled = Track.IsEnabled = true; }
        }
        recognize = Ui.Button("Распознать текст заново", () => _ = Run());
        recognize.ToolTip = "Заново преобразовать речь этого отрезка в текст. Нынешний текст отрезка будет заменён";
        row.Children.Add(recognize.Dock(Dock.Right));
        if (_host.SetupSpeech is not null)
        {
            download = Ui.Button("Скачать компоненты…", () => { _host.SetupSpeech(Window.GetWindow(Track)); _ = Run(); }, true);
            download.Visibility = Visibility.Collapsed;
            row.Children.Add(download.Dock(Dock.Right));
        }
        bool started = false;
        Track.Loaded += (_, _) =>
        {
            if (started) return;
            started = true;
            var have = _doc.State.CuesOverlapping(A, B).ToList();
            if (_host.AutoRecognize && (have.Count == 0 || have.All(c => c.Words is null))) _ = Run();
        };
        Track.Unloaded += (_, _) => recCts?.Cancel();
    }

    /// <summary>Что из реплики звучит в отрезке. Если время слов неизвестно, реплика показывается целиком.</summary>
    private (string Shown, string Before, string After) Visible(Cue c)
    {
        if (c.Words is null || (c.Start >= A && c.End <= B)) return (c.Text, "", "");
        string Join(Func<long, bool> take) => string.Join(' ', c.Words.Where(w => take(c.Start + w.Offset)).Select(w => w.Text));
        return (Join(t => t >= A && t < B), Join(t => t < A), Join(t => t >= B));
    }

    /// <summary>Изменённые тексты: идентификатор реплики → новый текст (слова за границами отрезка сохраняются).</summary>
    public Dictionary<int, string> Edits() =>
        _rows.Where(r => r.Box.Text.Trim().Length > 0 && r.Box.Text.Trim() != r.Shown)
            .ToDictionary(r => r.Cue.Id, r => string.Join(' ', new[] { r.Before, r.Box.Text.Trim(), r.After }.Where(t => t.Length > 0)));
}

/// <summary>Поле даты выпуска: «26.12.2026».</summary>
public static class DateField
{
    public static TextBox Make(DateOnly? date)
    {
        var box = new TextBox
        {
            Text = ReleaseDate.Show(date), MaxLength = 30, Width = 130, HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "Когда вышла лекция: ДД.ММ.ГГГГ. По этой дате плеер показывает отрезок в календаре"
        };
        System.Windows.Automation.AutomationProperties.SetName(box, "Дата выпуска");
        return box;
    }

    /// <summary>Читает дату; если она написана непонятно, говорит об этом и возвращает false.</summary>
    public static bool Read(Window owner, TextBox box, out DateOnly? date)
    {
        if (ReleaseDate.TryParse(box.Text, out date)) return true;
        Dialogs.Info(owner, "Дата выпуска", $"Не удалось понять дату «{box.Text.Trim()}». Напишите её так: 26.12.2026. Поле можно оставить пустым.");
        box.Focus();
        box.SelectAll();
        return false;
    }
}
