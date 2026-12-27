using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AudioMark.App;

/// <summary>Пиктограммы приложения (контурные, сетка 24×24).</summary>
public static class Icons
{
    private static readonly Dictionary<string, (string Data, bool Fill)> Map = new()
    {
        ["open"] = ("M3,7 V18 a1,1 0 0 0 1,1 H20 a1,1 0 0 0 1,-1 V9 a1,1 0 0 0 -1,-1 H12 L10,5.5 H4 a1,1 0 0 0 -1,1 Z", false),
        ["link"] = ("M10,14 a4,4 0 0 0 5.7,0 l3,-3 a4,4 0 0 0 -5.7,-5.7 l-1,1 M14,10 a4,4 0 0 0 -5.7,0 l-3,3 a4,4 0 0 0 5.7,5.7 l1,-1", false),
        ["save"] = ("M5,4 H16 L20,8 V19 a1,1 0 0 1 -1,1 H5 a1,1 0 0 1 -1,-1 V5 a1,1 0 0 1 1,-1 Z M8,4 V9 H15 V4 M8,20 V14 H16 V20", false),
        ["undo"] = ("M8,5 L4,9 L8,13 M4,9 H15 a5,5 0 0 1 0,10 H10", false),
        ["redo"] = ("M16,5 L20,9 L16,13 M20,9 H9 a5,5 0 0 0 0,10 H14", false),
        ["select"] = ("M12,4 V20 M9,4 H15 M9,20 H15", false),
        ["scissors"] = ("M3.5,6 a2.5,2.5 0 1 0 5,0 a2.5,2.5 0 1 0 -5,0 M3.5,18 a2.5,2.5 0 1 0 5,0 a2.5,2.5 0 1 0 -5,0 M8,7.6 L20,17 M8,16.4 L20,7", false),
        ["zoom"] = ("M4.5,10.5 a6,6 0 1 0 12,0 a6,6 0 1 0 -12,0 M15,15 L20,20", false),
        ["zoomin"] = ("M4.5,10.5 a6,6 0 1 0 12,0 a6,6 0 1 0 -12,0 M15,15 L20,20 M8,10.5 H13 M10.5,8 V13", false),
        ["zoomout"] = ("M4.5,10.5 a6,6 0 1 0 12,0 a6,6 0 1 0 -12,0 M15,15 L20,20 M8,10.5 H13", false),
        ["fitsel"] = ("M4,8 V5 H7 M17,5 H20 V8 M20,16 V19 H17 M7,19 H4 V16 M9,9 H15 V15 H9 Z", false),
        ["fitall"] = ("M3,12 H21 M6.5,8.5 L3,12 L6.5,15.5 M17.5,8.5 L21,12 L17.5,15.5 M3,5 V19 M21,5 V19", false),
        ["cut"] = ("M4,6 H20 V18 H4 Z M9.5,9.5 L14.5,14.5 M14.5,9.5 L9.5,14.5", false),
        ["copy"] = ("M9,9 H19 V20 H9 Z M5,15 V4 H15", false),
        ["paste"] = ("M8,5 H6 a1,1 0 0 0 -1,1 V19 a1,1 0 0 0 1,1 H18 a1,1 0 0 0 1,-1 V6 a1,1 0 0 0 -1,-1 H16 M9,3.5 H15 V7 H9 Z", false),
        ["delete"] = ("M5,7 H19 M10,7 V4 H14 V7 M7,7 L8,20 H16 L17,7 M10.5,10.5 V16.5 M13.5,10.5 V16.5", false),
        ["split"] = ("M12,3 V21 M8,8.5 L4.5,12 L8,15.5 M16,8.5 L19.5,12 L16,15.5", false),
        ["marker"] = ("M6,21 V4 M6,5 H18 L15,9 L18,13 H6", false),
        ["flagin"] = ("M5,21 V4 M5,5 H18 L15,9 L18,13 H5 M9,18.5 H19 M16.5,16 L19,18.5 L16.5,21", false),
        ["flagout"] = ("M19,21 V4 M19,5 H6 L9,9 L6,13 H19 M15,18.5 H5 M7.5,16 L5,18.5 L7.5,21", false),
        ["flagoff"] = ("M6,21 V4 M6,5 H18 L15,9 L18,13 H6 M12,15.5 L18,21.5 M18,15.5 L12,21.5", false),
        ["savefrag"] = ("M12,4 V15 M8,11 L12,15 L16,11 M5,19 H19", false),
        ["cutsave"] = ("M12,3 V12 M8.5,8.5 L12,12 L15.5,8.5 M4,16 H9 M15,16 H20 M4,20 H20 M9,14 V18 M15,14 V18", false),
        ["export"] = ("M12,15 V4 M8,8 L12,4 L16,8 M5,13 V19 H19 V13", false),
        ["play"] = ("M7,4 L20,12 L7,20 Z", true),
        ["pause"] = ("M6,4 H10 V20 H6 Z M14,4 H18 V20 H14 Z", true),
        ["prev"] = ("M5,5.5 H6.8 V18.5 H5 Z M19,5.5 L9.5,12 L19,18.5 Z", true),
        ["next"] = ("M17.2,5.5 H19 V18.5 H17.2 Z M5,5.5 L14.5,12 L5,18.5 Z", true),
        ["left"] = ("M14.5,6 L8.5,12 L14.5,18", false),
        ["right"] = ("M9.5,6 L15.5,12 L9.5,18", false),
        ["stop"] = ("M6,6 H18 V18 H6 Z", true),
        ["loop"] = ("M17,3 L20,6 L17,9 M4,11 V9 a3,3 0 0 1 3,-3 H20 M7,21 L4,18 L7,15 M20,13 V15 a3,3 0 0 1 -3,3 H4", false),
        ["playsel"] = ("M4,5 V19 M20,5 V19 M9,8 L16,12 L9,16 Z", false),
        ["effects"] = ("M4,7 H14 M18,7 H20 M16,5 V9 M4,12 H6 M10,12 H20 M8,10 V14 M4,17 H12 M16,17 H20 M14,15 V19", false),
        ["tracks"] = ("M4,6 H20 M4,12 H20 M4,18 H20", false),
        ["edit"] = ("M4,20 L5,16 L16,5 L19,8 L8,19 Z", false),
        ["warning"] = ("M12,4 L21,20 H3 Z M12,10 V15 M12,17.4 V17.6", false),
        ["subs"] = ("M4,6 H20 V18 H4 Z M7,11 H12 M14,11 H17 M7,14.5 H10 M12,14.5 H17", false),
        ["volume"] = ("M4,10 V14 H7 L12,18 V6 L7,10 Z M15,9 a4,4 0 0 1 0,6 M17.5,6.5 a7.5,7.5 0 0 1 0,11", false),
        ["close"] = ("M6,6 L18,18 M18,6 L6,18", false),
        ["info"] = ("M3,12 a9,9 0 1 0 18,0 a9,9 0 1 0 -18,0 M12,11 V17 M12,7.4 V7.6", false),
        ["gear"] = ("M19.4,13 a7.6,7.6 0 0 0 0,-2 L21.4,9.4 19.4,6 17,7 a7.5,7.5 0 0 0 -1.7,-1 L15,3.5 H9 L8.7,6 A7.5,7.5 0 0 0 7,7 L4.6,6 2.6,9.4 4.6,11 a7.6,7.6 0 0 0 0,2 L2.6,14.6 4.6,18 7,17 a7.5,7.5 0 0 0 1.7,1 L9,20.5 H15 L15.3,18 A7.5,7.5 0 0 0 17,17 L19.4,18 21.4,14.6 Z M9,12 a3,3 0 1 0 6,0 a3,3 0 1 0 -6,0", false),
        ["send"] = ("M21,3.5 L3,10.5 L9.5,13.5 L21,3.5 L13,20.5 L9.5,13.5", false),
        ["calendar"] = ("M4,6 H20 V20 H4 Z M4,10.5 H20 M8,3.5 V7.5 M16,3.5 V7.5 M8,14 H10 M14,14 H16 M8,17 H10", false),
        ["cloud"] = ("M7,18.5 H17.5 a4,4 0 0 0 0.6,-7.96 a6,6 0 0 0 -11.6,-1.5 A4.75,4.75 0 0 0 7,18.5 Z", false),
    };

