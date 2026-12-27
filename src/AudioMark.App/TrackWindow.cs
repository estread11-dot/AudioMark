using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Готовый файл отрезка (.amtrack), открытый для правки: подвинуть начало и конец, исправить текст, переименовать,
/// прослушать и сохранить на то же место.
/// </summary>
public sealed class TrackWindow : ThemedWindow
{
    private readonly TrackFile _file;
    private readonly AudioPlayer _player = new();
    private readonly TextBox _name = new(), _link = new() { IsReadOnly = true };
    private readonly TextBlock _info = Ui.Text("", 13, true), _target = Ui.Text("", 12.5, true);
    private readonly Button _save;
    private bool _busy;

    internal FragmentPreview Preview { get; }
    internal TextBox NameBox => _name;
    /// <summary>Куда записан исправленный отрезок; null — файл не изменён.</summary>
    public string? SavedPath { get; private set; }

    /// <summary>Открывает файл отрезка и ждёт, пока окно закроют. Если файл закрыт неизвестным паролем, пароль спрашивается.</summary>
    public static async Task OpenAsync(Window? owner, string path)
    {
        if (await LoadAsync(owner, path) is not { } file) return;
        using (file)
        {
            var w = new TrackWindow(owner, file);
            w.ShowDialog();
        }
    }

    private static async Task<TrackFile?> LoadAsync(Window? owner, string path)
    {
        if (TrackPasswordStore.Password is { } own) TrackPasswords.Set(TrackPasswords.All.Append(own)); // свои файлы открываются без вопросов
        while (true)
        {
            try { return await Task.Run(() => TrackFile.OpenAsync(path, null, default)); }
            catch (TrackLockedException)
            {
                var ask = new PasswordDialog(owner, [path], Path.GetFileNameWithoutExtension(path));
                ask.ShowDialog();
                if (!ask.Accepted) return null;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                Dialogs.Error(owner, "Открытие отрезка", $"Не удалось открыть файл:\n{path}\n\n{ex.Message}");
                return null;
            }
        }
    }

