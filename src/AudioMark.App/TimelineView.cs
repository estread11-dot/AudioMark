using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using AudioMark.Core;

namespace AudioMark.App;

public enum TimelineTool { Select, Scissors, Zoom }
public enum TimelineZone { Ruler, Markers, Wave, Subs }
/// <param name="MarkerEdge">0 — внутри отрезка, 1 — метка начала, 2 — метка конца.</param>
public sealed record TimelineHit(TimelineZone Zone, long Frame, Cue? Cue, Marker? Marker, int MarkerEdge = 0);

/// <summary>
/// Единая шкала: линейка времени, границы треков, звуковая волна и субтитры.
/// Всё рисуется одним элементом в одной системе координат, поэтому волна и текст
/// перемещаются строго синхронно при любом масштабе и прокрутке.
/// </summary>
public sealed class TimelineView : FrameworkElement
{
    private const double RulerH = 28;
    private double MarkerH => Compact ? 0 : 24;

    /// <summary>Только волна с метками и курсором, без текста и списка отрезков, — дорожка в окне отрезка.</summary>
    public bool Compact { get; init; }

    public const double MinFpp = 0.25;

    private Document? _doc;
    private double _fpp = 1000, _scroll;
    private long _cursor, _selStart, _selEnd;
    private double _subFont = 14;
    private double _gain = 1;
    private TimelineTool _tool = TimelineTool.Select;

    private WriteableBitmap? _bmp;
    private uint[] _px = [];
    private (EditState? st, double scroll, double fpp, int w, int h, double gain, int theme) _bmpKey;
    private int _themeVersion;
    private readonly Dictionary<(int, int), FormattedText> _textCache = new();
    private (EditState? st, double fpp, double font, int theme) _textKey;

    private readonly DrawingVisual _playVisual = new();
    private readonly DrawingVisual _hoverVisual = new();
    private readonly VisualCollection _children;
    private long _playPos = -1;

    private Brush _bg = Brushes.Black, _panel = Brushes.Black, _waveBg = Brushes.Black, _laneBg = Brushes.Black, _text = Brushes.White, _dim = Brushes.Gray,
        _selFill = Brushes.Teal, _sel = Brushes.Teal, _cueBg = Brushes.Gray, _cueCur = Brushes.Gray, _cueSel = Brushes.Gray, _review = Brushes.OrangeRed,
        _marker = Brushes.Gold, _hit = Brushes.Yellow, _border = Brushes.Gray, _accent = Brushes.Orange, _cursorBrush = Brushes.White, _play = Brushes.Orange;
    private Pen _tickPen = new(Brushes.Gray, 1), _cuePen = new(Brushes.Gray, 1), _cueSelPen = new(Brushes.Teal, 2), _reviewPen = new(Brushes.OrangeRed, 1.5),
        _hitPen = new(Brushes.Yellow, 1.5), _hitActivePen = new(Brushes.Yellow, 3), _selPen = new(Brushes.Teal, 2), _cursorPen = new(Brushes.White, 1),
        _markerPen = new(Brushes.Gold, 1.5), _splitPen = new(Brushes.Gray, 1), _borderPen = new(Brushes.Gray, 1);
    private uint _waveColor = 0xFFE0914E, _axisColor = 0xFF5B3E2A, _coreColor;
    private bool _autoHeight = true;
    private double _autoGain = 1;
    private long _markIn = -1, _markOut = -1;
    private readonly Typeface _typeface = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    private readonly Typeface _typefaceBold = new(new FontFamily("Segoe UI Variable Text, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    private enum Drag { None, Select, EdgeL, EdgeR, Marker, ZoomRect, Splitter, MarkIn, MarkOut, Cursor }
    private Drag _drag;
    private long _anchor;
    private double _downX, _lastX;
    private double _grab; // на сколько точек мышь отстоит от взятой линии: линия не прыгает под курсор
    private bool _moved;
    private int _dragMarkerId;
    private long _dragMarkerPos;
    private bool _dragMarkerEnd;
    private Brush _regionFill = Brushes.Transparent, _regionBand = Brushes.Transparent, _doneFill = Brushes.Transparent, _doneBand = Brushes.Transparent;
    private Pen _donePen = new(Brushes.Gray, 1);
    private readonly DispatcherTimer _autoScroll;

    public HashSet<int> SearchHits { get; } = new();
    public int? ActiveHit { get; set; }

    public event Action? ViewChanged;
    public event Action? SelectionChanged;
    public event Action<long>? UserSeek;
    public event Action<Cue>? CueEditRequested;
    public event Action<long>? SplitRequested;
    public event Action<int, bool, long>? MarkerMoved;
    public event Action<Marker>? RegionClicked;
    public event Action<int?>? TrackRenameRequested;
    public event Action<TimelineHit>? ContextRequested;

    public TimelineView()
    {
        _children = new VisualCollection(this) { _playVisual, _hoverVisual };
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.NearestNeighbor);
        _autoScroll = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(30) };
        _autoScroll.Tick += (_, _) => AutoScrollTick();
        LoadTheme();
        App.ThemeChanged += LoadTheme;
        Unloaded += (_, _) => { if (Compact) App.ThemeChanged -= LoadTheme; }; // дорожка живёт вместе со своим окном
        SizeChanged += (_, _) => { ClampView(); DrawOverlays(); ViewChanged?.Invoke(); };
    }

    protected override int VisualChildrenCount => _children.Count;
    protected override Visual GetVisualChild(int index) => _children[index];

    // ---------- Публичное состояние ----------

    public Document? Doc
    {
        get => _doc;
        set
        {
            _doc = value;
            _cursor = _selStart = _selEnd = 0;
            _playPos = -1;
            SearchHits.Clear();
            ActiveHit = null;
            _textCache.Clear();
            _markIn = _markOut = -1;
            _autoGain = _doc is null ? 1 : AutoGainFor(_doc.Peaks);
            if (_doc is not null) ZoomAll(); else InvalidateVisual();
            UpdatePlayhead();
            SelectionChanged?.Invoke();
        }
    }