    public static FrameworkElement Make(string key, double size = 20)
    {
        var (data, fill) = Map[key];
        var path = new Path
        {
            Data = Geometry.Parse(data),
            StrokeThickness = 1.7,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Width = 24,
            Height = 24,
            IsHitTestVisible = false
        };
        var binding = new Binding { Path = new PropertyPath(System.Windows.Documents.TextElement.ForegroundProperty), RelativeSource = RelativeSource.Self };
        path.SetBinding(Shape.StrokeProperty, binding);
        if (fill) path.SetBinding(Shape.FillProperty, binding);
        return new Viewbox { Width = size, Height = size, Child = path, IsHitTestVisible = false };
    }
}

/// <summary>Мелкие помощники для построения диалогов в коде.</summary>
public static class Ui
{
    public static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
    public static Color Color(string key) => ((SolidColorBrush)Application.Current.FindResource(key)).Color;

    public static TextBlock Text(string text, double size = 13.5, bool dim = false, bool bold = false, bool wrap = true)
    {
        var t = new TextBlock { Text = text, FontSize = size, TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center };
        if (dim) t.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        if (bold) t.FontWeight = FontWeights.SemiBold;
        return t;
    }

    public static TextBlock Header(string text)
    {
        var t = Text(text, 12, false, true);
        t.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        t.Margin = new Thickness(0, 14, 0, 6);
        t.Text = text.ToUpperInvariant();
        return t;
    }

