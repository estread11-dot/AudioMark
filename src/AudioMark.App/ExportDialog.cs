using System.IO;
using System.Windows;
using System.Windows.Controls;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>Выбор формата, качества и каналов с предварительной оценкой размера.</summary>
public sealed class FormatPanel : StackPanel
{
    private readonly ComboBox _format = new(), _quality = new(), _channels = new();
    private readonly TextBlock _size = Ui.Text("", 13, true);
    private readonly int _rate, _srcChannels;
    private readonly bool _isFloat;
    private bool _loading;

    public EncodeSettings Settings { get; }
    public Func<(double Seconds, int Files)> Duration { get; set; } = () => (0, 1);
    public event Action? Changed;

    public FormatPanel(EncodeSettings initial, Document doc)
    {
        Settings = initial.Clone();
        _rate = doc.SampleRate;
        _srcChannels = doc.Pcm.Channels;
        _isFloat = doc.Pcm.IsFloat;

        foreach (var (f, name) in new[]
                 {
                     (AudioFormat.M4a, "M4A (AAC-LC) — основной современный формат"),
                     (AudioFormat.Mp3, "MP3 — совместимость со старыми устройствами"),
                     (AudioFormat.Flac, "FLAC — сжатие без потерь"),
                     (AudioFormat.Wav, "WAV — несжатый звук без потерь")
                 })
            _format.Items.Add(new ComboBoxItem { Content = name, Tag = f });
        _channels.Items.Add(new ComboBoxItem { Content = _srcChannels == 1 ? "Моно (как в исходнике)" : "Стерео (как в исходнике)", Tag = ChannelMode.Source });
        if (_srcChannels > 1) _channels.Items.Add(new ComboBoxItem { Content = "Моно (свести каналы)", Tag = ChannelMode.Mono });

        Children.Add(Ui.Row("Формат", _format));
        Children.Add(Ui.Row("Качество", _quality));
        Children.Add(Ui.Row("Каналы", _channels));
        Children.Add(Ui.Row("Размер", _size));
        if (doc.Audio.Info.IsLossy)
            Children.Add(Ui.Text("Исходник уже сжат с потерями: экспорт не восстановит утраченное качество. Звук кодируется один раз — при окончательном экспорте.", 12, true).Margin(0, 4, 0, 0));

        _loading = true;
        _format.SelectedIndex = (int)Settings.Format;
        _channels.SelectedIndex = Settings.Channels == ChannelMode.Mono && _srcChannels > 1 ? 1 : 0;
        FillQuality();
        _loading = false;

        _format.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            Settings.Format = (AudioFormat)((ComboBoxItem)_format.SelectedItem).Tag;
            FillQuality();
            Raise();
        };
        _quality.SelectionChanged += (_, _) =>
        {
            if (_loading || _quality.SelectedItem is not ComboBoxItem it) return;
            int v = (int)it.Tag;
            switch (Settings.Format)
            {
                case AudioFormat.M4a: Settings.AacBitrate = v; break;
                case AudioFormat.Mp3:
                    if (v >= 1000) { Settings.Mp3Vbr = v - 1000; } else { Settings.Mp3Vbr = -1; Settings.Mp3Bitrate = v; }
                    break;
                case AudioFormat.Flac: Settings.FlacLevel = v; break;
                default: Settings.WavBits = v; break;
            }
            Raise();
        };
        _channels.SelectionChanged += (_, _) =>
        {
            if (_loading) return;
            Settings.Channels = (ChannelMode)((ComboBoxItem)_channels.SelectedItem).Tag;
            FillQuality();
            Raise();
        };
        Loaded += (_, _) => UpdateEstimate();
    }

    private void Raise() { UpdateEstimate(); Changed?.Invoke(); }

    private void FillQuality()
    {
        bool was = _loading;
        _loading = true;
        _quality.Items.Clear();
        void Add(string text, int tag, bool selected)
        {
            var it = new ComboBoxItem { Content = text, Tag = tag };
            _quality.Items.Add(it);
            if (selected) _quality.SelectedItem = it;
        }
        switch (Settings.Format)
        {
            case AudioFormat.M4a:
                int auto = Settings.OutChannels(_srcChannels) == 1 ? 64 : 96;
                Add($"Для лекций: {auto} кбит/с ({(auto == 64 ? "моно" : "стерео")})", 0, Settings.AacBitrate == 0);
                foreach (int b in new[] { 48, 64, 80, 96, 128, 160, 192, 256 }) Add($"{b} кбит/с", b, Settings.AacBitrate == b);
                break;
            case AudioFormat.Mp3:
                foreach (int b in new[] { 64, 96, 128, 160, 192, 256, 320 }) Add($"{b} кбит/с (постоянный)", b, Settings.Mp3Vbr < 0 && Settings.Mp3Bitrate == b);
                foreach (var (q, d) in new[] { (0, "высшее"), (2, "высокое"), (4, "среднее"), (6, "экономное") })
                    Add($"VBR V{q} — {d} качество", 1000 + q, Settings.Mp3Vbr == q);
                break;
            case AudioFormat.Flac:
                foreach (var (l, d) in new[] { (0, "быстрое"), (5, "стандартное"), (8, "максимальное") })
                    Add($"Сжатие {l} — {d} (качество без потерь)", l, Settings.FlacLevel == l);
                break;
            default:
                foreach (var (b, d) in new[] { (16, "16 бит"), (24, "24 бита"), (32, "32 бита, с плавающей точкой") }) Add(d, b, Settings.WavBits == b);
                break;
        }
        if (_quality.SelectedIndex < 0) _quality.SelectedIndex = 0;
        _loading = was;
    }

    public void UpdateEstimate()
    {
        var (sec, files) = Duration();
        if (sec <= 0) { _size.Text = "—"; return; }
        long bytes = Settings.EstimateBytes(sec, _rate, _srcChannels, _isFloat);
        bool exact = Settings.Format == AudioFormat.Wav;
        _size.Text = $"{(exact ? "" : "≈ ")}{Ui.Size(bytes)} · {TimeFmt.Hms(sec)}" + (files > 1 ? $" · файлов: {files}" : "") +
                     (Settings.Format == AudioFormat.Flac ? " (зависит от содержания)" : "");
    }
}

