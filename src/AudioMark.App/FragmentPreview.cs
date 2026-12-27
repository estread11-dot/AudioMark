using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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

/// <summary>Волна одного отрезка с указателем воспроизведения.</summary>
public sealed class MiniWave : FrameworkElement
{
    private readonly Document _doc;
    private long _a, _b;
    private WriteableBitmap? _bmp;
    private long _play = -1;
    public event Action<long>? Clicked;

    public MiniWave(Document doc, long a, long b)
    {
        _doc = doc;
        _a = a;
        _b = b;
        Cursor = Cursors.Hand;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        ToolTip = "Щёлкните по волне, чтобы прослушать с этого места";
    }

    public long PlayPos
    {
        get => _play;
        set { if (_play != value) { _play = value; InvalidateVisual(); } }
    }

    public void SetRange(long a, long b)
    {
        _a = a;
        _b = b;
        _bmp = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRoundedRectangle(Ui.Brush("WaveBg"), new Pen(Ui.Brush("Border"), 1), new Rect(0.5, 0.5, Math.Max(1, w - 1), Math.Max(1, h - 1)), 8, 8);
        if (w < 20 || h < 20) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int pw = (int)Math.Round(w * dpi.DpiScaleX), ph = (int)Math.Round(h * dpi.DpiScaleY);
        if (_bmp is null || _bmp.PixelWidth != pw || _bmp.PixelHeight != ph)
        {
            var px = new uint[pw * ph];
            var wc = Ui.Color("Wave");
            var ac = Ui.Color("WaveAxis");
            uint wave = 0xFF000000u | ((uint)wc.R << 16) | ((uint)wc.G << 8) | wc.B;
            uint axis = 0xFF000000u | ((uint)ac.R << 16) | ((uint)ac.G << 8) | ac.B;
            WaveformRasterizer.Render(px, pw, ph, _doc.State, _doc.Pcm, _doc.Peaks, _a, (double)(_b - _a) / pw, wave, axis,
                TimelineView.AutoGainFor(_doc.Peaks), TimelineView.CoreColorFor(wc));
            _bmp = new WriteableBitmap(pw, ph, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32, null);
            _bmp.WritePixels(new Int32Rect(0, 0, pw, ph), px, pw * 4, 0);
        }
        dc.DrawImage(_bmp, new Rect(0, 0, w, h));
        if (_play >= _a && _play <= _b)
        {
            double x = Math.Round((double)(_play - _a) / (_b - _a) * w) + 0.5;
            dc.DrawLine(new Pen(Ui.Brush("Playhead"), 2), new Point(x, 0), new Point(x, h));
        }
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        double x = Math.Clamp(e.GetPosition(this).X / Math.Max(1, ActualWidth), 0, 1);
        Clicked?.Invoke(_a + (long)(x * (_b - _a)));
        e.Handled = true;
    }
}

/// <summary>
/// Край отрезка крупно: несколько секунд волны вокруг границы. Границу тянут мышью или щёлкают там, где она должна быть;
/// всё, что в отрезок не попадёт, затенено.
/// </summary>
public sealed class EdgeWave : FrameworkElement
{
    private const double Seconds = 6;
    private readonly Document _doc;
    private readonly bool _isEnd;
    private readonly Func<(long Min, long Max)> _limits;
    private WriteableBitmap? _bmp;
    private long _pos, _center, _play = -1;
    private double _grab;
    private bool _drag;

    /// <summary>Границу отпустили на новом месте.</summary>
    public event Action<long>? Moved;
    /// <summary>Граница движется вслед за мышью.</summary>
    public event Action<long>? Moving;

    public EdgeWave(Document doc, bool isEnd, long pos, Func<(long, long)> limits)
    {
        _doc = doc;
        _isEnd = isEnd;
        _pos = _center = pos;
        _limits = limits;
        Height = 78;
        Cursor = Cursors.SizeWE;
        ClipToBounds = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        ToolTip = "Тяните границу мышью или щёлкните там, где она должна быть. Затенённое в отрезок не попадёт";
    }

    public long Position => _pos;

    public long PlayPos
    {
        set { if (_play != value) { _play = value; InvalidateVisual(); } }
    }