    private EditState? State => _doc?.State;
    private long Length => _doc?.State.Length ?? 0;
    public double Fpp => _fpp;
    public double ScrollFrames => _scroll;
    public double ViewFrames => ActualWidth * _fpp;
    public long CursorPos => _cursor;
    public long SelStart => _selStart;
    public long SelEnd => _selEnd;
    public bool HasSelection => _selEnd > _selStart;
    private double _subUser = -1;
    private double DefaultSubHeight => Math.Ceiling(_subFont * 1.34 * 3) + 20;

    /// <summary>Высота поля субтитров. Границу между волной и текстом можно перетаскивать мышью.</summary>
    public double SubHeight => Compact ? 0 : _subUser > 0
        ? Math.Clamp(_subUser, Math.Ceiling(_subFont * 1.34) + 20, Math.Max(60, ActualHeight - RulerH - MarkerH - 60))
        : DefaultSubHeight;

    /// <summary>Высота поля текста, заданная пользователем (−1 — по умолчанию, три строки).</summary>
    public double UserSubHeight
    {
        get => _subUser;
        set { _subUser = value; _textCache.Clear(); InvalidateVisual(); }
    }

    public event Action? SubHeightChanged;
    private double SubTop => Math.Max(RulerH + MarkerH + 40, ActualHeight - SubHeight);

    public TimelineTool Tool
    {
        get => _tool;
        set
        {
            _tool = value;
            Cursor = value switch { TimelineTool.Scissors => Cursors.Cross, TimelineTool.Zoom => Cursors.Hand, _ => Cursors.IBeam };
            SetHover(-1);
        }
    }

    public double SubtitleFontSize
    {
        get => _subFont;
        set { _subFont = Math.Clamp(value, 10, 30); _textCache.Clear(); InvalidateVisual(); }
    }

    /// <summary>Множитель, при котором самый громкий пик записи занимает почти всю высоту дорожки.</summary>
    public static double AutoGainFor(PeakData peaks) => Math.Clamp(0.94 * 32767.0 / peaks.GlobalPeak, 1, 40);

    /// <summary>Цвет внутреннего слоя волны (средняя громкость) — осветлённый основной цвет.</summary>
    public static uint CoreColorFor(Color wave)
    {
        byte L(byte c) => (byte)(c + (255 - c) * 0.42);
        return 0xFF000000u | ((uint)L(wave.R) << 16) | ((uint)L(wave.G) << 8) | L(wave.B);
    }

    /// <summary>Автоматическая высота волны: тихая запись растягивается на всю дорожку (только отображение).</summary>
    public bool AutoHeight
    {
        get => _autoHeight;
        set { _autoHeight = value; InvalidateVisual(); }
    }

    private double EffectiveGain => _gain * (_autoHeight ? _autoGain : 1);

    /// <summary>Метка начала отрезка (−1 — нет). Щелчки и выделение её не трогают.</summary>
    public long MarkIn => _markIn;
    /// <summary>Метка конца отрезка (−1 — нет).</summary>
    public long MarkOut => _markOut;
    /// <summary>Стоят обе метки: отрезок обозначен.</summary>
    public bool HasMarks => _markIn >= 0 && _markOut > _markIn;