    public static Button Button(string text, Action onClick, bool accent = false, string? icon = null)
    {
        var b = new Button { Margin = new Thickness(6, 0, 0, 0) };
        if (icon is null) b.Content = text;
        else
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(Icons.Make(icon, 16));
            sp.Children.Add(new TextBlock { Text = text, Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
            b.Content = sp;
        }
        if (accent) b.Style = (Style)Application.Current.FindResource("AccentButton");
        b.Click += (_, _) => onClick();
        return b;
    }

    public static T Margin<T>(this T el, double l, double t, double r, double b) where T : FrameworkElement
    {
        el.Margin = new Thickness(l, t, r, b);
        return el;
    }

    public static T Dock<T>(this T el, Dock dock) where T : UIElement
    {
        DockPanel.SetDock(el, dock);
        return el;
    }

    public static T At<T>(this T el, int row, int col, int colSpan = 1) where T : UIElement
    {
        Grid.SetRow(el, row);
        Grid.SetColumn(el, col);
        if (colSpan > 1) Grid.SetColumnSpan(el, colSpan);
        return el;
    }

    /// <summary>Строка «подпись — элемент».</summary>
    public static Grid Row(string label, FrameworkElement control, double labelWidth = 150)
    {
        var g = new Grid { Margin = new Thickness(0, 4, 0, 4) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(labelWidth) });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(Text(label, 13.5, true));
        g.Children.Add(control.At(0, 1));
        return g;
    }

    /// <summary>Поле с путём к папке и кнопкой «Обзор».</summary>
    public static (Grid Panel, TextBox Box) FolderPicker(string initial, Window owner)
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var box = new TextBox { Text = initial };
        g.Children.Add(box);
        g.Children.Add(Button("Обзор…", () =>
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Выберите папку" };
            if (System.IO.Directory.Exists(box.Text)) dlg.InitialDirectory = box.Text;
            if (dlg.ShowDialog(owner) == true) box.Text = dlg.FolderName;
        }).At(0, 1));
        return (g, box);
    }

    public static string Size(long bytes) =>
        bytes >= 1L << 30 ? $"{bytes / 1073741824.0:0.0} ГБ" : bytes >= 1048576 ? $"{bytes / 1048576.0:0.0} МБ" : $"{Math.Max(1, bytes / 1024)} КБ";

    // ----- Тёмная рамка окна под цвет темы (Windows 11) -----
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void ApplyChrome(Window w)
    {
        var hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var bg = Color("Panel");
            int on = (bg.R * 299 + bg.G * 587 + bg.B * 114) / 1000 < 128 ? 1 : 0;
            DwmSetWindowAttribute(hwnd, 20, ref on, 4); // тёмный или светлый режим заголовка
            int caption = bg.R | (bg.G << 8) | (bg.B << 16);
            DwmSetWindowAttribute(hwnd, 35, ref caption, 4); // цвет заголовка
            var fg = Color("Text");
            int text = fg.R | (fg.G << 8) | (fg.B << 16);
            DwmSetWindowAttribute(hwnd, 36, ref text, 4); // цвет текста заголовка
            var bd = Color("Border");
            int border = bd.R | (bd.G << 8) | (bd.B << 16);
            DwmSetWindowAttribute(hwnd, 34, ref border, 4); // цвет рамки
        }
        catch { /* старая версия Windows — остаётся стандартная рамка */ }
    }
}

