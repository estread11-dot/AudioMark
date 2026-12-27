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
    private readonly TextBox _name = new(), _link = new() { IsReadOnly = true }, _date;
    private readonly TextBlock _info = Ui.Text("", 13), _lecture = Ui.Text("", 13), _target = Ui.Text("", 12.5, true), _state = Ui.Text("", 12.5, true);
    private readonly StackPanel _body = new(), _missing = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 14, 0) };
    private readonly ContentControl _place = new() { Focusable = false };
    private readonly Button _save, _find;
    private readonly CancellationTokenSource _closed = new();
    private bool _busy, _edited;
    private Task _ready = Task.CompletedTask;

    internal SegmentEditor Editor { get; private set; } = null!;
    internal TextBox NameBox => _name;
    /// <summary>Поиск исходной лекции закончен (для самопроверки).</summary>
    internal Task Ready => _ready;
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
            await w.Ready; // лекция могла ещё открываться: файлы закрываются только после этого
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
        SetupDialog(owner, $"{file.Title} — отрезок AudioMark", Math.Min(1500, SystemParameters.WorkArea.Width - 40));
        _player.Volume = (float)App.Settings.Volume;
        _date = DateField.Make(file.Released);

        _name.Text = file.Title;
        _name.TextChanged += (_, _) => Refresh();
        System.Windows.Automation.AutomationProperties.SetName(_name, "Название отрезка");
        _body.Children.Add(Ui.Row("Название", _name, 140));
        _body.Children.Add(Ui.Row("Дата выпуска", _date, 140));
        _body.Children.Add(Ui.Row("В лекции", _info, 140));
        _body.Children.Add(Ui.Row("Лекция", _lecture, 140));
        var lg = new Grid();
        lg.ColumnDefinitions.Add(new ColumnDefinition());
        lg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lg.Children.Add(_link);
        lg.Children.Add(Ui.Button("Скопировать", () => { try { Clipboard.SetText(_link.Text); } catch (System.Runtime.InteropServices.ExternalException) { /* буфер занят */ } }).At(0, 1));
        var linkRow = Ui.Row("Ссылка на YouTube", lg, 140);
        _body.Children.Add(linkRow);
        _body.Children.Add(Ui.Row("Файл", _target, 140));
        _body.Children.Add(Ui.Row("Пароль", Ui.Text(file.Key is null ? "файл без пароля" : "есть; после сохранения останется тем же", 12.5, true), 140));

        _find = Ui.Button("Указать, где она…", () => _ = PointToLecture());
        _find.ToolTip = "Выберите звуковой файл лекции или проект AudioMark: тогда отрезок можно будет и удлинить";
        _missing.Children.Add(_state);
        _missing.Children.Add(_find);
        _save = Ui.Button("Сохранить", () => _ = Save(), true);
        _save.IsDefault = true;
        SetBody(_place, _save, Ui.Button("Закрыть", Close));
        ShowEditor(0, file.Doc.State.Length);
        linkRow.Visibility = _link.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewKeyDown += (_, e) => { if (Editor.HandleKey(e.Key)) e.Handled = true; };
        Closing += OnClosing;
        Closed += (_, _) => { _closed.Cancel(); _player.Dispose(); };
        Loaded += (_, _) => { Activate(); _ready = FindLecture(); };
    }

    private string Named => _name.Text.Trim();
    private bool DateChanged => !ReleaseDate.TryParse(_date.Text, out var d) || d != _file.Released;
    private bool Changed => Named != _file.Title || (Editor.A, Editor.B) != _file.Saved || _edited || _file.View.Dirty || DateChanged || Editor.Edits().Count > 0;

    /// <summary>Строит дорожку и текст для того, что сейчас открыто: отрезка или всей лекции.</summary>
    private void ShowEditor(long a, long b)
    {
        _player.Stop();
        (_body.Parent as ContentControl)?.ClearValue(ContentProperty); // параметры переезжают в новую раскладку
        (_missing.Parent as Panel)?.Children.Remove(_missing);
        var doc = _file.View;
        Editor = new SegmentEditor(doc, a, b, new PreviewHost
        {
            Play = (x, y) =>
            {
                try { if (y > x) _player.Play(doc.State, doc.Pcm, x, y); }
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
            Recognize = (x, y, progress, ct) => MainWindow.RecognizeInto(doc, x, y, progress, ct)
        }, _missing);
        Editor.RangeChanged += Refresh;
        _place.Content = ExportDialog.SegmentLayout(this, Editor, _body, 560);
        Refresh();
    }

    /// <summary>Ищет исходную лекцию там, где редактор её видел.</summary>
    private async Task FindLecture()
    {
        if (_file.Composite)
        {
            _state.Text = "Отрезок собран из нескольких кусков лекции: его можно только укоротить.";
            _find.Visibility = Visibility.Collapsed;
            return;
        }
        _find.Visibility = Visibility.Collapsed;
        _state.Text = "Ищу исходную лекцию…";
        foreach (var (media, effects) in LectureStore.Candidates(_file.Lecture, _file.Path))
            if (await Attach(media, effects)) return;
        if (_closed.IsCancellationRequested) return;
        _find.Visibility = Visibility.Visible;
        _state.Text = "Исходная лекция не найдена.";
    }

    private async Task<bool> Attach(string media, EffectSettings? effects)
    {
        try
        {
            if (!await Task.Run(() => _file.AttachAsync(media, effects, null, _closed.Token)) || _closed.IsCancellationRequested) return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException) { return false; }
        // границы и правки, сделанные за время поиска, переносятся на шкалу лекции
        _edited |= _file.Doc.Dirty || Editor.Edits().Count > 0;
        var edits = Editor.Edits();
        if (edits.Count > 0) _file.View.Apply(EditEngine.UpdateCueTexts(_file.View.State, edits), "Правка текста");
        var (a, b) = _file.Saved;
        long len = _file.Doc.State.Length;
        long from = Editor.A <= 0 ? a : a + _file.View.ToFrames(_file.Doc.ToSec(Editor.A)), to = Editor.B >= len ? b : a + _file.View.ToFrames(_file.Doc.ToSec(Editor.B));
        ShowEditor(from, Math.Min(to, _file.View.State.Length));
        _missing.Visibility = Visibility.Collapsed;
        LectureStore.Remember(_file.Lecture, media, null);
        return true;
    }

    private async Task PointToLecture()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = $"Где лежит лекция «{_file.Lecture}»?", Filter = MainWindow.LectureFilter };
        if (Directory.Exists(App.Settings.LastOpenDir)) dlg.InitialDirectory = App.Settings.LastOpenDir;
        if (dlg.ShowDialog(this) != true) return;
        string media = dlg.FileName;
        EffectSettings? effects = null;
        if (Path.GetExtension(media).Equals(Document.ProjectExtension, StringComparison.OrdinalIgnoreCase))
        {
            if (LectureStore.FromProject(media) is not { } p) { Dialogs.Error(this, "Исходная лекция", "Проект не удалось прочитать, или звуковой файл, на который он ссылается, не найден."); return; }
            (media, _, effects) = p;
        }
        _find.IsEnabled = false;
        _state.Text = "Сверяю звук…";
        bool ok = await Attach(media, effects);
        _find.IsEnabled = true;
        if (ok || _closed.IsCancellationRequested) return;
        _state.Text = "Исходная лекция не найдена.";
        Dialogs.Info(this, "Исходная лекция", $"В файле «{Path.GetFileName(media)}» на этом месте ({TextExport.RangesComment(_file.Ranges(0, _file.Doc.State.Length), _file.Doc.SampleRate)}) звучит другое. Похоже, это другая запись или она смонтирована иначе.");
    }

    private void Refresh()
    {
        var doc = _file.View;
        var ranges = _file.Ranges(Editor.A, Editor.B);
        _info.Text = (ranges.Count > 0 ? string.Join("; ", ranges.Select(r => TextExport.RangeText(r, doc.SampleRate))) + ", " : "") + $"длительность {TimeFmt.Hms(doc.ToSec(Editor.B - Editor.A))}";
        _lecture.Text = (_file.Lecture.Length > 0 ? _file.Lecture : "без названия") + (_file.Whole is null ? "" : "  ✓ найдена");
        _link.Text = ranges.Count > 0 ? YoutubeLink.At(_file.SourceUrl, doc.ToSec(ranges[0].Start)) ?? "" : _file.SourceUrl ?? "";
        _target.Text = Path.GetFileName(_file.TargetPath(Named.Length > 0 ? Named : _file.Title, Editor.A, Editor.B));
        _target.ToolTip = Path.GetDirectoryName(_file.Path);
    }

    internal async Task<bool> Save()
    {
        if (_busy) return false;
        if (Named.Length == 0) { Dialogs.Info(this, Title, "Введите название отрезка."); return false; }
        if (!DateField.Read(this, _date, out var released)) return false;
        _player.Stop();
        if (Editor.Edits() is { Count: > 0 } edits) _file.View.Apply(EditEngine.UpdateCueTexts(_file.View.State, edits), "Правка текста");
        string target = _file.TargetPath(Named, Editor.A, Editor.B);
        if (!target.Equals(_file.Path, StringComparison.OrdinalIgnoreCase) && File.Exists(target) &&
            !Dialogs.Confirm(this, "Файл уже существует", $"В этой папке уже есть файл «{Path.GetFileName(target)}». Заменить его?", "Заменить")) return false;
        _busy = true;
        ((UIElement)Content).IsEnabled = false;
        string name = Named;
        long a = Editor.A, b = Editor.B;
        try
        {
            SavedPath = await Task.Run(() => _file.SaveAsync(a, b, name, default, released));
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