public enum ExportMode { Fragment, CutFragment, Export }

public sealed class ExportRequest
{
    public required List<SavePlan> Plans { get; init; }
    public required EncodeSettings Encode { get; init; }
    public EffectSettings? Effects { get; init; }
    /// <summary>Прежние файлы переделанного отрезка, которые нужно убрать после сохранения.</summary>
    public IReadOnlyList<string> Replaces { get; init; } = [];
}

/// <summary>Диалог «Сохранить фрагмент» / «Вырезать и сохранить» / «Экспорт».</summary>
public sealed class ExportDialog : ThemedWindow
{
    private readonly Document _doc;
    private readonly ExportMode _mode;
    private long _selA, _selB;
    private readonly TextBox _name = new(), _audioDir, _textDir;
    private readonly FormatPanel _format;
    private readonly CheckBox _txt = new() { Content = "TXT (текст с исходными таймкодами)" }, _srt = new() { Content = "SRT" }, _vtt = new() { Content = "VTT" },
        _fx = new();
    private readonly RadioButton _scopeAll = new() { Content = "Вся лекция целиком" }, _scopeSel = new(), _scopeTracks = new();
    private readonly StackPanel _trackList = new();
    private readonly TextBlock _preview = Ui.Text("", 12.5, true);
    private readonly List<(CheckBox Box, Track Track)> _tracks = new();
    private readonly CheckBox _zip = new() { Content = "Один защищённый файл AudioMark (.amtrack): звук, текст и ссылка внутри" };
    private readonly TextBlock _lock = Ui.Text("", 12, true);
    private readonly SegmentEditor? _editor;
    private readonly TextBox _date;
    private readonly PreviewHost? _host;
    private readonly CheckBox _replace = new();
    private readonly List<string> _previous;
    private readonly TextBlock _info = Ui.Text("", 13, true);
    private readonly TextBox _link = new() { IsReadOnly = true };

    public ExportRequest? Result { get; private set; }
    /// <summary>Границы отрезка; в этом окне их можно подвинуть.</summary>
    public (long A, long B) Range => (_selA, _selB);
    internal SegmentEditor? Editor => _editor;
    internal TextBox NameBox => _name;