/// <summary>Базовое окно диалога в стиле приложения.</summary>
public class ThemedWindow : Window
{
    public ThemedWindow()
    {
        SetResourceReference(BackgroundProperty, "Bg");
        SetResourceReference(ForegroundProperty, "Text");
        FontFamily = (FontFamily)Application.Current.FindResource("UiFont");
        FontSize = 13.5;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);
        try { Icon = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/AudioMark.ico")); } catch { /* без иконки */ }
        SourceInitialized += (_, _) => Ui.ApplyChrome(this);
        App.ThemeChanged += OnTheme;
        Closed += (_, _) => App.ThemeChanged -= OnTheme;
    }

    private void OnTheme() => Ui.ApplyChrome(this);

    protected void SetupDialog(Window? owner, string title, double width)
    {
        Title = title;
        Width = width;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = owner is not { IsVisible: true }; // окно без главного иначе нельзя найти, если его закрыли другие окна
        if (owner is not null && owner.IsVisible)
        {
            Owner = owner;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        PreviewKeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) { e.Handled = true; Close(); } };
    }

    /// <summary>Стандартная компоновка: содержимое + нижняя панель кнопок.</summary>
    protected void SetBody(UIElement content, params Button[] buttons)
    {
        var dock = new DockPanel { Margin = new Thickness(22, 16, 22, 18) };
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        foreach (var b in buttons) bar.Children.Add(b);
        dock.Children.Add(bar.Dock(System.Windows.Controls.Dock.Bottom));
        dock.Children.Add(content);
        Content = dock;
    }
}

public static class Dialogs
{
    private sealed class MessageWindow : ThemedWindow
    {
        public int Result = -1;

        public MessageWindow(Window? owner, string title, string message, string icon, string iconBrush, string[] buttons, int accentIndex)
        {
            SetupDialog(owner, title, 500);
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var ic = new ContentControl { Content = Icons.Make(icon, 34), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 16, 0), Focusable = false };
            ic.SetResourceReference(ForegroundProperty, iconBrush);
            g.Children.Add(ic);
            var tb = new TextBox
            {
                Text = message, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, BorderThickness = new Thickness(0),
                Background = Brushes.Transparent, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                Padding = new Thickness(0), FontSize = 14, VerticalContentAlignment = VerticalAlignment.Top
            };
            tb.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse(
                "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='TextBox'><ScrollViewer x:Name='PART_ContentHost'/></ControlTemplate>");
            g.Children.Add(tb.At(0, 1));
            var btns = buttons.Select((b, i) => Ui.Button(b, () => { Result = i; Close(); }, i == accentIndex)).ToArray();
            SetBody(g, btns);
            Loaded += (_, _) => btns[Math.Clamp(accentIndex, 0, btns.Length - 1)].Focus();
        }
    }

    private static int Show(Window? owner, string title, string message, string icon, string brush, string[] buttons, int accent)
    {
        var w = new MessageWindow(owner, title, message, icon, brush, buttons, accent);
        w.ShowDialog();
        return w.Result;
    }

    public static void Info(Window? owner, string title, string message) => Show(owner, title, message, "info", "Selection", ["Понятно"], 0);
    public static void Error(Window? owner, string title, string message) => Show(owner, title, message, "warning", "Review", ["Закрыть"], 0);
    public static bool Confirm(Window? owner, string title, string message, string yes = "Да", string no = "Отмена") =>
        Show(owner, title, message, "info", "MarkerBrush", [yes, no], 0) == 0;

    /// <summary>0 — первый вариант, 1 — второй, -1 или 2 — отмена.</summary>
    public static int Choose(Window? owner, string title, string message, string a, string b, string cancel = "Отмена") =>
        Show(owner, title, message, "info", "MarkerBrush", [a, b, cancel], 0);

    private sealed class InputWindow : ThemedWindow
    {
        public string? Value;

        public InputWindow(Window? owner, string title, string label, string initial)
        {
            SetupDialog(owner, title, 460);
            var sp = new StackPanel();
            sp.Children.Add(Ui.Text(label, 13.5, true).Margin(0, 0, 0, 8));
            var box = new TextBox { Text = initial };
            sp.Children.Add(box);
            var ok = Ui.Button("Готово", () => { Value = box.Text.Trim(); Close(); }, true);
            ok.IsDefault = true;
            SetBody(sp, ok, Ui.Button("Отмена", Close));
            Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        }
    }

    public static string? Input(Window? owner, string title, string label, string initial)
    {
        var w = new InputWindow(owner, title, label, initial);
        w.ShowDialog();
        return string.IsNullOrWhiteSpace(w.Value) ? null : w.Value;
    }
}
