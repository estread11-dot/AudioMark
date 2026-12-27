using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Календарь выпусков: месяцы подряд, дни с отрезками — в кружках с числом отрезков. Щелчок по дню выбирает выпуск.</summary>
public sealed class CalendarView : DockPanel
{
    private const string DayTemplate =
        "<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml' TargetType='Button'>" +
        "<Grid><Ellipse x:Name='Ring' Margin='-3' StrokeThickness='2.5' Stroke='{DynamicResource Text}' Visibility='Collapsed'/>" +
        "<Ellipse x:Name='Dot' Fill='{DynamicResource Accent}'/><ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Grid>" +
        "<ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Dot' Property='Fill' Value='{DynamicResource AccentHover}'/></Trigger>" +
        "<Trigger Property='IsDefaulted' Value='True'/><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Ring' Property='Visibility' Value='Visible'/></Trigger>" +
        "<Trigger Property='Tag' Value='on'><Setter TargetName='Ring' Property='Visibility' Value='Visible'/></Trigger></ControlTemplate.Triggers></ControlTemplate>";
    private static readonly string[] Week = ["пн", "вт", "ср", "чт", "пт", "сб", "вс"];

    private readonly StackPanel _months = new() { Margin = new Thickness(0, 0, 8, 8) };
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

    /// <summary>Выбран день выпуска.</summary>
    public event Action<DateOnly>? Picked;
    public event Action? Closed;

    public CalendarView()
    {
        var head = new DockPanel { Margin = new Thickness(0, 0, 6, 6) };
        var close = new Button { Style = (Style)Application.Current.FindResource("ToolBtn"), Content = Icons.Make("close", 15), Width = 30, Height = 28, ToolTip = "Вернуться к списку (Esc)" };
        System.Windows.Automation.AutomationProperties.SetName(close, "Закрыть календарь");
        close.Click += (_, _) => Closed?.Invoke();
        head.Children.Add(close.Dock(Dock.Right));
        var title = Ui.Text("ВЫПУСКИ ПО ДНЯМ", 12, false, true);
        title.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        head.Children.Add(title);
        Children.Add(head.Dock(Dock.Top));

        var week = Row(28);
        for (int i = 0; i < 7; i++) week.Children.Add(Center(Ui.Text(Week[i], 12, true)).At(0, i));
        var line = new Border { BorderThickness = new Thickness(0, 0, 0, 1), Child = week, Margin = new Thickness(0, 0, 8, 0) };
        line.SetResourceReference(Border.BorderBrushProperty, "Border");
        Children.Add(line.Dock(Dock.Top));
        _scroll.Content = _months;
        Children.Add(_scroll);
    }

    internal void Pick(DateOnly day) => Picked?.Invoke(day);

    private static Grid Row(double height)
    {
        var g = new Grid { Height = height };
        for (int i = 0; i < 7; i++) g.ColumnDefinitions.Add(new ColumnDefinition());
        return g;
    }

    private static TextBlock Center(TextBlock t)
    {
        t.HorizontalAlignment = HorizontalAlignment.Center;
        return t;
    }

    /// <summary>Показывает месяцы с выпусками и прокручивает к выбранному дню, а без него — к последнему месяцу.</summary>
    public void Show(IEnumerable<TrackItem> tracks, DateOnly? selected)
    {
        var days = ReleaseCalendar.Days(tracks);
        _months.Children.Clear();
        if (days.Count == 0) { _months.Children.Add(Ui.Text("Отрезков пока нет.", 13, true).Margin(4, 14, 4, 0)); return; }
        FrameworkElement? target = null;
        foreach (var month in ReleaseCalendar.Months(days.Keys))
        {
            var block = new StackPanel();
            block.Children.Add(Center(Ui.Text(ReleaseDate.MonthTitle(month), 15, false, true)).Margin(0, 14, 0, 6));
            int offset = ReleaseCalendar.Offset(month), count = DateTime.DaysInMonth(month.Year, month.Month);
            Grid? row = null;
            for (int day = 1; day <= count; day++)
            {
                int cell = offset + day - 1;
                if (row is null || cell % 7 == 0) block.Children.Add(row = Row(46));
                var date = new DateOnly(month.Year, month.Month, day);
                row.Children.Add(Cell(date, days.GetValueOrDefault(date), date == selected).At(0, cell % 7));
            }
            _months.Children.Add(block);
            if (target is null || selected is null || month <= selected) target = block;
        }
        UpdateLayout();
        if (target is not null) _scroll.ScrollToVerticalOffset(target.TranslatePoint(new Point(0, 0), _months).Y);
    }

    private FrameworkElement Cell(DateOnly date, int tracks, bool selected)
    {
        if (tracks == 0) return Center(Ui.Text(date.Day.ToString(), 14));
        var number = Ui.Text(date.Day.ToString(), 14, false, true);
        number.SetResourceReference(TextBlock.ForegroundProperty, "AccentText");
        string tip = $"{ReleaseDate.DayTitle(date)}: отрезков — {tracks}";
        var b = new Button { Template = (ControlTemplate)XamlReader.Parse(DayTemplate), Content = number, Width = 37, Height = 37, Tag = selected ? "on" : null, ToolTip = tip, Cursor = System.Windows.Input.Cursors.Hand };
        System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => Picked?.Invoke(date);
        var count = Ui.Text(tracks.ToString(), 10.5, false, true);
        count.SetResourceReference(TextBlock.ForegroundProperty, "Bg");
        var badge = new Border
        {
            Child = Center(count), MinWidth = 17, Height = 17, CornerRadius = new CornerRadius(8.5), Padding = new Thickness(4, 0, 4, 0), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(30, 1, 0, 0)
        };
        badge.SetResourceReference(Border.BackgroundProperty, "Selection");
        var g = new Grid();
        g.Children.Add(b);
        g.Children.Add(badge);
        return g;
    }
}
