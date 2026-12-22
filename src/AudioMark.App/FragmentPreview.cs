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
    /// <summary>Чего не хватает для распознавания (пустая строка — всё на месте).</summary>
    public Func<string>? RecognizeMissing { get; init; }
    /// <summary>Открыть окно скачивания компонентов распознавания (аргумент — окно-владелец).</summary>
    public Action<Window>? SetupSpeech { get; init; }
}

/// <summary>Волна одного отрезка с указателем воспроизведения.</summary>
public sealed class MiniWave : FrameworkElement
{
    private readonly Document _doc;
    private readonly long _a, _b;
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

/// <summary>Левая часть окна фрагмента: волна, прослушивание и текст отрезка с правкой на месте.</summary>
public sealed class FragmentPreview : DockPanel
{
    private readonly List<(Cue Cue, TextBox Box, Border Frame)> _rows = new();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private Cue? _focused;

    public FragmentPreview(Document doc, long a, long b, PreviewHost host)
    {
        var wave = new MiniWave(doc, a, b) { Height = 210 };
        wave.Clicked += pos => host.Play(pos, b);

        var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 8) };
        var play = Ui.Button("Прослушать отрезок", () => host.Play(a, b), false, "play");
        play.Margin = new Thickness(0);
        bar.Children.Add(play);
        bar.Children.Add(Ui.Button("Стоп", host.Stop, false, "stop"));
        var pos = Ui.Text("", 13, true).Margin(14, 0, 0, 0);
        pos.FontFamily = (FontFamily)Application.Current.FindResource("MonoFont");
        bar.Children.Add(pos);

        var list = new StackPanel();
        var head = Ui.Text("", 12.5, true).Margin(0, 0, 0, 6);
        void BuildRows()
        {
        list.Children.Clear();
        _rows.Clear();
        _focused = null;
        var cues = doc.State.CuesOverlapping(a, b).ToList();
        foreach (var cue in cues)
        {
            var c = cue;
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var pb = new Button { Style = (Style)Application.Current.FindResource("ToolBtn"), Width = 32, Height = 30, Content = Icons.Make("play", 13), ToolTip = "Прослушать эту реплику", VerticalAlignment = VerticalAlignment.Top };
            pb.Click += (_, _) => host.Play(Math.Max(a, c.Start), Math.Min(b, c.End));
            var time = Ui.Text(TimeFmt.Hms(doc.ToSec(Math.Max(a, c.Start) - a))[3..] + (c.NeedsReview ? "\n⚠" : ""), 12, true);
            time.FontFamily = (FontFamily)Application.Current.FindResource("MonoFont");
            time.VerticalAlignment = VerticalAlignment.Top;
            time.Margin = new Thickness(4, 8, 0, 0);
            if (c.NeedsReview) time.SetResourceReference(TextBlock.ForegroundProperty, "Review");
            var box = new TextBox { Text = c.Text, TextWrapping = TextWrapping.Wrap, FontSize = App.Settings.SubtitleFontSize, VerticalContentAlignment = VerticalAlignment.Top };
            box.GotKeyboardFocus += (_, _) => _focused = c;
            g.Children.Add(pb);
            g.Children.Add(time.At(0, 1));
            g.Children.Add(box.At(0, 2));
            var frame = new Border { Child = g, BorderThickness = new Thickness(3, 0, 0, 0), BorderBrush = Brushes.Transparent, Padding = new Thickness(4, 2, 0, 2), Margin = new Thickness(0, 0, 0, 3) };
            list.Children.Add(frame);
            _rows.Add((c, box, frame));
        }

        head.Text = cues.Count == 0
            ? "На этом отрезке пока нет текста — будет сохранён только звук и сведения о диапазоне."
            : "Текст отрезка. Прослушайте и исправьте ошибки прямо здесь (F5 — прослушать реплику, в которой стоит курсор). Исправления сохранятся в проекте и попадут в файлы.";
        }
        BuildRows();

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
            recognize!.IsEnabled = false;
            list.IsEnabled = false;
            try
            {
                var prog = new Progress<OpProgress>(p => head.Text = "Распознаю речь отрезка: " + (p.Message ?? "идёт работа") + "…");
                head.Text = "Распознаю речь отрезка…";
                int n = await host.Recognize(a, b, prog, recCts.Token);
                BuildRows();
                head.Text = $"Текст распознан ({n} фраз) и сохранён в проекте. " + head.Text;
            }
            catch (OperationCanceledException) { /* окно закрыто */ }
            catch (Exception ex) { head.Text = "Распознать текст не удалось: " + ex.Message; }
            finally { recCts = null; recognize.IsEnabled = true; list.IsEnabled = true; }
        }
        if (host.Recognize is not null)
        {
            recognize = Ui.Button("Распознать текст заново", () => _ = RunRecognize(), false);
            recognize.ToolTip = "Заново преобразовать речь этого отрезка в текст. Нынешний текст отрезка будет заменён (Ctrl+Z в главном окне вернёт его)";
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
                var have = doc.State.CuesOverlapping(a, b).ToList();
                if (have.Count == 0 || have.All(c => c.Words is null)) _ = RunRecognize();
            };
            Unloaded += (_, _) => recCts?.Cancel();
        }

        Children.Add(wave.Dock(Dock.Top));
        Children.Add(bar.Dock(Dock.Top));
        Children.Add(head.Dock(Dock.Top));
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) };
        Children.Add(scroll);

        Cue? current = null;
        _timer.Tick += (_, _) =>
        {
            long p = host.Position();
            wave.PlayPos = p;
            pos.Text = p >= a && p <= b ? $"{TimeFmt.HmsMs(doc.ToSec(p - a))[3..]} из {TimeFmt.HmsMs(doc.ToSec(b - a))[3..]}" : $"длительность {TimeFmt.HmsMs(doc.ToSec(b - a))[3..]}";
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
            if (e.Key == Key.F5 && _focused is not null) { host.Play(Math.Max(a, _focused.Start), Math.Min(b, _focused.End)); e.Handled = true; }
        };
    }

    /// <summary>Изменённые тексты: идентификатор реплики → новый текст.</summary>
    public Dictionary<int, string> Edits() =>
        _rows.Where(r => r.Box.Text.Trim().Length > 0 && r.Box.Text.Trim() != r.Cue.Text).ToDictionary(r => r.Cue.Id, r => r.Box.Text.Trim());
}