    private double Fpp => Seconds * _doc.SampleRate / Math.Max(1, ActualWidth);
    private double ViewStart => _center - Seconds / 2 * _doc.SampleRate;
    private double XOf(long f) => (f - ViewStart) / Fpp;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(Ui.Brush("WaveBg"), null, new Rect(0, 0, w, h));
        if (w < 20) return;
        var dpi = VisualTreeHelper.GetDpi(this);
        int pw = (int)Math.Round(w * dpi.DpiScaleX), ph = (int)Math.Round(h * dpi.DpiScaleY);
        if (_bmp is null || _bmp.PixelWidth != pw)
        {
            var px = new uint[pw * ph];
            var wc = Ui.Color("Wave");
            var ac = Ui.Color("WaveAxis");
            WaveformRasterizer.Render(px, pw, ph, _doc.State, _doc.Pcm, _doc.Peaks, ViewStart, Seconds * _doc.SampleRate / pw,
                0xFF000000u | ((uint)wc.R << 16) | ((uint)wc.G << 8) | wc.B, 0xFF000000u | ((uint)ac.R << 16) | ((uint)ac.G << 8) | ac.B,
                TimelineView.AutoGainFor(_doc.Peaks), TimelineView.CoreColorFor(wc));
            _bmp = new WriteableBitmap(pw, ph, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32, null);
            _bmp.WritePixels(new Int32Rect(0, 0, pw, ph), px, pw * 4, 0);
        }
        dc.DrawImage(_bmp, new Rect(0, 0, w, h));
        double x = Math.Clamp(Math.Round(XOf(_pos)), 0, w);
        var shade = Ui.Brush("Bg").Clone();
        shade.Opacity = 0.72;
        dc.DrawRectangle(shade, null, _isEnd ? new Rect(x, 0, w - x, h) : new Rect(0, 0, x, h));
        var sel = Ui.Brush("Selection");
        dc.DrawLine(new Pen(sel, 2), new Point(x, 0), new Point(x, h));
        dc.DrawRoundedRectangle(sel, null, new Rect(x - 5, h / 2 - 14, 10, 28), 4, 4);
        dc.DrawLine(new Pen(Ui.Brush("Bg"), 1), new Point(x - 1.5, h / 2 - 7), new Point(x - 1.5, h / 2 + 7));
        dc.DrawLine(new Pen(Ui.Brush("Bg"), 1), new Point(x + 1.5, h / 2 - 7), new Point(x + 1.5, h / 2 + 7));
        if (_play >= 0 && XOf(_play) is >= 0 and var px0 && px0 <= w)
            dc.DrawLine(new Pen(Ui.Brush("Playhead"), 2), new Point(Math.Round(px0), 0), new Point(Math.Round(px0), h));
        dc.DrawRectangle(null, new Pen(Ui.Brush("Border"), 1), new Rect(0.5, 0.5, w - 1, h - 1));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        PointerDown(e.GetPosition(this).X);
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e) => PointerMove(e.GetPosition(this).X);

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        ReleaseMouseCapture();
        PointerUp();
    }

    // отделено от событий мыши, чтобы то же самое выполнял самотест
    internal void PointerDown(double x)
    {
        _drag = true;
        double off = XOf(_pos) - x;
        _grab = Math.Abs(off) <= 8 ? off : 0; // взялись за линию — она остаётся под мышью, щёлкнули в стороне — переходит туда
        PointerMove(x);
    }

    internal void PointerMove(double x)
    {
        if (!_drag) return;
        var (min, max) = _limits();
        _pos = Math.Clamp((long)Math.Round(ViewStart + (Math.Clamp(x, 0, ActualWidth) + _grab) * Fpp), min, Math.Max(min, max));
        InvalidateVisual();
        Moving?.Invoke(_pos);
    }

    internal void PointerUp()
    {
        if (!_drag) return;
        _drag = false;
        double x = XOf(_pos);
        if (x < ActualWidth * 0.2 || x > ActualWidth * 0.8) { _center = _pos; _bmp = null; } // граница у самого края окошка: показываем, что дальше
        InvalidateVisual();
        Moved?.Invoke(_pos);
    }
}

/// <summary>Левая часть окна фрагмента: волна, границы, прослушивание и текст отрезка с правкой на месте.</summary>
public sealed class FragmentPreview : DockPanel
{
    /// <param name="Before">Слова реплики до начала отрезка: они видны в проекте, но в отрезок не входят.</param>
    /// <param name="After">Слова реплики после конца отрезка.</param>
    private sealed record RowItem(Cue Cue, string Shown, string Before, string After, TextBox Box, Border Frame);

    private readonly List<RowItem> _rows = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly Document _doc;
    private Cue? _focused;

    /// <summary>Начало и конец отрезка на шкале лекции; их можно подвинуть прямо в этом окне.</summary>
    public long A { get; private set; }
    public long B { get; private set; }
    public event Action? RangeChanged;
    internal EdgeWave StartEdge { get; }
    internal EdgeWave EndEdge { get; }