    internal TrackWindow(Window? owner, TrackFile file)
    {
        _file = file;
        var doc = file.Doc;
        SetupDialog(owner, $"{file.Title} — отрезок AudioMark", Math.Min(1500, SystemParameters.WorkArea.Width - 40));
        _player.Volume = (float)App.Settings.Volume;
        double height = Math.Clamp(SystemParameters.WorkArea.Height - 190, 560, 760);

        Preview = new FragmentPreview(doc, 0, doc.State.Length, new PreviewHost
        {
            Play = (a, b) =>
            {
                try { if (b > a) _player.Play(doc.State, doc.Pcm, a, b); }
                catch (Exception ex) { Dialogs.Error(this, "Воспроизведение", "Не удалось открыть устройство вывода звука.\n" + ex.Message); }
            },
            Stop = _player.Stop,
            Position = () => _player.IsActive ? _player.Position : -1,
            ApplyText = edits =>
            {
                _player.Stop();
                doc.Apply(EditEngine.UpdateCueTexts(doc.State, edits), $"Правка текста: {edits.Count} репл.");
                return true;
            },
            AutoRecognize = false,
            RecognizeMissing = () => string.Join("; ", Transcriber.Missing(MainWindow.CurrentSpeechEngine())),
            SetupSpeech = w => new SpeechSetupDialog(w, MainWindow.CurrentSpeechEngine()).ShowDialog(),
            Recognize = (a, b, progress, ct) => MainWindow.RecognizeInto(doc, a, b, progress, ct)
        }) { Height = height, Margin = new Thickness(0, 0, 22, 0) };
        Preview.RangeChanged += Refresh;

        var body = new StackPanel();
        body.Children.Add(_info.Margin(0, 0, 0, 10));
        _name.Text = file.Title;
        _name.TextChanged += (_, _) => Refresh();
        System.Windows.Automation.AutomationProperties.SetName(_name, "Название отрезка");
        body.Children.Add(Ui.Row("Название", _name));
        var lg = new Grid();
        lg.ColumnDefinitions.Add(new ColumnDefinition());
        lg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lg.Children.Add(_link);
        lg.Children.Add(Ui.Button("Скопировать", () => { try { Clipboard.SetText(_link.Text); } catch (System.Runtime.InteropServices.ExternalException) { /* буфер занят */ } }).At(0, 1));
        var linkRow = Ui.Row("Ссылка на YouTube", lg);
        body.Children.Add(linkRow);
        body.Children.Add(Ui.Header("Файл"));
        body.Children.Add(_target);
        body.Children.Add(Ui.Text(file.Key is null ? "Файл без пароля — таким и останется." : "Файл закрыт паролем; после сохранения пароль останется тем же.", 12.5, true).Margin(0, 8, 0, 0));
        body.Children.Add(Ui.Text("Отрезок можно укоротить с любой стороны. Звук при этом не сжимается заново, качество не теряется. Удлинить его можно только из лекции: в файле нет того, что было за его границами.", 12.5, true).Margin(0, 8, 0, 0));

        _save = Ui.Button("Сохранить", () => _ = Save(), true);
        _save.IsDefault = true;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(520) });
        grid.Children.Add(Preview);
        grid.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = height, Padding = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Top }.At(0, 1));
        SetBody(grid, _save, Ui.Button("Закрыть", Close));
        Refresh();
        linkRow.Visibility = _link.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        Closing += OnClosing;
        Closed += (_, _) => _player.Dispose();
        Loaded += (_, _) => Activate();
    }

    private string Named => _name.Text.Trim();
    private bool Changed => Named != _file.Title || Preview.A > 0 || Preview.B < _file.Doc.State.Length || _file.Doc.Dirty || Preview.Edits().Count > 0;

    private void Refresh()
    {
        var doc = _file.Doc;
        var ranges = _file.Ranges(Preview.A, Preview.B);
        _info.Text = (_file.Lecture.Length > 0 ? $"Лекция: {_file.Lecture}\n" : "") +
            (ranges.Count > 0 ? $"Время в оригинальной лекции: {string.Join("; ", ranges.Select(r => TextExport.RangeText(r, doc.SampleRate)))}\n" : "") +
            $"Длительность: {TimeFmt.Hms(doc.ToSec(Preview.B - Preview.A))}";
        _link.Text = ranges.Count > 0 ? YoutubeLink.At(_file.SourceUrl, doc.ToSec(ranges[0].Start)) ?? "" : _file.SourceUrl ?? "";
        _target.Text = _file.TargetPath(Named.Length > 0 ? Named : _file.Title, Preview.A, Preview.B);
    }

    internal async Task<bool> Save()
    {
        if (_busy) return false;
        if (Named.Length == 0) { Dialogs.Info(this, Title, "Введите название отрезка."); return false; }
        _player.Stop();
        if (Preview.Edits() is { Count: > 0 } edits) _file.Doc.Apply(EditEngine.UpdateCueTexts(_file.Doc.State, edits), "Правка текста");
        string target = _file.TargetPath(Named, Preview.A, Preview.B);
        if (!target.Equals(_file.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(target) &&
            !Dialogs.Confirm(this, "Файл уже существует", $"В этой папке уже есть файл «{Path.GetFileName(target)}». Заменить его?", "Заменить")) return false;
        _busy = true;
        ((UIElement)Content).IsEnabled = false;
        string name = Named;
        long a = Preview.A, b = Preview.B;
        try
        {
            SavedPath = await Task.Run(() => _file.SaveAsync(a, b, name, default));
            if (_file.OldFileKept) Dialogs.Info(this, Title, $"Отрезок сохранён в новый файл, но прежний удалить не удалось — он занят другой программой:\n{_file.Path}");
            _busy = false;
            Close();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ExportException or InvalidDataException)
        {
            Dialogs.Error(this, "Сохранение отрезка", $"Сохранить не удалось, прежний файл не изменён.\n\n{ex.Message}");
            return false;
        }
        finally
        {
            _busy = false;
            ((UIElement)Content).IsEnabled = true;
        }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy) { e.Cancel = true; return; }
        if (SavedPath is not null || !Changed) return;
        int r = Dialogs.Choose(this, "Отрезок изменён", $"Сохранить изменения в отрезке «{Named}»?", "Сохранить", "Не сохранять");
        if (r == 1) return;
        e.Cancel = true;
        if (r == 0) { await System.Windows.Threading.Dispatcher.Yield(); await Save(); }
    }
}