    public ExportDialog(Window owner, Document doc, ExportMode mode, long selA, long selB, string defaultName, Func<Window, bool>? editText = null, PreviewHost? host = null, IReadOnlyList<string>? previous = null)
    {
        _previous = previous?.Where(File.Exists).ToList() ?? [];
        _doc = doc;
        _mode = mode;
        _selA = selA;
        _selB = selB;
        bool hasSel = selB > selA;
        SetupDialog(owner, mode switch
        {
            ExportMode.Fragment => "Отрезок: прослушать, исправить текст и экспортировать",
            ExportMode.CutFragment => "Вырезать и сохранить",
            _ => "Экспорт"
        }, 640);

        var s = App.Settings;
        var body = new StackPanel();
        var st = doc.State;
        _date = DateField.Make(doc.Released);

        if (mode == ExportMode.Export)
        {
            body.Children.Add(Ui.Header("Что экспортировать").Margin(0, 0, 0, 6));
            var tracks = st.GetTracks();
            bool fresh = tracks.Any(t => !t.Done); // уже экспортированные отрезки заново не предлагаются
            _scopeSel.Content = hasSel ? $"Выделенный участок ({TimeFmt.Hms(doc.ToSec(selB - selA))})" : "Выделенный участок (нет выделения)";
            _scopeSel.IsEnabled = hasSel;
            _scopeTracks.Content = $"Размеченные отрезки ({tracks.Count})";
            _scopeTracks.IsEnabled = tracks.Count > 0;
            body.Children.Add(_scopeAll);
            body.Children.Add(_scopeSel);
            body.Children.Add(_scopeTracks);
            foreach (var t in tracks)
            {
                var cb = new CheckBox { IsChecked = !fresh || !t.Done, Margin = new Thickness(0, 2, 0, 2), Content = $"{t.Index:00}. {t.Name}   ·   {TimeFmt.Hms(doc.ToSec(t.Start))} – {TimeFmt.Hms(doc.ToSec(t.End))}   ·   {TimeFmt.Hms(doc.ToSec(t.Length))}" + (t.Done ? "   ·   уже экспортирован" : "") };
                cb.Checked += (_, _) => Refresh();
                cb.Unchecked += (_, _) => Refresh();
                _tracks.Add((cb, t));
                _trackList.Children.Add(cb);
            }
            var scroll = new ScrollViewer { Content = _trackList, MaxHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(27, 2, 0, 0) };
            body.Children.Add(scroll);
            if (tracks.Count > 0) _scopeTracks.IsChecked = true; else if (hasSel) _scopeSel.IsChecked = true; else _scopeAll.IsChecked = true;
            foreach (var rb in new[] { _scopeAll, _scopeSel, _scopeTracks }) rb.Checked += (_, _) => Refresh();
            _name.Text = defaultName;
        }
        else
        {
            body.Children.Add(_info.Margin(0, 0, 0, 10));
            ShowRange();
            _name.Text = defaultName;
            _name.TextChanged += (_, _) => Refresh();
            body.Children.Add(Ui.Row("Название фрагмента", _name));
            if (_link.Text.Length > 0)
            {
                // ссылка открывает ролик на YouTube с начала этого отрезка; она же попадёт в текстовый файл
                var lg = new Grid();
                lg.ColumnDefinitions.Add(new ColumnDefinition());
                lg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                lg.Children.Add(_link);
                Button? copy = null;
                copy = Ui.Button("Скопировать", () =>
                {
                    try { Clipboard.SetText(_link.Text); copy!.Content = "Скопировано"; }
                    catch (System.Runtime.InteropServices.ExternalException) { copy!.Content = "Буфер занят"; }
                });
                lg.Children.Add(copy.At(0, 1));
                body.Children.Add(Ui.Row("Ссылка на YouTube", lg));
            }
        }
        if (_previous.Count > 0)
        {
            _replace.Content = Ui.Text("Заменить прежний файл: " + Path.GetFileName(_previous[0]), 13);
            _replace.IsChecked = true;
            _replace.ToolTip = "Этот отрезок уже экспортировали. Прежний файл уйдёт в корзину Windows, когда новый будет записан";
            body.Children.Add(_replace.Margin(150, 2, 0, 4));
        }
        body.Children.Add(Ui.Row("Дата выпуска", _date));

        body.Children.Add(Ui.Header("Папки"));
        var (ap, ab) = Ui.FolderPicker(s.AudioDir ?? Path.Combine(AppSettings.DefaultDocs, "Аудио"), this);
        var (tp, tb) = Ui.FolderPicker(s.TextDir ?? Path.Combine(AppSettings.DefaultDocs, "Текст"), this);
        _audioDir = ab;
        _textDir = tb;
        body.Children.Add(Ui.Row("Аудио", ap));
        body.Children.Add(Ui.Row("Текст", tp));
        ab.TextChanged += (_, _) => Refresh();
        tb.TextChanged += (_, _) => Refresh();

        body.Children.Add(Ui.Header("Звук"));
        _format = new FormatPanel(s.Encode, doc) { Duration = CurrentDuration };
        _format.Changed += Refresh;
        body.Children.Add(_format);
        if (doc.Effects.Any)
        {
            _fx.Content = "Применить обработку: " + doc.Effects.Summary();
            _fx.IsChecked = true;
            body.Children.Add(_fx.Margin(0, 8, 0, 0));
        }

        body.Children.Add(Ui.Header("Текст"));
        var tl = new StackPanel { Orientation = Orientation.Horizontal };
        _txt.IsChecked = mode != ExportMode.Export || s.Text.Txt;
        _txt.IsEnabled = mode == ExportMode.Export;
        _srt.IsChecked = s.Text.Srt;
        _vtt.IsChecked = s.Text.Vtt;
        tl.Children.Add(_txt);
        tl.Children.Add(_srt.Margin(22, 4, 0, 4));
        tl.Children.Add(_vtt.Margin(22, 4, 0, 4));
        foreach (var c in new[] { _txt, _srt, _vtt }) { c.Checked += (_, _) => Refresh(); c.Unchecked += (_, _) => Refresh(); }
        body.Children.Add(tl);
        body.Children.Add(Ui.Text("SRT и VTT отсчитываются от начала каждого готового файла.", 12, true));
        _zip.IsChecked = s.Text.Zip;
        _zip.ToolTip = "Вместо отдельных звукового и текстового файлов сохраняется один зашифрованный файл. Его открывает только «AudioMark Плеер»; архиватор и обычный плеер его не прочитают";
        _zip.Checked += (_, _) => Refresh();
        _zip.Unchecked += (_, _) => Refresh();
        body.Children.Add(_zip);
        var lockRow = new DockPanel { Margin = new Thickness(27, 0, 0, 4) };
        var lockBtn = Ui.Button("Пароль…", () => { new TrackPasswordDialog(this).ShowDialog(); Refresh(); });
        lockRow.Children.Add(lockBtn.Dock(Dock.Right));
        lockRow.Children.Add(_lock);
        body.Children.Add(lockRow);
        void ShowLock() => lockRow.Visibility = _zip.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _zip.Checked += (_, _) => ShowLock();
        _zip.Unchecked += (_, _) => ShowLock();
        ShowLock();
        if (doc.State.Cues.Length == 0)
            body.Children.Add(Ui.Text("В проекте нет субтитров: текстовые файлы будут содержать только сведения о диапазоне.", 12, true));

        if (host is null && editText is not null && doc.State.Cues.Length > 0)
        {
            var eb = Ui.Button("Проверить и исправить текст…", () => { if (editText(this)) Refresh(); }, false, "edit");
            eb.Margin = new Thickness(0, 8, 0, 0);
            eb.HorizontalAlignment = HorizontalAlignment.Left;
            body.Children.Add(eb);
        }

        body.Children.Add(Ui.Header("Имена файлов"));
        body.Children.Add(_preview);

        var ok = Ui.Button(mode switch { ExportMode.CutFragment => "Сохранить и вырезать", ExportMode.Fragment => "Экспортировать", _ => "Экспортировать" }, Accept, true);
        ok.IsDefault = true;
        _host = host;
        if (host is not null && mode != ExportMode.Export)
        {
            // Окно отрезка: сверху дорожка, под ней слева текст, справа — параметры сохранения.
            _editor = new SegmentEditor(doc, selA, selB, host);
            PreviewKeyDown += (_, e) => { if (_editor.HandleKey(e.Key)) e.Handled = true; };
            _editor.RangeChanged += () => { (_selA, _selB) = (_editor.A, _editor.B); ShowRange(); Refresh(); };
            SetBody(SegmentLayout(this, _editor, body, 590), ok, Ui.Button("Назад", Close));
            Closed += (_, _) => host.Stop();
        }
        else SetBody(body, ok, Ui.Button("Отмена", Close));
        Loaded += (_, _) =>
        {
            Refresh();
            if (mode != ExportMode.Export) { _name.Focus(); _name.SelectAll(); }
        };
    }