    public void SetMarks(long start, long end)
    {
        _markIn = start < 0 ? -1 : Math.Clamp(start, 0, Length);
        _markOut = end < 0 ? -1 : Math.Clamp(end, 0, Length);
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public double VerticalGain
    {
        get => _gain;
        set { _gain = Math.Clamp(value, 0.25, 32); InvalidateVisual(); }
    }

    /// <summary>Вызывать после любого изменения документа (правка, отмена, загрузка).</summary>
    public void OnStateChanged()
    {
        long len = Length;
        _cursor = Math.Clamp(_cursor, 0, len);
        _selStart = Math.Clamp(_selStart, 0, len);
        _selEnd = Math.Clamp(_selEnd, 0, len);
        if (_markIn >= len || _markOut > len) _markIn = _markOut = -1;
        ClampView();
        InvalidateVisual();
        ViewChanged?.Invoke();
        SelectionChanged?.Invoke();
    }

    public void SetCursor(long pos, bool clearSelection = true, bool ensureVisible = true)
    {
        _cursor = Math.Clamp(pos, 0, Length);
        if (clearSelection) _selStart = _selEnd = 0;
        if (ensureVisible) EnsureVisible(_cursor);
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public void SetSelection(long a, long b, bool ensureVisible = false)
    {
        if (a > b) (a, b) = (b, a);
        _selStart = Math.Clamp(a, 0, Length);
        _selEnd = Math.Clamp(b, 0, Length);
        if (HasSelection) _cursor = _selStart;
        if (ensureVisible) EnsureVisible(_selStart);
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    public void ClearSelection()
    {
        _selStart = _selEnd = 0;
        InvalidateVisual();
        SelectionChanged?.Invoke();
    }

    /// <summary>Позиция воспроизведения (−1 — скрыть). Обновляется отдельным слоем, без перерисовки волны.</summary>
    public void SetPlayPosition(long pos, bool follow)
    {
        long prev = _playPos;
        _playPos = pos;
        if (pos >= 0 && follow && _drag == Drag.None)
        {
            double x = XOf(pos);
            if (x < 0 || x > ActualWidth * 0.92) SetView(pos - ActualWidth * 0.08 * _fpp, _fpp);
        }
        UpdatePlayhead();
        // подсветка текущей реплики меняется только при переходе между репликами
        if (State is { } st && !ReferenceEquals(st.CueAt(Math.Max(0, prev)), st.CueAt(Math.Max(0, pos)))) InvalidateVisual();
    }

    // ---------- Координаты и масштаб ----------

    public double XOf(double frame) => (frame - _scroll) / _fpp;
    public long FrameAt(double x) => Math.Clamp((long)Math.Round(_scroll + x * _fpp), 0, Length);

    private double MaxFpp => Math.Max(MinFpp, Length / Math.Max(100.0, ActualWidth - 24));

    private void ClampView()
    {
        _fpp = Math.Clamp(_fpp, MinFpp, MaxFpp);
        double maxScroll = Math.Max(0, Length - ActualWidth * _fpp + 24 * _fpp);
        _scroll = Math.Clamp(_scroll, 0, maxScroll);
    }

    public void SetView(double scroll, double fpp)
    {
        _fpp = fpp;
        _scroll = scroll;
        ClampView();
        InvalidateVisual();
        UpdatePlayhead();
        ViewChanged?.Invoke();
    }

    public void ZoomAt(double factor, double anchorX)
    {
        double f = _scroll + anchorX * _fpp;
        double nf = Math.Clamp(_fpp / factor, MinFpp, MaxFpp);
        SetView(f - anchorX * nf, nf);
    }

    public void ZoomCentered(double factor)
    {
        double x = XOf(_playPos >= 0 ? _playPos : _cursor);
        if (x < 0 || x > ActualWidth) x = ActualWidth / 2;
        ZoomAt(factor, x);
    }

    public void ZoomToRange(long a, long b)
    {
        if (b <= a || ActualWidth < 50) return;
        double fpp = (b - a) / (ActualWidth * 0.9);
        SetView(a - ActualWidth * 0.05 * fpp, fpp);
    }

    public void ZoomAll() => SetView(0, double.MaxValue);

    public void EnsureVisible(long pos)
    {
        double x = XOf(pos);
        if (x < 20 || x > ActualWidth - 20) SetView(pos - ActualWidth * 0.3 * _fpp, _fpp);
    }

    public void ScrollBy(double pixels) => SetView(_scroll + pixels * _fpp, _fpp);

    // ---------- Тема ----------

    private void LoadTheme()
    {
        Brush B(string k) { var b = Ui.Brush(k).Clone(); b.Freeze(); return b; }
        Pen P(Brush b, double t, DashStyle? dash = null)
        {
            var p = new Pen(b, t);
            if (dash is not null) p.DashStyle = dash;
            p.Freeze();
            return p;
        }
        _bg = B("Bg"); _panel = B("Panel"); _waveBg = B("WaveBg"); _laneBg = B("LaneBg"); _text = B("Text"); _dim = B("TextDim");
        _selFill = B("SelectionFill"); _sel = B("Selection"); _cueBg = B("CueBg"); _cueCur = B("CueCurrent"); _cueSel = B("CueSelected");
        _review = B("Review"); _marker = B("MarkerBrush"); _hit = B("SearchHit"); _border = B("Border"); _accent = B("Accent");
        _cursorBrush = B("CursorLine"); _play = B("Playhead");
        var mc = Ui.Color("MarkerBrush");
        _regionFill = new SolidColorBrush(Color.FromArgb(0x1E, mc.R, mc.G, mc.B)); _regionFill.Freeze();
        _regionBand = new SolidColorBrush(Color.FromArgb(0x66, mc.R, mc.G, mc.B)); _regionBand.Freeze();
        var dc0 = Ui.Color("TextDim");
        _doneFill = new SolidColorBrush(Color.FromArgb(0x26, dc0.R, dc0.G, dc0.B)); _doneFill.Freeze();
        _doneBand = new SolidColorBrush(Color.FromArgb(0x55, dc0.R, dc0.G, dc0.B)); _doneBand.Freeze();
        _donePen = P(_dim, 1.2);
        _tickPen = P(_dim, 1); _cuePen = P(B("CueBorder"), 1); _cueSelPen = P(_sel, 2); _reviewPen = P(_review, 1.6, new DashStyle([3, 2], 0));
        _hitPen = P(_hit, 1.5); _hitActivePen = P(_hit, 3); _selPen = P(_sel, 2); _cursorPen = P(_cursorBrush, 1.2);
        _markerPen = P(_marker, 1.6); _splitPen = P(B("SplitLine"), 1, new DashStyle([2, 3], 0)); _borderPen = P(_border, 1);
        var wc = Ui.Color("Wave");
        var ac = Ui.Color("WaveAxis");
        _waveColor = 0xFF000000u | ((uint)wc.R << 16) | ((uint)wc.G << 8) | wc.B;
        _axisColor = 0xFF000000u | ((uint)ac.R << 16) | ((uint)ac.G << 8) | ac.B;
        _coreColor = CoreColorFor(wc);
        _themeVersion++;
        _textCache.Clear();
        InvalidateVisual();
        DrawOverlays();
    }

    // ---------- Отрисовка ----------

    private FormattedText Ft(string s, double size, Brush brush, bool bold = false) =>
        new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, bold ? _typefaceBold : _typeface, size, brush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

    private static double Snap(double x) => Math.Round(x) + 0.5;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        dc.DrawRectangle(_bg, null, new Rect(0, 0, w, h));
        var st = State;
        if (_doc is null || st is null || w < 10 || h < RulerH + MarkerH + 60) return;

        double subH = SubHeight;
        double waveTop = RulerH + MarkerH, subTop = Math.Max(waveTop + 40, h - subH), waveH = subTop - waveTop;
        subH = h - subTop;
        dc.DrawRectangle(_panel, null, new Rect(0, 0, w, waveTop));
        dc.DrawRectangle(_waveBg, null, new Rect(0, waveTop, w, waveH));
        dc.DrawRectangle(_laneBg, null, new Rect(0, subTop, w, subH));

        DrawRuler(dc, w);
        DrawWave(dc, st, w, waveTop, waveH);
        DrawSplits(dc, st, w, waveTop, waveH);
        if (!Compact)
        {
        DrawTracks(dc, st, w, h);
        DrawCues(dc, st, w, subTop, subH);
        dc.DrawLine(_borderPen, new Point(0, Snap(subTop) - 1), new Point(w, Snap(subTop) - 1));
        // ручка: за эту границу можно тянуть, меняя высоту волны и поля текста
        dc.DrawRoundedRectangle(_drag == Drag.Splitter ? _accent : _dim, null, new Rect(Math.Round(w / 2) - 24, Math.Round(subTop) - 3, 48, 5), 2.5, 2.5);
        }
        dc.DrawLine(_borderPen, new Point(0, Snap(waveTop) - 1), new Point(w, Snap(waveTop) - 1));

        if (HasSelection)
        {
            double x1 = Math.Max(-4, XOf(_selStart)), x2 = Math.Min(w + 4, XOf(_selEnd));
            if (x2 > x1)
            {
                dc.DrawRectangle(_selFill, null, new Rect(x1, waveTop, x2 - x1, h - waveTop));
                dc.DrawRectangle(_sel, null, new Rect(x1, RulerH - 5, x2 - x1, 5));
                foreach (double x in new[] { x1, x2 })
                {
                    dc.DrawLine(_selPen, new Point(Math.Round(x), RulerH - 5), new Point(Math.Round(x), h));
                    dc.DrawRectangle(_sel, null, new Rect(Math.Round(x) - 4, waveTop, 8, 12));
                }
            }
        }
        if (HasMarks)
        {
            double x1 = Math.Max(-4, XOf(_markIn)), x2 = Math.Min(w + 4, XOf(_markOut));
            if (x2 > x1)
            {
                dc.DrawRectangle(_selFill, null, new Rect(x1, waveTop, x2 - x1, h - waveTop));
                dc.DrawRectangle(_sel, null, new Rect(x1, RulerH - 5, x2 - x1, 5));
            }
        }
        DrawMark(dc, _markIn, false, w, h, waveTop);
        DrawMark(dc, _markOut, true, w, h, waveTop);
        if (_drag == Drag.ZoomRect && _moved)
        {
            double a = Math.Min(_downX, _lastX), b = Math.Max(_downX, _lastX);
            dc.DrawRectangle(null, _hitPen, new Rect(a, waveTop + 2, b - a, h - waveTop - 4));
        }

        double cx = XOf(_cursor);
        if (cx >= -1 && cx <= w + 1)
        {
            double x = Snap(cx);
            dc.DrawLine(_cursorPen, new Point(x, 6), new Point(x, h));
            var tri = new StreamGeometry();
            using (var g = tri.Open())
            {
                // «домик», за который курсор можно взять мышью
                g.BeginFigure(new Point(x - 7, 0), true, true);
                g.LineTo(new Point(x + 7, 0), true, false);
                g.LineTo(new Point(x + 7, 8), true, false);
                g.LineTo(new Point(x, 15), true, false);
                g.LineTo(new Point(x - 7, 8), true, false);
            }
            dc.DrawGeometry(_cursorBrush, null, tri);
        }
    }

    /// <summary>Метка отрезка: линия во всю высоту и флажок с подписью, обращённый внутрь отрезка.</summary>
    private void DrawMark(DrawingContext dc, long pos, bool end, double w, double h, double waveTop)
    {
        if (pos < 0) return;
        double mx = XOf(pos);
        if (mx < -2 || mx > w + 2) return;
        double x = Snap(mx);
        dc.DrawLine(_selPen, new Point(x, RulerH - 5), new Point(x, h));
        var ft = Ft(end ? "конец" : "начало", 11, _bg, true);
        double bw = ft.Width + 12, bx = end ? x - bw : x;
        dc.DrawRoundedRectangle(_sel, null, new Rect(bx, waveTop + 2, bw, 18), 4, 4);
        dc.DrawText(ft, new Point(bx + 6, waveTop + 3));
    }

    private void DrawRuler(DrawingContext dc, double w)
    {
        int rate = _doc!.SampleRate;
        double secPerPx = _fpp / rate;
        double[] steps = [0.001, 0.002, 0.005, 0.01, 0.02, 0.05, 0.1, 0.2, 0.5, 1, 2, 5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600];
        double step = steps.FirstOrDefault(s => s / secPerPx >= 96, 3600);
        double minor = step / 5;
        double t0 = Math.Floor(_scroll / rate / minor) * minor;
        double tEnd = Math.Min(Length / (double)rate, (_scroll + w * _fpp) / rate);
        for (int i = 0; ; i++)
        {
            double t = t0 + i * minor;
            if (t > tEnd + minor) break;
            if (t < 0) continue;
            double x = Snap(XOf(t * rate));
            bool major = Math.Abs(t / step - Math.Round(t / step)) < 1e-6;
            dc.DrawLine(_tickPen, new Point(x, major ? RulerH - 12 : RulerH - 6), new Point(x, RulerH - 1));
            if (major)
            {
                string label = ShortTime(Math.Floor(t + 1e-9));
                if (step < 1)
                {
                    int ms = (int)Math.Round((t - Math.Floor(t + 1e-9)) * 1000);
                    label += "." + ms.ToString("000")[..(step >= 0.1 ? 1 : step >= 0.01 ? 2 : 3)];
                }
                dc.DrawText(Ft(label, 11.5, _dim), new Point(x + 4, 3));
            }
        }
    }

    private static string ShortTime(double sec)
    {
        long t = (long)Math.Round(sec);
        return t >= 3600 ? $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 60}:{t % 60:00}";
    }

    private void DrawWave(DrawingContext dc, EditState st, double w, double top, double height)
    {
        var dpi = VisualTreeHelper.GetDpi(this);
        int pw = Math.Max(1, (int)Math.Round(w * dpi.DpiScaleX)), ph = Math.Max(1, (int)Math.Round(height * dpi.DpiScaleY));
        if (_bmp is null || _bmp.PixelWidth != pw || _bmp.PixelHeight != ph)
        {
            _bmp = new WriteableBitmap(pw, ph, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32, null);
            _px = new uint[pw * ph];
            _bmpKey = default;
        }
        var key = ((EditState?)st, _scroll, _fpp, pw, ph, EffectiveGain, _themeVersion);
        if (!key.Equals(_bmpKey))
        {
            WaveformRasterizer.Render(_px, pw, ph, st, _doc!.Pcm, _doc.Peaks, _scroll, _fpp / dpi.DpiScaleX, _waveColor, _axisColor, EffectiveGain, _coreColor);
            _bmp.WritePixels(new Int32Rect(0, 0, pw, ph), _px, pw * 4, 0);
            _bmpKey = key;
        }
        dc.DrawImage(_bmp, new Rect(0, top, pw / dpi.DpiScaleX, ph / dpi.DpiScaleY));
    }

    private void DrawSplits(DrawingContext dc, EditState st, double w, double top, double height)
    {
        int i = st.FindSegment((long)Math.Max(0, _scroll));
        if (i < 0) return;
        double lastX = -10;
        for (i++; i < st.Segments.Length; i++)
        {
            double x = XOf(st.SegmentOffset(i));
            if (x > w) break;
            if (x - lastX < 3) continue;
            lastX = x;
            dc.DrawLine(_splitPen, new Point(Snap(x), top), new Point(Snap(x), top + height));
        }
    }

    private void DrawTracks(DrawingContext dc, EditState st, double w, double h)
    {
        void Flag(double x, bool end, bool done)
        {
            dc.DrawLine(done ? _donePen : _markerPen, new Point(x, RulerH + 2), new Point(x, h));
            double d = end ? -1 : 1;
            var flag = new StreamGeometry();
            using (var g = flag.Open())
            {
                g.BeginFigure(new Point(x, RulerH + 3), true, true);
                g.LineTo(new Point(x + 11 * d, RulerH + 3), true, false);
                g.LineTo(new Point(x + 7.5 * d, RulerH + 8.5), true, false);
                g.LineTo(new Point(x + 11 * d, RulerH + 14), true, false);
                g.LineTo(new Point(x, RulerH + 14), true, false);
            }
            dc.DrawGeometry(done ? _dim : _marker, null, flag);
        }
        // следы экспортированных отрезков серые и лежат под новыми отрезками
        foreach (var t in st.GetTracks().OrderByDescending(t => t.Done))
        {
            bool dragging = _drag == Drag.Marker && t.MarkerId == _dragMarkerId;
            long start = dragging && !_dragMarkerEnd ? _dragMarkerPos : t.Start;
            long end = dragging && _dragMarkerEnd ? _dragMarkerPos : t.End;
            double x1 = XOf(start), x2 = XOf(end);
            if (x2 < -12 || x1 > w + 12) continue;
            double a = Math.Max(x1, -2), b = Math.Min(x2, w + 2);
            if (b > a)
            {
                dc.DrawRectangle(t.Done ? _doneFill : _regionFill, null, new Rect(a, RulerH + MarkerH, b - a, h - RulerH - MarkerH));
                dc.DrawRectangle(t.Done ? _doneBand : _regionBand, null, new Rect(a, RulerH + 2, b - a, MarkerH - 4));
            }
            if (x1 >= -12) Flag(Snap(x1), false, t.Done);
            if (x2 <= w + 12) Flag(Snap(x2), true, t.Done);
            double tx = Math.Max(x1, 0) + (x1 >= -12 ? 16 : 8);
            double avail = Math.Min(x2, w) - tx - 16;
            if (avail > 24)
            {
                var ft = Ft($"{(t.Done ? "✓ " : "")}{t.Index}. {t.Name}", 12, t.Done ? _dim : _text, true);
                ft.MaxTextWidth = avail;
                ft.MaxLineCount = 1;
                ft.Trimming = TextTrimming.CharacterEllipsis;
                dc.DrawText(ft, new Point(tx, RulerH + 3));
            }
        }
    }

    private void DrawCues(DrawingContext dc, EditState st, double w, double top, double height)
    {
        var tk = ((EditState?)st, _fpp, _subFont, _themeVersion);
        if (!tk.Equals(_textKey)) { _textCache.Clear(); _textKey = tk; }
        long from = (long)Math.Max(0, _scroll), to = (long)(_scroll + w * _fpp) + 1;
        long cur = _playPos >= 0 ? _playPos : _cursor;
        double boxTop = top + 5, boxH = height - 10;
        foreach (var c in st.CuesOverlapping(from, to))
        {
            double x1 = XOf(c.Start), x2 = XOf(c.End);
            double bw = Math.Max(1.5, x2 - x1 - 1);
            bool inSel = HasSelection && c.End > _selStart && c.Start < _selEnd;
            bool isCur = c.Start <= cur && cur < c.End;
            bool hit = SearchHits.Contains(c.Id);
            var fill = inSel ? _cueSel : isCur ? _cueCur : _cueBg;
            var pen = hit ? (ActiveHit == c.Id ? _hitActivePen : _hitPen) : c.NeedsReview ? _reviewPen : inSel ? _cueSelPen : _cuePen;
            if (bw < 20)
            {
                dc.DrawRectangle(hit ? _hit : c.NeedsReview ? _review : inSel ? _sel : _cuePen.Brush, null, new Rect(x1, boxTop, bw, boxH));
                continue;
            }
            var rect = new Rect(Math.Round(x1) + 0.5, Math.Round(boxTop) + 0.5, Math.Round(bw), Math.Round(boxH));
            dc.DrawRoundedRectangle(fill, pen, rect, 6, 6);
            // В узкой реплике отступы меньше, чтобы тексту досталось больше места.
            double pad = rect.Width < 80 ? 3 : 7;
            double tx = Math.Max(rect.X, 0) + pad;
            double avail = rect.Right - tx - (c.NeedsReview ? 20 : pad - 1);
            if (avail < 12) continue;
            int wKey = (int)avail;
            if (!_textCache.TryGetValue((c.Id, wKey), out var ft))
            {
                // Шрифт не меняется: слова переносятся вниз, по столбику реплики (длинное слово — по частям, без многоточия).
                double maxH = Math.Max(_subFont * 1.3, boxH - 6);
                ft = Ft(c.Text, _subFont, _text);
                ft.MaxTextWidth = avail;
                ft.Trimming = TextTrimming.None;
                if (ft.Height > maxH)
                {
                    // не помещается по высоте — показываем сколько влезает; поле текста можно растянуть за границу над ним
                    ft.MaxTextHeight = maxH;
                    ft.Trimming = TextTrimming.CharacterEllipsis;
                }
                if (_textCache.Count > 4000) _textCache.Clear();
                _textCache[(c.Id, wKey)] = ft;
            }
            dc.DrawText(ft, new Point(tx, rect.Y + 3));
            if (c.NeedsReview)
            {
                var badge = new Point(rect.Right - 12, rect.Y + 12);
                dc.DrawEllipse(_review, null, badge, 7.5, 7.5);
                var ex = Ft("!", 11.5, _bg, true);
                dc.DrawText(ex, new Point(badge.X - ex.Width / 2, badge.Y - ex.Height / 2));
            }
        }
    }

    private void DrawOverlays()
    {
        double h = Math.Max(10, ActualHeight);
        using (var dc = _playVisual.RenderOpen())
        {
            var pen = new Pen(_play, 2);
            pen.Freeze();
            dc.DrawLine(pen, new Point(0, 4), new Point(0, h));
            var tri = new StreamGeometry();
            using (var g = tri.Open())
            {
                g.BeginFigure(new Point(-7, 0), true, true);
                g.LineTo(new Point(7, 0), true, false);
                g.LineTo(new Point(0, 11), true, false);
            }
            dc.DrawGeometry(_play, null, tri);
        }
        using (var dc = _hoverVisual.RenderOpen())
        {
            var pen = new Pen(_review, 1.5) { DashStyle = new DashStyle([4, 3], 0) };
            pen.Freeze();
            dc.DrawLine(pen, new Point(0, RulerH), new Point(0, h));
        }
        UpdatePlayhead();
        SetHover(-1);
    }

    private void UpdatePlayhead()
    {
        double x = _playPos >= 0 ? XOf(_playPos) : -100;
        if (x < -20 || x > ActualWidth + 20) x = -100;
        _playVisual.Transform = new TranslateTransform(Math.Round(x), 0);
    }

    private void SetHover(double x) => _hoverVisual.Transform = new TranslateTransform(x < 0 ? -100 : Math.Round(x) + 0.5, 0);

    // ---------- Мышь ----------

    public TimelineHit HitTestAt(Point p)
    {
        var st = State!;
        double h = ActualHeight, subTop = Math.Max(RulerH + MarkerH + 40, h - SubHeight);
        var zone = p.Y < RulerH ? TimelineZone.Ruler : p.Y < RulerH + MarkerH ? TimelineZone.Markers : p.Y < subTop ? TimelineZone.Wave : TimelineZone.Subs;
        long f = FrameAt(p.X);
        Cue? cue = null;
        Marker? marker = null;
        if (zone == TimelineZone.Subs)
        {
            cue = st.CueAt(Math.Min(f, Math.Max(0, st.Length - 1)));
            if (cue is null)
            {
                // узкие реплики: допускаем промах в 3 пикселя
                long tol = (long)(3 * _fpp);
                cue = st.CuesOverlapping(Math.Max(0, f - tol), f + tol).FirstOrDefault();
            }
        }
        int edge = 0;
        if (zone == TimelineZone.Markers)
        {
            double best = 7;
            foreach (var m in st.Markers.Where(m => !m.Done)) // след экспорта не тянется: он показывает, что сохранено в файле
            {
                double d1 = Math.Abs(XOf(m.Pos) - p.X), d2 = Math.Abs(XOf(m.End) - p.X);
                if (d1 < best) { best = d1; marker = m; edge = 1; }
                if (d2 < best) { best = d2; marker = m; edge = 2; }
            }
            if (marker is null) marker = st.Markers.Where(m => m.Pos <= f && f < m.End).OrderBy(m => m.End - m.Pos).FirstOrDefault();
        }
        return new TimelineHit(zone, f, cue, marker, edge);
    }

    private bool NearEdge(double x, long frame) => Math.Abs(XOf(frame) - x) <= 5;

    /// <summary>Метка отрезка под мышью (ближайшая из двух); на флажок с подписью тоже можно нажать.</summary>
    private Drag? MarkAt(Point p, TimelineHit hit)
    {
        if (_tool != TimelineTool.Select || hit.Zone == TimelineZone.Ruler) return null;
        bool label = p.Y >= RulerH + MarkerH && p.Y <= RulerH + MarkerH + 21;
        double In(long frame, int side) // расстояние до линии; флажок обращён внутрь отрезка
        {
            if (frame < 0) return double.MaxValue;
            double d = p.X - XOf(frame);
            return Math.Abs(d) <= 5 || label && d * side is > 0 and < 46 ? Math.Abs(d) : double.MaxValue;
        }
        double a = In(_markIn, 1), b = In(_markOut, -1);
        return Math.Min(a, b) == double.MaxValue ? null : a <= b ? Drag.MarkIn : Drag.MarkOut;
    }

    /// <summary>
    /// Мышь на линии курсора (или воспроизведения), и её можно тащить. На линейке берётся с запасом — там «домик»;
    /// края выделения, метки и реплики под мышью важнее.
    /// </summary>
    private bool OnCursorLine(Point p, TimelineHit hit)
    {
        if (_tool != TimelineTool.Select || hit.Marker is not null || hit.Cue is not null) return false;
        bool ruler = hit.Zone == TimelineZone.Ruler;
        if (!ruler && HasSelection && (NearEdge(p.X, _selStart) || NearEdge(p.X, _selEnd))) return false;
        double reach = ruler ? 9 : 4;
        return Math.Abs(XOf(_cursor) - p.X) <= reach || (_playPos >= 0 && Math.Abs(XOf(_playPos) - p.X) <= reach);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        Focus();
        if (State is null) return;
        e.Handled = true;
        PointerDown(e.GetPosition(this), e.ClickCount);
    }

    // нажатие, движение и отпускание отделены от событий мыши, чтобы их выполнял и самотест (MainWindow.Dev.cs)
    private ModifierKeys Modifiers => ForcedModifiers ?? Keyboard.Modifiers;
    /// <summary>Самотест не должен зависеть от того, какие клавиши сейчас нажаты и где находится мышь пользователя.</summary>
    internal ModifierKeys? ForcedModifiers { get; set; }

    internal void PointerDown(Point p, int clicks)
    {
        var hit = HitTestAt(p);
        _downX = _lastX = p.X;
        _moved = false;

        if (!Compact && Math.Abs(p.Y - SubTop) <= 5)
        {
            if (clicks == 2) { UserSubHeight = -1; SubHeightChanged?.Invoke(); return; }
            _drag = Drag.Splitter;
            CaptureMouse();
            return;
        }

        // метки начала и конца можно взять мышью и передвинуть
        if (MarkAt(p, hit) is { } mark)
        {
            _drag = mark;
            _grab = XOf(mark == Drag.MarkIn ? _markIn : _markOut) - p.X;
            CaptureMouse();
            _autoScroll.Start();
            return;
        }

        if (!Modifiers.HasFlag(ModifierKeys.Shift) && OnCursorLine(p, hit))
        {
            _drag = Drag.Cursor;
            _anchor = hit.Frame;
            CaptureMouse();
            _autoScroll.Start();
            return;
        }

        if (Compact)
        {
            // выделять здесь нечего: нажатие ставит курсор, и его можно сразу вести дальше
            _drag = Drag.Cursor;
            _anchor = hit.Frame;
            SetCursor(hit.Frame, true, false);
            CaptureMouse();
            _autoScroll.Start();
            return;
        }

        if (hit.Zone == TimelineZone.Markers)
        {
            if (hit.Marker is not null)
            {
                if (clicks == 2) { TrackRenameRequested?.Invoke(hit.Marker.Id); return; }
                if (hit.MarkerEdge == 0) { RegionClicked?.Invoke(hit.Marker); return; }
                _drag = Drag.Marker;
                _dragMarkerId = hit.Marker.Id;
                _dragMarkerEnd = hit.MarkerEdge == 2;
                _dragMarkerPos = _dragMarkerEnd ? hit.Marker.End : hit.Marker.Pos;
                _grab = XOf(_dragMarkerPos) - p.X;
                CaptureMouse();
                return;
            }
        }
        if (hit.Zone == TimelineZone.Subs && hit.Cue is not null && _tool == TimelineTool.Select)
        {
            if (clicks == 2) { CueEditRequested?.Invoke(hit.Cue); return; }
            if (Modifiers.HasFlag(ModifierKeys.Control)) SetSelection(hit.Cue.Start, hit.Cue.End);
            else if (Modifiers.HasFlag(ModifierKeys.Shift)) SetSelection(Math.Min(HasSelection ? _selStart : _cursor, hit.Cue.Start), Math.Max(HasSelection ? _selEnd : _cursor, hit.Cue.End));
            else
            {
                SetCursor(hit.Cue.Start, true, false);
                UserSeek?.Invoke(hit.Cue.Start);
            }
            return;
        }
        if (_tool == TimelineTool.Scissors && hit.Zone != TimelineZone.Markers)
        {
            SplitRequested?.Invoke(hit.Frame);
            return;
        }
        if (_tool == TimelineTool.Zoom && hit.Zone != TimelineZone.Markers)
        {
            _drag = Drag.ZoomRect;
            CaptureMouse();
            return;
        }
        if (HasSelection && hit.Zone != TimelineZone.Ruler && NearEdge(p.X, _selStart)) { _drag = Drag.EdgeL; _anchor = _selEnd; _grab = XOf(_selStart) - p.X; }
        else if (HasSelection && hit.Zone != TimelineZone.Ruler && NearEdge(p.X, _selEnd)) { _drag = Drag.EdgeR; _anchor = _selStart; _grab = XOf(_selEnd) - p.X; }
        else if (Modifiers.HasFlag(ModifierKeys.Shift))
        {
            _anchor = HasSelection ? (Math.Abs(hit.Frame - _selStart) < Math.Abs(hit.Frame - _selEnd) ? _selEnd : _selStart) : _cursor;
            _drag = Drag.Select;
            _moved = true;
            SetSelection(_anchor, hit.Frame);
        }
        else
        {
            _drag = Drag.Select;
            _anchor = hit.Frame;
        }
        CaptureMouse();
        _autoScroll.Start();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (State is not null && ForcedModifiers is null) PointerMove(e.GetPosition(this));
    }

    internal void PointerMove(Point p)
    {
        _lastX = p.X;
        if (_drag == Drag.Splitter)
        {
            UserSubHeight = Math.Max(20, ActualHeight - p.Y);
            return;
        }
        if (_drag == Drag.None)
        {
            if (!Compact && Math.Abs(p.Y - SubTop) <= 5) { Cursor = Cursors.SizeNS; SetHover(-1); return; }
            if (_tool != TimelineTool.Select) Cursor = _tool == TimelineTool.Scissors ? Cursors.Cross : Cursors.Hand;
            if (_tool == TimelineTool.Scissors) SetHover(p.Y >= RulerH + MarkerH ? p.X : -1);
            if (_tool == TimelineTool.Select)
            {
                var hit = HitTestAt(p);
                if (MarkAt(p, hit) is not null) { Cursor = Cursors.SizeWE; return; }
                if (OnCursorLine(p, hit)) { Cursor = Cursors.SizeWE; return; }
                Cursor = hit.Zone == TimelineZone.Markers ? (hit.Marker is null ? Cursors.Arrow : hit.MarkerEdge != 0 ? Cursors.SizeWE : Cursors.Hand)
                    : HasSelection && hit.Zone != TimelineZone.Ruler && (NearEdge(p.X, _selStart) || NearEdge(p.X, _selEnd)) ? Cursors.SizeWE
                    : hit.Zone == TimelineZone.Subs && hit.Cue is not null ? Cursors.Hand : Cursors.IBeam;
            }
            return;
        }
        DragTo(p.X);
    }

    private void DragTo(double x)
    {
        if (Math.Abs(x - _downX) > 3) _moved = true;
        long f = FrameAt(Math.Clamp(x, 0, ActualWidth)), held = FrameAt(Math.Clamp(x, 0, ActualWidth) + _grab);
        switch (_drag)
        {
            case Drag.Select when _moved:
                SetSelection(_anchor, f);
                break;
            // щелчок рядом с краем его не сдвигает: край идёт за мышью только при протяжке
            case Drag.EdgeL when _moved:
            case Drag.EdgeR when _moved:
                SetSelection(_anchor, held);
                break;
            case Drag.Marker when _moved:
                _dragMarkerPos = held;
                InvalidateVisual();
                break;
            case Drag.ZoomRect:
                InvalidateVisual();
                break;
            case Drag.MarkIn when _moved:
                _markIn = _markOut < 0 ? held : Math.Clamp(held, 0, Math.Max(0, _markOut - MinMarked));
                InvalidateVisual();
                MarkMoved?.Invoke(_markIn);
                break;
            case Drag.MarkOut when _moved:
                _markOut = Math.Clamp(held, Math.Min(Length, _markIn + MinMarked), Length);
                InvalidateVisual();
                MarkMoved?.Invoke(_markOut);
                break;
            case Drag.Cursor when _moved:
                SetCursor(f, true, false);
                break;
        }
    }

    /// <summary>Короче этого отрезок между метками не бывает.</summary>
    private long MinMarked => (_doc?.SampleRate ?? 44100) / 5;

    /// <summary>Метку начала или конца передвигают мышью.</summary>
    public event Action<long>? MarkMoved;
    /// <summary>Метку отпустили на новом месте.</summary>
    public event Action? MarkDropped;

    private void AutoScrollTick()
    {
        if (_drag is Drag.None or Drag.ZoomRect or Drag.Splitter) { _autoScroll.Stop(); return; }
        if (_lastX < 0) { ScrollBy(Math.Max(-60, _lastX * 0.5)); DragTo(_lastX); }
        else if (_lastX > ActualWidth) { ScrollBy(Math.Min(60, (_lastX - ActualWidth) * 0.5)); DragTo(_lastX); }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        PointerUp(e.GetPosition(this));
    }

    internal void PointerUp(Point p)
    {
        var drag = _drag;
        _drag = Drag.None;
        _autoScroll.Stop();
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (State is null) return;
        switch (drag)
        {
            case Drag.Splitter:
                _subUser = SubHeight;
                InvalidateVisual();
                SubHeightChanged?.Invoke();
                break;
            case Drag.Cursor when _moved:
                UserSeek?.Invoke(_cursor); // если звук играет, он продолжится с нового места
                break;
            case Drag.Cursor:
            case Drag.Select when !_moved:
                SetCursor(_anchor, true, false);
                UserSeek?.Invoke(_anchor);
                break;
            case Drag.Select or Drag.EdgeL or Drag.EdgeR:
                if (HasSelection) break;
                SetCursor(_anchor, true, false); // рука дрогнула, но выделения не вышло — это обычный щелчок
                UserSeek?.Invoke(_anchor);
                break;
            case Drag.MarkIn or Drag.MarkOut:
                if (_moved) MarkDropped?.Invoke();
                break;
            case Drag.Marker:
                if (_moved) MarkerMoved?.Invoke(_dragMarkerId, _dragMarkerEnd, _dragMarkerPos);
                InvalidateVisual();
                break;
            case Drag.ZoomRect:
                if (_moved) ZoomToRange(FrameAt(Math.Min(_downX, p.X)), FrameAt(Math.Max(_downX, p.X)));
                else ZoomAt(Modifiers.HasFlag(ModifierKeys.Alt) || Modifiers.HasFlag(ModifierKeys.Shift) ? 0.5 : 2, p.X);
                InvalidateVisual();
                break;
        }
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        if (State is null) return;
        Focus();
        var p = e.GetPosition(this);
        if (_tool == TimelineTool.Zoom && p.Y >= RulerH + MarkerH) { ZoomAt(0.5, p.X); e.Handled = true; return; }
        ContextRequested?.Invoke(HitTestAt(p));
        e.Handled = true;
    }

    protected override void OnMouseLeave(MouseEventArgs e) => SetHover(-1);

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (State is null) return;
        var p = e.GetPosition(this);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) ZoomAt(e.Delta > 0 ? 1.3 : 1 / 1.3, p.X);
        else if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) VerticalGain = _gain * (e.Delta > 0 ? 1.25 : 0.8);
        else ScrollBy(-Math.Sign(e.Delta) * ActualWidth * 0.12);
        e.Handled = true;
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        _bmp = null;
        _textCache.Clear();
        InvalidateVisual();
    }
}
