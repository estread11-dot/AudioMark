using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Настройка «Пароль для файлов .amtrack»: включение, сам пароль и передача его слушателям.</summary>
public sealed class TrackPasswordDialog : ThemedWindow
{
    private readonly CheckBox _on = new() { Content = "Закрывать файлы .amtrack паролем" };
    private readonly TextBox _password = new() { MaxLength = 400, TextWrapping = TextWrapping.Wrap, FontSize = 15 };
    private readonly ContentControl _qr = new() { Focusable = false, Margin = new Thickness(18, 0, 0, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _problem = Ui.Text("", 12.5);
    private readonly string? _saved;

    public TrackPasswordDialog(Window? owner)
    {
        SetupDialog(owner, "Пароль для файлов .amtrack", 680);
        _saved = TrackPasswordStore.Password;
        _on.IsChecked = TrackPasswordStore.On;
        _password.Text = _saved ?? "";

        var body = new StackPanel();
        body.Children.Add(Ui.Text("Файл с паролем откроется только у того, кому вы дали этот пароль. Остальные не увидят в нём ни текста, ни звука; без пароля они могут пользоваться программой только со своими записями.", 13, true).Margin(0, 0, 0, 12));
        body.Children.Add(_on);

        var details = new StackPanel { Margin = new Thickness(0, 12, 0, 0) };
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var left = new StackPanel();
        left.Children.Add(Ui.Text("Пароль", 13, true).Margin(0, 0, 0, 4));
        _password.FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont");
        System.Windows.Automation.AutomationProperties.SetName(_password, "Пароль");
        left.Children.Add(_password);
        _problem.SetResourceReference(TextBlock.ForegroundProperty, "Review");
        left.Children.Add(_problem.Margin(0, 4, 0, 0));
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        Button? copy = null;
        copy = Ui.Button("Скопировать", () =>
        {
            try { Clipboard.SetText(TrackPassword.Normalize(_password.Text)); copy!.Content = "Скопировано"; }
            catch (System.Runtime.InteropServices.ExternalException) { copy!.Content = "Буфер занят"; }
        });
        copy.Margin = new Thickness(0);
        row.Children.Add(copy);
        row.Children.Add(Ui.Button("Создать другой", () => _password.Text = TrackPassword.New()));
        left.Children.Add(row);
        left.Children.Add(Ui.Text("Перешлите пароль человеку отдельно от файлов. В плеере он вводится один раз и запоминается. На телефоне можно вместо этого сканировать QR-код: «Настройки» → «Ввести пароль».", 12.5, true).Margin(0, 12, 0, 0));
        columns.Children.Add(left);
        columns.Children.Add(_qr.At(0, 1));
        details.Children.Add(columns);
        details.Children.Add(Ui.Text(
            "• Пароль получают файлы, которые вы экспортируете после включения. Готовые файлы не меняются: их нужно экспортировать заново.\n" +
            "• Если сменить пароль, прежние файлы открываются прежним паролем.\n" +
            "• Сохраните копию пароля: восстановить его из файлов нельзя.\n" +
            "• Нужен плеер не старее этой версии редактора: прежние плееры файлы с паролем не открывают.", 12, true).Margin(0, 14, 0, 0));
        body.Children.Add(details);

        void Refresh()
        {
            details.Visibility = _on.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            _problem.Text = TrackPassword.Problem(_password.Text) ?? "";
            _problem.Visibility = _problem.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            copy!.IsEnabled = _problem.Text.Length == 0;
            copy.Content = "Скопировать";
            _qr.Content = _problem.Text.Length == 0 ? Qr.Card(TrackPassword.Link(_password.Text), 180) : null;
        }
        _on.Checked += (_, _) =>
        {
            if (_password.Text.Trim().Length == 0) _password.Text = TrackPassword.New();
            Refresh();
        };
        _on.Unchecked += (_, _) => Refresh();
        _password.TextChanged += (_, _) => Refresh();
        var ok = Ui.Button("Сохранить", Accept, true);
        ok.IsDefault = true;
        SetBody(body, ok, Ui.Button("Отмена", Close));
        Refresh();
    }

    private void Accept()
    {
        string? password = null;
        if (_on.IsChecked == true)
        {
            password = TrackPassword.Normalize(_password.Text);
            if (TrackPassword.Problem(password) is { } problem) { Dialogs.Info(this, Title, problem); return; }
            if (password != _saved && _saved is not null && !Dialogs.Confirm(this, "Сменить пароль?",
                        "Файлы, экспортированные раньше, по-прежнему открываются прежним паролем, а программа его больше не покажет. Сохраните его, если он ещё нужен:\n\n" + _saved, "Сменить"))
                return;
        }
        try { TrackPasswordStore.Save(_on.IsChecked == true, password); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException) { Dialogs.Error(this, Title, "Не удалось сохранить пароль: " + ex.Message); return; }
        Close();
    }
}