    /// <summary>Дорожка во всю ширину окна, под ней — текст отрезка и параметры. Высота — по экрану.</summary>
    internal static FrameworkElement SegmentLayout(Window w, SegmentEditor editor, FrameworkElement right, double rightWidth)
    {
        w.Width = Math.Min(1500, SystemParameters.WorkArea.Width - 40);
        var grid = new Grid { Margin = new Thickness(0, 14, 0, 0), Height = Math.Clamp(SystemParameters.WorkArea.Height - 460, 260, 720) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(rightWidth) });
        editor.TextPanel.Margin = new Thickness(0, 0, 22, 0);
        grid.Children.Add(editor.TextPanel);
        grid.Children.Add(new ScrollViewer { Content = right, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(0, 0, 8, 0) }.At(0, 1));
        var all = new DockPanel();
        all.Children.Add(editor.TrackPanel.Dock(Dock.Top));
        all.Children.Add(grid);
        return all;
    }

    /// <summary>Время отрезка в лекции, его длина и ссылка — по нынешним границам.</summary>
    private void ShowRange()
    {
        var ranges = EditEngine.SourceRanges(_doc.State, _selA, _selB);
        _info.Text = (_mode == ExportMode.CutFragment
                ? "Сначала будут записаны и проверены аудио и текст. Только после успешной записи обоих файлов участок вырезается из проекта.\n"
                : "Выделенный звук и текст сохраняются в файлы. Лекция в проекте не изменяется.\n") +
            $"Время в оригинальной лекции: {string.Join("; ", ranges.Select(r => TextExport.RangeText(r, _doc.SampleRate)))}" +
            (ranges.Count > 1 ? $"  (фрагмент составлен из {ranges.Count} несмежных участков)" : "") +
            $"\nДлительность: {TimeFmt.Hms(_doc.ToSec(_selB - _selA))}";
        _link.Text = ranges.Count > 0 ? YoutubeLink.At(_doc.SourceUrl, _doc.ToSec(ranges[0].Start)) ?? "" : "";
    }

    private (double, int) CurrentDuration()
    {
        var plans = BuildPlans(false);
        return (plans.Sum(p => _doc.ToSec(p.End - p.Start)), plans.Count);
    }

    private TextOptions CurrentText() => new() { Txt = _txt.IsChecked == true, Srt = _srt.IsChecked == true, Vtt = _vtt.IsChecked == true, Zip = _zip.IsChecked == true };

    private DateOnly? _released;

    /// <summary>Номер уже экспортированного отрезка: он сохраняется при переделке.</summary>
    private static string? IdOfFile(IReadOnlyList<string>? files) =>
        files?.FirstOrDefault(f => TrackPackage.IsPackage(f) && File.Exists(f)) is { } old && TrackLibrary.TryReadPackage(old) is { Locked: false } known ? AudioMark.Core.Telegram.Publisher.IdOf(known) : null;

    private string? _trackId; // номер переделанного отрезка: в закрытой группе он заменит прежний

    private List<SavePlan> BuildPlans(bool validate, TrackKey? key = null)
    {
        var st = _doc.State;
        int R = _doc.SampleRate;
        string ad = _audioDir.Text.Trim(), td = _textDir.Text.Trim();
        var enc = _format?.Settings ?? App.Settings.Encode;
        var text = CurrentText();
        var plans = new List<SavePlan>();
        SavePlan Make(long a, long b, string name, int? no = null, int? total = null, string? prefix = null, bool range = true, int? marker = null, string? id = null) =>
            FragmentSaver.Plan(st, R, a, b, name, _doc.Title, ad, td, enc, text, _doc.SubtitleKind, no, total, prefix, range, _doc.SourceUrl, key, marker, _released, id ?? _trackId);

        if (_mode != ExportMode.Export)
        {
            string name = _name.Text.Trim();
            if (name.Length == 0 && !validate) name = "Фрагмент";
            if (name.Length > 0) plans.Add(Make(_selA, _selB, name));
        }
        else if (_scopeAll.IsChecked == true) plans.Add(Make(0, st.Length, _doc.Title, range: false));
        else if (_scopeSel.IsChecked == true) plans.Add(Make(_selA, _selB, _name.Text.Trim().Length > 0 ? _name.Text.Trim() : "Фрагмент"));
        else
        {
            var all = st.GetTracks();
            foreach (var (box, t) in _tracks)
                if (box.IsChecked == true) plans.Add(Make(t.Start, t.End, t.Name, t.Index, all.Count, $"{t.Index:00} ", marker: t.MarkerId, id: validate ? IdOfFile(t.Files) : null));
        }
        return plans;
    }

    private void Refresh()
    {
        if (_format is null) return;
        _trackList.IsEnabled = _scopeTracks.IsChecked == true;
        _format.UpdateEstimate();
        _lock.Text = TrackPasswordStore.On ? "Файл будет закрыт паролем." : "Без пароля: файл откроется в любом «AudioMark Плеере».";
        var plans = BuildPlans(false);
        if (plans.Count == 0) { _preview.Text = "Нечего сохранять: укажите название или отметьте треки."; return; }
        var p = plans[0];
        var lines = new List<string> { p.ResultPath };
        lines.AddRange(p.TextFiles.Select(t => t.Path));
        if (plans.Count > 1) lines.Add($"… и ещё файлов для {plans.Count - 1} тр.");
        _preview.Text = string.Join("\n", lines);
    }

    internal void Accept()
    {
        if (_mode != ExportMode.Export && _name.Text.Trim().Length == 0)
        {
            Dialogs.Info(this, Title, "Введите смысловое название фрагмента — оно станет основой имён файлов.");
            return;
        }
        if (_audioDir.Text.Trim().Length == 0 || _textDir.Text.Trim().Length == 0)
        {
            Dialogs.Info(this, Title, "Укажите папки для аудио и текста.");
            return;
        }
        if (!DateField.Read(this, _date, out _released)) return;
        if (_released != _doc.Released)
        {
            _doc.ReleasedByHand = _released; // исправленная дата запоминается в проекте: у всех отрезков лекции она одна
            _doc.MarkDirty();
        }
        // исправления текста из окна фрагмента сначала сохраняются в проекте, затем попадают в файлы
        if (_editor is not null && _host is not null && _editor.Edits() is { Count: > 0 } edits && !_host.ApplyText(edits))
        {
            Dialogs.Error(this, Title, "Не удалось сохранить исправления текста в проекте.");
            return;
        }
        TrackKey? key = null;
        if (_zip.IsChecked == true)
        {
            try { key = TrackPasswordStore.Key(); }
            catch (InvalidOperationException ex) { Dialogs.Error(this, Title, ex.Message); return; }
        }
        _trackId = _replace.IsChecked == true ? IdOfFile(_previous) : null;
        List<SavePlan> plans;
        try { plans = BuildPlans(true, key); }
        catch (Exception ex) { Dialogs.Error(this, Title, "Некорректный путь: " + ex.Message); return; }
        if (plans.Count == 0) { Dialogs.Info(this, Title, "Не выбрано ни одного отрезка."); return; }
        var dup = plans.GroupBy(p => p.AudioPath, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null)
        {
            Dialogs.Info(this, Title, "Несколько треков получают одинаковое имя файла:\n" + Path.GetFileName(dup.Key) + "\n\nДайте трекам разные названия.");
            return;
        }
        // о файле, который и так переделывают, второй раз не спрашиваем
        List<string> replaces = _replace.IsChecked == true ? _previous : [];
        var existing = plans.SelectMany(p => p.ExistingFiles()).Except(replaces, StringComparer.OrdinalIgnoreCase).ToList();
        if (existing.Count > 0 && !Dialogs.Confirm(this, "Файлы уже существуют",
                "Следующие файлы уже существуют и будут заменены:\n\n" + string.Join("\n", existing.Take(12).Select(Path.GetFileName)) +
                (existing.Count > 12 ? $"\n… и ещё {existing.Count - 12}" : "") + "\n\nЗаменить их?", "Заменить"))
            return;

        var s = App.Settings;
        s.AudioDir = _audioDir.Text.Trim();
        s.TextDir = _textDir.Text.Trim();
        s.Encode = _format.Settings.Clone();
        if (_mode == ExportMode.Export) s.Text = CurrentText();
        else { s.Text.Srt = _srt.IsChecked == true; s.Text.Vtt = _vtt.IsChecked == true; s.Text.Zip = _zip.IsChecked == true; }
        s.Save();
        Result = new ExportRequest
        {
            Plans = plans,
            Encode = _format.Settings.Clone(),
            Replaces = replaces,
            Effects = _doc.Effects.Any && _fx.IsChecked == true ? _doc.Effects.Clone() : null
        };
        Close();
    }
}
