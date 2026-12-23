using System.IO;
using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Ввод пароля к файлам .amtrack. Подошедший пароль запоминается в настройках плеера.</summary>
public sealed class PasswordDialog : ThemedWindow
{
    /// <summary>Пароль подошёл и сохранён.</summary>
    public bool Accepted { get; private set; }

    /// <param name="files">Закрытые файлы: пароль должен подойти хотя бы к одному. Если их ещё нет, пароль просто запоминается.</param>
    /// <param name="title">Название отрезка, который открывают; null — пароль вводят заранее или для всех.</param>
    public PasswordDialog(Window owner, IReadOnlyList<string> files, string? title)
    {
        SetupDialog(owner, "Пароль к отрезкам", 520);
        var body = new StackPanel();
        body.Children.Add(Ui.Text((title is null ? "" : $"Отрезок «{title}» закрыт паролем.\n") +
            "Вставьте пароль, который дал вам автор записи. Он запомнится, и все отрезки с этим паролем будут открываться сами.", 13.5, true).Margin(0, 0, 0, 10));
        var box = new TextBox { MaxLength = 400, TextWrapping = TextWrapping.Wrap, FontSize = 15, FontFamily = (System.Windows.Media.FontFamily)FindResource("MonoFont") };
        System.Windows.Automation.AutomationProperties.SetName(box, "Пароль");
        body.Children.Add(box);
        var error = Ui.Text("", 13);
        error.SetResourceReference(TextBlock.ForegroundProperty, "Review");
        body.Children.Add(error.Margin(0, 6, 0, 0));

        Button? ok = null;
        async void Check()
        {
            string password = TrackPassword.TryParseLink(box.Text.Trim(), out var fromLink) ? fromLink : TrackPassword.Normalize(box.Text);
            if (TrackPassword.Problem(password) is { } problem) { error.Text = problem; return; }
            ok!.IsEnabled = box.IsEnabled = false;
            error.Text = "";
            bool fits = files.Count == 0 || await Task.Run(() => files.Any(f => Opens(f, password)));
            if (!fits)
            {
                ok.IsEnabled = box.IsEnabled = true;
                error.Text = "Пароль не подошёл. Проверьте, что он скопирован целиком: большие и маленькие буквы различаются.";
                box.Focus();
                return;
            }
            PasswordStore.Add(password);
            Accepted = true;
            Close();
        }
        ok = Ui.Button(files.Count == 0 ? "Запомнить" : "Открыть", Check, true);
        ok.IsDefault = true;
        box.TextChanged += (_, _) => error.Text = "";
        SetBody(body, ok, Ui.Button("Отмена", Close));
        Loaded += (_, _) => box.Focus();
    }

    private static bool Opens(string file, string password)
    {
        try { return TrackPackage.Opens(file, password); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { return false; }
    }
}
