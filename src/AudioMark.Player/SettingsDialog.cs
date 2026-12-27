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
        var open = new CheckBox { Content = "Открывать файлы .amtrack в плеере", IsChecked = App.Settings.OpenTrackFiles };
        open.Click += (_, _) =>
        {
            App.Settings.OpenTrackFiles = open.IsChecked == true;
            App.Settings.Save();
            if (!App.Settings.Transient) TrackFileType.ApplyPlayer(App.Settings.OpenTrackFiles);
        };
        body.Children.Add(open);
        body.Children.Add(Ui.Text("Двойной щелчок по файлу запускает плеер. Если на компьютере есть редактор AudioMark, двойной щелчок открывает файл в нём, а плеер остаётся в меню правой кнопки: «Прослушать в AudioMark Плеере».", 12.5, true).Margin(28, 4, 0, 0));

        body.Children.Add(Ui.Header("Пароли к отрезкам"));
        var state = Ui.Text("", 13, true);
        body.Children.Add(state);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        Button? forget = null;
        var enter = Ui.Button("Ввести пароль…", () => { owner.AskPassword(null, this); Passwords(); });
        enter.Margin = new Thickness(0);
        row.Children.Add(enter);
        forget = Ui.Button("Забыть пароли", () =>
        {
            if (!Dialogs.Confirm(this, "Забыть пароли?", "Отрезки с паролем снова закроются на этом компьютере. Сами файлы останутся на месте; чтобы открыть их, пароль понадобится ввести заново.", "Забыть")) return;
            owner.ForgetPasswords();
            Passwords();
        });
        row.Children.Add(forget);
        body.Children.Add(row);
        void Passwords()
        {
            int n = Core.TrackPasswords.All.Count;
            state.Text = n == 0 ? "Паролей нет. Пароль нужен только для отрезков, которые автор закрыл." : $"Запомнено паролей: {n}. Отрезки с ними открываются сами.";
            forget!.IsEnabled = n > 0;
        }
        Passwords();

        body.Children.Add(Ui.Header("Обновления"));
        var auto = new CheckBox { Content = "Обновлять автоматически", IsChecked = App.Settings.AutoUpdate, ToolTip = "Новая версия скачивается с GitHub и устанавливается, когда вы закрываете плеер" };
        auto.Click += (_, _) => { App.Settings.AutoUpdate = auto.IsChecked == true; App.Settings.Save(); };
        body.Children.Add(auto);
        var version = Ui.Text($"Версия {PlayerUpdate.Current}.", 13, true);
        body.Children.Add(version.Margin(0, 4, 0, 0));
        Button? check = null;
        check = Ui.Button("Проверить обновления", async () =>
        {
            check!.IsEnabled = false;
            version.Text = await owner.CheckUpdateAsync(new Progress<string>(s => version.Text = s));
            check.IsEnabled = true;
        });
        check.Margin = new Thickness(0, 8, 0, 0);
        check.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(check);
        SetBody(body, Ui.Button("Готово", Close, true));
    }
}
