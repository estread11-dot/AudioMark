using System.Windows;
using System.Windows.Controls;

namespace AudioMark.App;

/// <summary>Окно «Настройки» плеера.</summary>
public sealed class SettingsDialog : ThemedWindow
{
    public SettingsDialog(PlayerWindow owner)
    {
        SetupDialog(owner, "Настройки", 560);
        var body = new StackPanel();

        body.Children.Add(Ui.Header("Вид кнопок"));
        foreach (var (key, title, hint) in App.Looks)
        {
            var label = new TextBlock();
            label.Inlines.Add(title);
            var note = new System.Windows.Documents.Run(" — " + hint);
            note.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "TextDim");
            label.Inlines.Add(note);
            var radio = new RadioButton { Content = label, GroupName = "look", IsChecked = App.Settings.Look == key, Margin = new Thickness(0, 3, 0, 3) };
            radio.Checked += (_, _) =>
            {
                App.ApplyLook(key);
                owner.ApplyLook(); // меняется сразу, окно плеера видно за настройками
                App.Settings.Save();
            };
            body.Children.Add(radio);
        }

        body.Children.Add(Ui.Header("Файлы"));
        var open = new CheckBox { Content = "Открывать файлы .amtrack двойным щелчком", IsChecked = App.Settings.OpenTrackFiles };
        open.Click += (_, _) =>
        {
            App.Settings.OpenTrackFiles = open.IsChecked == true;
            App.Settings.Save();
            if (!App.Settings.Transient) TrackFileType.Apply(App.Settings.OpenTrackFiles);
        };
        body.Children.Add(open);
        body.Children.Add(Ui.Text("Значок у этих файлов есть всегда. Пока галочка снята, они открываются только из самого плеера.", 12.5, true).Margin(28, 4, 0, 0));
        SetBody(body, Ui.Button("Готово", Close, true));
    }
}