    public FragmentPreview(Document doc, long a0, long b0, PreviewHost host)
    {
        _doc = doc;
        A = a0;
        B = b0;
        long R = doc.SampleRate;
        var mono = (FontFamily)Application.Current.FindResource("MonoFont");
        var wave = new MiniWave(doc, A, B) { Height = 120 };
        wave.Clicked += pos => host.Play(pos, B);

        // ---------- границы крупно ----------
        StartEdge = new EdgeWave(doc, false, A, () => (0, B - R / 5));
        EndEdge = new EdgeWave(doc, true, B, () => (A + R / 5, doc.State.Length));
        TextBlock Time(long pos) { var t = Ui.Text(TimeFmt.HmsMs(doc.ToSec(pos)), 12.5); t.FontFamily = mono; return t; }
        TextBlock startTime = Time(A), endTime = Time(B);
        FrameworkElement Edge(string title, TextBlock time, EdgeWave edge, string tip, Action listen)
        {
            var bar0 = new DockPanel { Margin = new Thickness(0, 0, 0, 3) };
            var pb = new Button { Style = (Style)Application.Current.FindResource("ToolBtn"), Width = 30, Height = 26, Content = Icons.Make("play", 12), ToolTip = tip };
            System.Windows.Automation.AutomationProperties.SetName(pb, tip);
            pb.Click += (_, _) => listen();
            bar0.Children.Add(pb.Dock(Dock.Right));
            bar0.Children.Add(Ui.Text(title, 12.5, true).Margin(0, 0, 8, 0));
            bar0.Children.Add(time);
            var sp = new StackPanel();
            sp.Children.Add(bar0);
            sp.Children.Add(edge);
            return sp;
        }
        var edges = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        edges.ColumnDefinitions.Add(new ColumnDefinition());
        edges.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
        edges.ColumnDefinitions.Add(new ColumnDefinition());
        edges.Children.Add(Edge("Начало", startTime, StartEdge, "Прослушать начало отрезка", () => host.Play(A, Math.Min(B, A + 4 * R))));
        edges.Children.Add(Edge("Конец", endTime, EndEdge, "Прослушать конец отрезка", () => host.Play(Math.Max(A, B - 4 * R), B)).At(0, 2));
        StartEdge.Moving += p => { host.Stop(); startTime.Text = TimeFmt.HmsMs(doc.ToSec(p)); };
        EndEdge.Moving += p => { host.Stop(); endTime.Text = TimeFmt.HmsMs(doc.ToSec(p)); };

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) };
        var play = Ui.Button("Прослушать отрезок", () => host.Play(A, B), false, "play");
        play.Margin = new Thickness(0);
        bar.Children.Add(play);
        bar.Children.Add(Ui.Button("Стоп", host.Stop, false, "stop"));
        var pos = Ui.Text("", 13, true).Margin(14, 0, 0, 0);
        pos.FontFamily = mono;
        bar.Children.Add(pos);

        var list = new StackPanel();
        var head = Ui.Text("", 12.5, true).Margin(0, 0, 0, 6);
        void BuildRows()
        {
            list.Children.Clear();
            _rows.Clear();
            _focused = null;
            foreach (var cue in doc.State.CuesOverlapping(A, B))
            {
                var c = cue;
                var (shown, before, after) = Visible(c);
                if (shown.Length == 0) continue; // от реплики в отрезок не попало ни слова
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
                g.ColumnDefinitions.Add(new ColumnDefinition());
                var pb = new Button { Style = (Style)Application.Current.FindResource("ToolBtn"), Width = 32, Height = 30, Content = Icons.Make("play", 13), ToolTip = "Прослушать эту реплику", VerticalAlignment = VerticalAlignment.Top };
                pb.Click += (_, _) => host.Play(Math.Max(A, c.Start), Math.Min(B, c.End));
                var time = Ui.Text(TimeFmt.Hms(doc.ToSec(Math.Max(A, c.Start) - A))[3..] + (c.NeedsReview ? "\n⚠" : ""), 12, true);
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
                list.Children.Add(frame);
                _rows.Add(new RowItem(c, shown, before, after, box, frame));
            }

            head.Text = _rows.Count == 0
                ? "На этом отрезке пока нет текста — будет сохранён только звук и сведения о диапазоне."
                : "Текст отрезка. Прослушайте и исправьте ошибки прямо здесь (F5 — прослушать реплику, в которой стоит курсор).";
        }
        BuildRows();

        void SetRange(long a, long b)
        {
            if ((a, b) == (A, B)) return;
            bool wider = a < A - R / 4 || b > B + R / 4;
            if (Edits() is { Count: > 0 } edits) host.ApplyText(edits); // исправленное не теряется, когда список строится заново
            A = a;
            B = b;
            wave.SetRange(A, B);
            BuildRows();
            if (wider && host.Recognize is not null) head.Text = "Отрезок стал длиннее. Если добавились новые слова, нажмите «Распознать текст заново».";
            RangeChanged?.Invoke();
        }
        StartEdge.Moved += p => SetRange(p, B);
        EndEdge.Moved += p => SetRange(A, p);

        // Распознавание речи только этого отрезка. Запускается само один раз — пока у отрезка нет текста со временем слов;
        // готовый текст хранится в проекте и при следующем открытии не пересчитывается.
        Button? recognize = null, download = null;
        CancellationTokenSource? recCts = null;
        async Task RunRecognize()
        {
            if (host.Recognize is null || recCts is not null) return;
            if (host.RecognizeMissing?.Invoke() is { Length: > 0 } missing)
            {
                head.Text = "Распознавание речи пока недоступно, не хватает: " + missing + ".";
                if (download is not null) download.Visibility = Visibility.Visible;
                return;
            }
            if (download is not null) download.Visibility = Visibility.Collapsed;
            host.Stop();
            recCts = new CancellationTokenSource();
            recognize!.IsEnabled = list.IsEnabled = edges.IsEnabled = false; // границы не двигаются, пока идёт распознавание
            try
            {
                var prog = new Progress<OpProgress>(p => { if (recCts is not null) head.Text = "Распознаю речь отрезка: " + (p.Message ?? "идёт работа") + "…"; });
                head.Text = "Распознаю речь отрезка…";
                int n = await host.Recognize(A, B, prog, recCts.Token);
                recCts = null;
                BuildRows();
                head.Text = $"Текст распознан ({n} фраз). " + head.Text;
            }
            catch (OperationCanceledException) { /* окно закрыто */ }
            catch (Exception ex) { recCts = null; head.Text = "Распознать текст не удалось: " + ex.Message; }
            finally { recCts = null; recognize.IsEnabled = list.IsEnabled = edges.IsEnabled = true; }
        }
        if (host.Recognize is not null)
        {
            recognize = Ui.Button("Распознать текст заново", () => _ = RunRecognize(), false);
            recognize.ToolTip = "Заново преобразовать речь этого отрезка в текст. Нынешний текст отрезка будет заменён";
            bar.Children.Add(recognize);
            if (host.SetupSpeech is not null)
            {
                download = Ui.Button("Скачать компоненты…", () =>
                {
                    host.SetupSpeech(Window.GetWindow(this));
                    _ = RunRecognize();
                }, true);
                download.Visibility = Visibility.Collapsed;
                bar.Children.Add(download);
            }
            Loaded += (_, _) =>
            {
                var have = doc.State.CuesOverlapping(A, B).ToList();
                if (host.AutoRecognize && (have.Count == 0 || have.All(c => c.Words is null))) _ = RunRecognize();
            };
            Unloaded += (_, _) => recCts?.Cancel();
        }

        Children.Add(wave.Dock(Dock.Top));
        Children.Add(edges.Dock(Dock.Top));
        Children.Add(bar.Dock(Dock.Top));
        Children.Add(head.Dock(Dock.Top));
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
        Children.Add(scroll);

        Cue? current = null;
        _timer.Tick += (_, _) =>
        {
            long p = host.Position();
            wave.PlayPos = StartEdge.PlayPos = EndEdge.PlayPos = p;
            pos.Text = p >= A && p <= B ? $"{TimeFmt.HmsMs(doc.ToSec(p - A))[3..]} из {TimeFmt.HmsMs(doc.ToSec(B - A))[3..]}" : $"длительность {TimeFmt.HmsMs(doc.ToSec(B - A))[3..]}";
            var now = p < 0 ? null : _rows.Select(r => r.Cue).FirstOrDefault(c => c.Start <= p && p < c.End);
            if (ReferenceEquals(now, current)) return;
            current = now;
            foreach (var r in _rows)
            {
                if (ReferenceEquals(r.Cue, now)) { r.Frame.SetResourceReference(Border.BorderBrushProperty, "Playhead"); r.Frame.BringIntoView(); }
                else r.Frame.BorderBrush = Brushes.Transparent;
            }
        };
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F5 && _focused is not null) { host.Play(Math.Max(A, _focused.Start), Math.Min(B, _focused.End)); e.Handled = true; }
        };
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
