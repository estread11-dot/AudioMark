using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Редактор текста участка: реплики списком, у каждой — прослушивание и правка на месте.</summary>
public sealed class TextEditorDialog : ThemedWindow
{
    private readonly List<(Cue Cue, TextBox Box)> _rows = new();
    public Dictionary<int, string>? Result { get; private set; }

    public TextEditorDialog(Window owner, Document doc, long a, long b, Action<long, long> playRange, Action stop)
    {
        SetupDialog(owner, "Текст участка", 860);
        SizeToContent = SizeToContent.Manual;
        Height = Math.Min(760, SystemParameters.WorkArea.Height - 80);
        ResizeMode = ResizeMode.CanResize;
        MinWidth = 600;
        MinHeight = 360;
        var cues = doc.State.CuesOverlapping(a, b).ToList();
        var list = new StackPanel();
        foreach (var cue in cues)
        {
            var c = cue;
            var g = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(108) });
            g.ColumnDefinitions.Add(new ColumnDefinition());
            var play = new Button { Style = (Style)FindResource("ToolBtn"), Width = 34, Height = 32, Content = Icons.Make("play", 14), ToolTip = "Прослушать эту реплику", VerticalAlignment = VerticalAlignment.Top };
            var box = new TextBox { Text = c.Text, TextWrapping = TextWrapping.Wrap, FontSize = App.Settings.SubtitleFontSize + 1, VerticalContentAlignment = VerticalAlignment.Top };
            play.Click += (_, _) => { playRange(c.Start, c.End); };
            box.GotKeyboardFocus += (_, _) => _focused = c;
            var time = Ui.Text(TimeFmt.Hms(doc.ToSec(c.Start)) + (c.NeedsReview ? "\n⚠ проверить" : ""), 12.5, true);
            time.FontFamily = (FontFamily)FindResource("MonoFont");
            time.VerticalAlignment = VerticalAlignment.Top;
            time.Margin = new Thickness(6, 8, 0, 0);
            if (c.NeedsReview) time.SetResourceReference(TextBlock.ForegroundProperty, "Review");
            g.Children.Add(play);
            g.Children.Add(time.At(0, 1));
            g.Children.Add(box.At(0, 2));
            list.Children.Add(g);
            _rows.Add((c, box));
        }
        var dock = new DockPanel();
        var head = Ui.Text(cues.Count == 0
            ? "На этом участке нет субтитров."
            : $"Участок {TimeFmt.Hms(doc.ToSec(a))} – {TimeFmt.Hms(doc.ToSec(b))}, реплик: {cues.Count}. Прослушайте реплику (кнопка слева или F5 в поле текста) и исправьте ошибки. " +
              "Таймкоды не меняются; все правки сохраняются одной операцией и отменяются одним Ctrl+Z.", 12.5, true).Margin(0, 0, 0, 10);
        dock.Children.Add(head.Dock(Dock.Top));
        dock.Children.Add(new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) });
        var ok = Ui.Button("Сохранить текст", () =>
        {
            Result = _rows.Where(r => r.Box.Text.Trim().Length > 0 && r.Box.Text.Trim() != r.Cue.Text).ToDictionary(r => r.Cue.Id, r => r.Box.Text.Trim());
            Close();
        }, true);
        SetBody(dock, Ui.Button("Стоп", stop, false, "stop"), ok, Ui.Button("Отмена", Close));
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.F5 && _focused is not null) { playRange(_focused.Start, _focused.End); e.Handled = true; }
        };
        Closed += (_, _) => stop();
    }

    private Cue? _focused;
}
