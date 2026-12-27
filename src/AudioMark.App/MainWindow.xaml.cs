using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using AudioMark.Core;
using Track = AudioMark.Core.Track;

namespace AudioMark.App;

public partial class MainWindow : Window
{
    private sealed class Cmd
    {
        public required string Id;
        public required string Title;
        public string? Icon;
        public List<(Key Key, ModifierKeys Mods)> Keys = new();
        public required Action Run;
        public Func<bool>? Can;
        public Func<bool>? Checked;
        public string? Tip;
        public List<MenuItem> Items = new();
        public List<ButtonBase> Buttons = new();

        public string Gesture => Keys.Count == 0 ? "" : GestureText(Keys[0].Key, Keys[0].Mods);
    }

    private readonly Dictionary<string, Cmd> _cmds = new();
    private readonly AudioPlayer _player = new();
    private Document? _doc;
    private Clip? _clipboard;
    private bool _busy, _loop;
    private CancellationTokenSource? _opCts;
    private long _previewOffset;
    private bool _rendering;
    private Cue? _stripCue;
    private bool _updatingScroll, _updatingSelBoxes;
    private List<Cue> _hits = new();
    private int _hitIndex = -1;

    public MainWindow()
    {
        InitializeComponent();
        var s = App.Settings;
        Width = Math.Clamp(s.WindowWidth, MinWidth, SystemParameters.VirtualScreenWidth);
        Height = Math.Clamp(s.WindowHeight, MinHeight, SystemParameters.VirtualScreenHeight);
        if (s.Maximized) WindowState = WindowState.Maximized;
        SourceInitialized += (_, _) => Ui.ApplyChrome(this);
        App.ThemeChanged += () => { Ui.ApplyChrome(this); RefreshCommands(); };

        try
        {
            var dec = System.Windows.Media.Imaging.BitmapDecoder.Create(new Uri("pack://application:,,,/AudioMark.ico"),
                System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
            EmptyLogo.Source = dec.Frames.OrderByDescending(f => f.PixelWidth).First();
        }
        catch { /* без логотипа */ }
        SearchIcon.Content = Icons.Make("zoom", 15);
        VolumeIcon.Content = Icons.Make("volume", 18);
        CueEdit.Content = Icons.Make("edit", 18);

        BuildCommands();
        BuildMenu();
        BuildToolbar();

        Timeline.SubtitleFontSize = s.SubtitleFontSize;
        Timeline.AutoHeight = s.AutoWaveHeight;
        Timeline.UserSubHeight = s.SubtitleLaneHeight;
        Timeline.SubHeightChanged += () => { App.Settings.SubtitleLaneHeight = Timeline.UserSubHeight; Notify(Timeline.UserSubHeight > 0 ? "Высота поля текста изменена. Двойной щелчок по границе — вернуть размер по умолчанию." : "Размер поля текста — по умолчанию."); };
        CueText.FontSize = s.SubtitleFontSize + 2;
        Timeline.ViewChanged += SyncScrollBar;
        Timeline.SelectionChanged += OnSelectionChanged;
        Timeline.UserSeek += OnUserSeek;
        Timeline.CueEditRequested += EditCue;
        Timeline.SplitRequested += pos => SplitAt(pos);
        Timeline.MarkerMoved += (id, isEnd, pos) => Apply(EditEngine.MoveRegionEdge(_doc!.State, id, isEnd, pos), isEnd ? "Перемещение метки конца" : "Перемещение метки начала");
        Timeline.MarkMoved += pos => { OnSelectionChanged(); Notify($"Метка: {Dur(pos)}"); };
        Timeline.RegionClicked += m => { Timeline.SetSelection(m.Pos, m.End); };
        Timeline.TrackRenameRequested += RenameTrack;
        Timeline.ContextRequested += ShowContextMenu;

        ScrollLeft.Content = Icons.Make("left", 17);
        ScrollRight.Content = Icons.Make("right", 17);
        ScrollLeft.Click += (_, _) => Timeline.ScrollBy(-Timeline.ActualWidth * 0.1);
        ScrollRight.Click += (_, _) => Timeline.ScrollBy(Timeline.ActualWidth * 0.1);
        HScroll.ValueChanged += (_, e) => { if (!_updatingScroll) Timeline.SetView(e.NewValue, Timeline.Fpp); };
        VolumeSlider.Value = s.Volume;
        _player.Volume = (float)s.Volume;
        VolumeSlider.ValueChanged += (_, e) => { _player.Volume = (float)e.NewValue; App.Settings.Volume = e.NewValue; };
        _player.Finished += OnPlaybackFinished;

        SearchBox.TextChanged += (_, _) => { SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; RunSearch(true); };
        SearchBox.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { FindStep(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? -1 : 1); e.Handled = true; }
            else if (e.Key == Key.Escape) { SearchBox.Text = ""; Timeline.Focus(); e.Handled = true; }
        };
        foreach (var box in new[] { SelStartBox, SelEndBox })
        {
            box.PreviewKeyDown += (_, e) => { if (e.Key == Key.Enter) { ApplySelBoxes(); Timeline.Focus(); e.Handled = true; } else if (e.Key == Key.Escape) { OnSelectionChanged(); Timeline.Focus(); e.Handled = true; } };
            box.LostKeyboardFocus += (_, _) => ApplySelBoxes();
        }
        CueEdit.Click += (_, _) => { if (_stripCue is not null) EditCue(_stripCue); };
        OpCancel.Click += (_, _) => _opCts?.Cancel();
        EmptyOpen.Click += (_, _) => _cmds["open"].Run();
        EmptyUrl.Click += (_, _) => _cmds["openUrl"].Run();

        Drop += OnDrop;
        DragOver += (_, e) => { e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; };
        Closing += OnClosing;
        SetDocument(null);
        SetStatus("Откройте аудио- или видеофайл (Ctrl+O) либо перетащите его в окно.");
        Loaded += (_, _) => StartAutoUpdate();
    }

    // ================= Команды =================

    private static string GestureText(Key key, ModifierKeys mods)
    {
        string k = key switch
        {
            Key.Space => "Пробел", Key.OemPlus or Key.Add => "+", Key.OemMinus or Key.Subtract => "−", Key.D0 => "0", Key.D1 => "1", Key.D2 => "2", Key.D3 => "3",
            Key.Left => "←", Key.Right => "→", Key.Up => "↑", Key.Down => "↓", Key.Escape => "Esc", Key.Return => "Enter",
            Key.OemOpenBrackets => "[", Key.OemCloseBrackets => "]", Key.PageUp => "PgUp", Key.PageDown => "PgDn",
            _ => key.ToString()
        };
        string m = "";
        if (mods.HasFlag(ModifierKeys.Control)) m += "Ctrl+";
        if (mods.HasFlag(ModifierKeys.Alt)) m += "Alt+";
        if (mods.HasFlag(ModifierKeys.Shift)) m += "Shift+";
        return m + k;
    }

    private void Add(string id, string title, Action run, Func<bool>? can = null, string? icon = null, string? tip = null, Func<bool>? isChecked = null, params (Key, ModifierKeys)[] keys)
    {
        _cmds[id] = new Cmd { Id = id, Title = title, Run = run, Can = can, Icon = icon, Tip = tip, Checked = isChecked, Keys = keys.ToList() };
    }

    private void BuildCommands()
    {
        const ModifierKeys C = ModifierKeys.Control, S = ModifierKeys.Shift, N = ModifierKeys.None, CS = C | S;
        bool Idle() => !_busy;
        bool HasDoc() => _doc is not null && !_busy;
        bool HasSel() => HasDoc() && Timeline.HasSelection;
        bool HasRange() => HasDoc() && (Timeline.HasSelection || Timeline.HasMarks);
        bool HasCues() => HasDoc() && _doc!.State.Cues.Length > 0;

        // Файл
        Add("open", "Открыть…", OpenDialog, Idle, "open", "Открыть аудио, видео или проект", null, (Key.O, C));
        Add("openUrl", "Импорт по ссылке…", ImportUrl, Idle, "link", "Импорт звука и русских субтитров по ссылке YouTube", null, (Key.U, C));
        Add("importSubs", "Импортировать субтитры SRT/VTT…", ImportSubtitles, HasDoc, "subs", null, null, (Key.I, CS));
        Add("transcribe", "Расшифровать звук локальной моделью…", TranscribeAudio, HasDoc, "subs", "Локальное распознавание речи (Parakeet v3 или GigaAM v4) — точнее автоматических субтитров YouTube", null, (Key.F10, N));
        Add("fetchSubs", "Загрузить субтитры по ссылке…", FetchSubtitlesByUrl, HasDoc, "link");
        Add("save", "Сохранить проект", () => SaveProject(false), HasDoc, "save", "Сохранить проект", null, (Key.S, C));
        Add("saveAs", "Сохранить проект как…", () => SaveProject(true), HasDoc, null, null, null, (Key.S, CS));
        Add("saveFragment", "Сохранить фрагмент…", () => SaveFragment(false), HasRange, "savefrag", "Открыть выделенный или отмеченный метками отрезок: прослушать, исправить текст, сохранить. Лекция не изменяется", null, (Key.F, CS));
        Add("cutSave", "Вырезать и сохранить…", () => SaveFragment(true), HasRange, "cutsave", "Сохранить аудио и текст, проверить запись и только затем вырезать участок", null, (Key.X, CS));
        Add("export", "Экспорт…", Export, HasDoc, "export", "Экспорт всей лекции, выделения или размеченных треков", null, (Key.E, CS));
        Add("player", "Плеер отрезков", OpenPlayer, null, "play", "Открыть «AudioMark Плеер»: список экспортированных отрезков, текст и ссылка на YouTube", null, (Key.P, CS));
        Add("close", "Закрыть лекцию", () => { if (ConfirmDiscard()) SetDocument(null); }, HasDoc, null, null, null, (Key.W, C));
        Add("exit", "Выход", Close, null, null, null, null, (Key.F4, ModifierKeys.Alt));

        // Правка
        Add("undo", "Отменить", Undo, () => HasDoc() && _doc!.History.CanUndo, "undo", "Отменить (звук и текст вместе)", null, (Key.Z, C));
        Add("redo", "Повторить", Redo, () => HasDoc() && _doc!.History.CanRedo, "redo", "Повторить", null, (Key.Y, C), (Key.Z, CS));
        Add("cut", "Вырезать", Cut, HasSel, "cut", "Вырезать выделение: звук и текст, со сдвигом", null, (Key.X, C));
        Add("copy", "Копировать", Copy, HasSel, "copy", "Копировать звук и текст", null, (Key.C, C));
        Add("paste", "Вставить", Paste, () => HasDoc() && _clipboard is not null, "paste", "Вставить звук и текст в позицию курсора", null, (Key.V, C));
        Add("delete", "Удалить со сдвигом", DeleteSelection, HasSel, "delete", "Удалить выделение со сдвигом (без буфера обмена)", null, (Key.Delete, N));
        Add("split", "Разделить у курсора", () => SplitAt(CurrentPos()), HasDoc, "split", "Разделить у курсора", null, (Key.I, C), (Key.S, N));
        Add("markIn", "Поставить метку начала", () => MarkStart(), () => HasDoc() && Timeline.MarkIn < 0, "flagin", "Начало отрезка: ставится на курсор, а во время прослушивания — в паузу, которая только что прозвучала", null, (Key.Q, N));
        Add("markOut", "Поставить метку конца", () => MarkEnd(), () => HasDoc() && Timeline.MarkIn >= 0 && Timeline.MarkOut < 0, "flagout", "Конец отрезка: сразу после этого отрезок открывается в отдельном окне", null, (Key.W, N));
        Add("marksOff", "Снять метки", ClearMarks, () => HasDoc() && Timeline.MarkIn >= 0, "flagoff", "Снять метки, чтобы обозначить другой отрезок");
        Add("selectAll", "Выделить всё", () => Timeline.SetSelection(0, _doc!.State.Length), HasDoc, null, null, null, (Key.A, C));
        Add("selectNone", "Снять выделение и метки", () => { ClearMarks(); Timeline.ClearSelection(); }, () => HasDoc() && (Timeline.HasSelection || Timeline.MarkIn >= 0), null, null, null, (Key.D, C));
        Add("selectCue", "Выделить участок реплики под курсором", SelectCueRange, HasCues, null, null, null, (Key.R, N));
        Add("editCue", "Изменить реплику…", () => { if (CueAtCursor() is { } c) EditCue(c); }, () => HasDoc() && CueAtCursor() is not null, "edit", null, null, (Key.F2, N));
        Add("editText", "Редактор текста участка…", EditText, HasCues, "subs", "Редактор текста: реплики выделения (или трека) списком — прослушать и исправить", null, (Key.F4, N));
        Add("addCue", "Добавить реплику на выделение…", AddCue, HasSel, null, null, null);
        Add("nextReview", "Следующая реплика для проверки", () => GoToReview(1), () => HasDoc() && _doc!.State.Cues.Any(c => c.NeedsReview), "warning", null, null, (Key.F8, N));
        Add("prevReview", "Предыдущая реплика для проверки", () => GoToReview(-1), () => HasDoc() && _doc!.State.Cues.Any(c => c.NeedsReview), null, null, null, (Key.F8, S));
        Add("offset", "Общее смещение субтитров…", ShiftSubtitles, HasCues);
        Add("find", "Найти в тексте", () => { SearchBox.Focus(); SearchBox.SelectAll(); }, null, "zoom", null, null, (Key.F, C));
        Add("findNext", "Найти далее", () => FindStep(1), () => _hits.Count > 0, null, null, null, (Key.F3, N));
        Add("findPrev", "Найти ранее", () => FindStep(-1), () => _hits.Count > 0, null, null, null, (Key.F3, S));
        Add("copyLink", "Скопировать ссылку YouTube на это место", () => CopyYoutubeLink(Timeline.HasSelection ? Timeline.SelStart : CurrentPos()), HasDoc, "link", "Ссылка на ролик YouTube с отметкой времени: начало выделения или позиция курсора", null, (Key.L, C));
        Add("setSourceUrl", "Ссылка на ролик YouTube…", SetSourceUrl, HasDoc);
        Add("goto", "Перейти к времени…", GoToTime, HasDoc, null, null, null, (Key.G, C));

        // Инструменты
        Add("toolSelect", "Инструмент «Выделение»", () => SetTool(TimelineTool.Select), null, "select", "Выделение: щелчок ставит курсор, протяжка выделяет участок", () => Timeline.Tool == TimelineTool.Select, (Key.D1, N));
        Add("toolScissors", "Инструмент «Ножницы»", () => SetTool(TimelineTool.Scissors), null, "scissors", "Ножницы: щелчок разрезает запись в этой точке", () => Timeline.Tool == TimelineTool.Scissors, (Key.D2, N));
        Add("toolZoom", "Инструмент «Лупа»", () => SetTool(TimelineTool.Zoom), null, "zoom", "Лупа: щелчок приближает, правая кнопка отдаляет, протяжка — приблизить участок", () => Timeline.Tool == TimelineTool.Zoom, (Key.D3, N));

        // Вид
        Add("zoomIn", "Приблизить", () => Timeline.ZoomCentered(1.6), HasDoc, "zoomin", "Приблизить (также Ctrl+колёсико)", null, (Key.OemPlus, C), (Key.Add, C));
        Add("zoomOut", "Отдалить", () => Timeline.ZoomCentered(1 / 1.6), HasDoc, "zoomout", "Отдалить (также Ctrl+колёсико)", null, (Key.OemMinus, C), (Key.Subtract, C));
        Add("zoomSel", "Приблизить выделение", () => Timeline.ZoomToRange(Timeline.SelStart, Timeline.SelEnd), HasSel, "fitsel", "Показать выделенный участок целиком", null, (Key.E, C));
        Add("zoomAll", "Показать всю лекцию", () => Timeline.ZoomAll(), HasDoc, "fitall", "Показать всю лекцию", null, (Key.D0, C), (Key.NumPad0, C));
        Add("waveAuto", "Автоматическая высота волны", () => { Timeline.AutoHeight = !Timeline.AutoHeight; App.Settings.AutoWaveHeight = Timeline.AutoHeight; Timeline.VerticalGain = 1; }, null, null, null, () => Timeline.AutoHeight);
        Add("subsReset", "Высота поля текста по умолчанию", () => { Timeline.UserSubHeight = -1; App.Settings.SubtitleLaneHeight = -1; }, null);
        Add("waveUp", "Увеличить волну по вертикали", () => Timeline.VerticalGain *= 1.4, HasDoc, null, null, null, (Key.Up, C));
        Add("waveDown", "Уменьшить волну по вертикали", () => Timeline.VerticalGain /= 1.4, HasDoc, null, null, null, (Key.Down, C));
        Add("fontUp", "Крупнее текст субтитров", () => SetSubFont(App.Settings.SubtitleFontSize + 1), null, null, null, null, (Key.OemPlus, CS), (Key.Add, CS));
        Add("fontDown", "Мельче текст субтитров", () => SetSubFont(App.Settings.SubtitleFontSize - 1), null, null, null, null, (Key.OemMinus, CS), (Key.Subtract, CS));
        Add("tracksPanel", "Панель отрезков", () => ToggleTracksPanel(), null, "tracks", "Показать или скрыть список отрезков", () => TracksPanel.Visibility == Visibility.Visible, (Key.F6, N));
        foreach (var (key, title) in App.Themes)
        {
            var k = key;
            Add("theme" + k, "Тема: " + title, () => SetTheme(k), null, null, null, () => App.Settings.Theme == k);
        }

        // Треки
        Add("marker", "Следующая метка отрезка: начало, конец, открыть", MarkNext, HasDoc, null, null, null, (Key.M, N), (Key.B, C));
        Add("markInPause", "Метку на ходу ставить в паузу между фразами", () => { App.Settings.MarkInPause = !App.Settings.MarkInPause; App.Settings.Save(); }, null, null, null, () => App.Settings.MarkInPause);
        Add("aiMark", "Разметить вопросы с помощью ИИ…", AiMarkQuestions, HasCues, "effects", "Локальная модель находит по тексту, где начинаются вопросы, и расставляет отрезки. Метки потом можно поправить", null, (Key.F9, N));
        Add("regionFromSel", "Запомнить выделение как отрезок в списке", RegionFromSelection, HasRange);
        Add("exportRegion", "Открыть текущий отрезок в отдельном окне…", () => { if (CurrentTrack() is { } t) ExportRegion(t); }, () => HasDoc() && CurrentTrack() is not null, "export", null, null, (Key.Return, C));
        Add("removeMarker", "Удалить текущий отрезок (звук остаётся)", RemoveMarkerAtCursor, () => HasDoc() && CurrentTrack() is not null, null, null, null, (Key.M, S));
        Add("renameTrack", "Переименовать текущий отрезок…", () => RenameTrack(CurrentTrack()?.MarkerId), () => HasDoc() && CurrentTrack() is not null, null, null, null, (Key.R, C));
        Add("selectTrack", "Выделить текущий отрезок", () => { if (CurrentTrack() is { } t) Timeline.SetSelection(t.Start, t.End); }, () => HasDoc() && CurrentTrack() is not null, null, null, null, (Key.T, C));
        Add("playTrackStart", "Прослушать начало отрезка", () => { if (CurrentTrack() is { } t) PlayRange(t.Start, Math.Min(t.End, t.Start + Sec(6))); }, () => HasDoc() && CurrentTrack() is not null, null, null, null, (Key.OemOpenBrackets, N));
        Add("playTrackEnd", "Прослушать конец отрезка", () => { if (CurrentTrack() is { } t) PlayRange(Math.Max(t.Start, t.End - Sec(6)), t.End); }, () => HasDoc() && CurrentTrack() is not null, null, null, null, (Key.OemCloseBrackets, N));
        Add("prevTrack", "К началу предыдущего отрезка", () => JumpTrack(-1), HasDoc, null, null, null, (Key.PageUp, N));
        Add("nextTrack", "К началу следующего отрезка", () => JumpTrack(1), HasDoc, null, null, null, (Key.PageDown, N));

        // Воспроизведение
        Add("play", "Воспроизвести / пауза", PlayPause, HasDocAny, "play", "Воспроизведение: выделенный участок, а без выделения — с курсора. Повторное нажатие — пауза", null, (Key.Space, N));
        Add("playSel", "Прослушать отрезок или выделение с начала", () => { if (Timeline.HasSelection) PlayRange(Timeline.SelStart, Timeline.SelEnd); else PlayRange(Timeline.MarkIn, Timeline.MarkOut); }, () => _doc is not null && (Timeline.HasSelection || Timeline.HasMarks), "playsel", "Прослушать только выделенный или отмеченный метками участок", null, (Key.Space, S));
        Add("stop", "Остановить", () => StopPlayback(), () => _player.IsActive, "stop", "Остановить", null, (Key.Escape, N));
        Add("loop", "Повтор", () => { _loop = !_loop; RefreshCommands(); SetStatus(_loop ? "Повтор включён: выделение (или вся запись) проигрывается по кругу." : "Повтор выключен."); }, null, "loop", "Повтор: проигрывать выделение по кругу", () => _loop, (Key.L, N));
        Add("home", "В начало", () => Seek(0), HasDocAny, null, null, null, (Key.Home, N));
        Add("end", "В конец", () => Seek(_doc!.State.Length), HasDocAny, null, null, null, (Key.End, N));
        Add("back1", "Назад на 1 секунду", () => Seek(CurrentPos() - Sec(1)), HasDocAny, null, null, null, (Key.Left, N));
        Add("fwd1", "Вперёд на 1 секунду", () => Seek(CurrentPos() + Sec(1)), HasDocAny, null, null, null, (Key.Right, N));
        Add("back5", "Назад на 5 секунд", () => Seek(CurrentPos() - Sec(5)), HasDocAny, null, null, null, (Key.Left, S));
        Add("fwd5", "Вперёд на 5 секунд", () => Seek(CurrentPos() + Sec(5)), HasDocAny, null, null, null, (Key.Right, S));
        Add("prevCue", "К предыдущей реплике", () => JumpCue(-1), HasDocAny, null, null, null, (Key.Left, C));
        Add("nextCue", "К следующей реплике", () => JumpCue(1), HasDocAny, null, null, null, (Key.Right, C));

        // Эффекты и справка
        Add("trackPassword", "Пароль для файлов .amtrack…", () => new TrackPasswordDialog(this).ShowDialog());
        Add("telegram", "Выпуски в Telegram…", () => new TelegramWindow(this).ShowDialog(), Idle, "send", "Отправить зашифрованные отрезки в закрытую группу Telegram и получить ключ для слушателей", null, (Key.T, CS));
        Add("openTracks", "Открывать .amtrack двойным щелчком в редакторе", () => { App.Settings.OpenTrackFiles = !App.Settings.OpenTrackFiles; App.Settings.Save(); if (!AppSettings.IsTest) TrackFileType.ApplyEditor(App.Settings.OpenTrackFiles, true); }, null, null, null, () => App.Settings.OpenTrackFiles);
        Add("effects", "Обработка звука…", ShowEffects, HasDoc, "effects", "Необязательная обработка: громкость, нормализация, фейды, шумоподавление, эквалайзер", null, (Key.F7, N));
        Add("help", "Инструкция", OpenManual, null, "info", null, null, (Key.F1, N));
        Add("journal", "Журнал операций…", ShowJournal, HasDoc);
        Add("clearCache", "Очистить кеш волны…", ClearCache, Idle);
        Add("checkUpdate", "Проверить обновления…", () => CheckUpdatesManually(), null);
        Add("autoUpdate", "Обновлять автоматически", () => { App.Settings.AutoUpdate = !App.Settings.AutoUpdate; App.Settings.Save(); Notify(App.Settings.AutoUpdate ? "Автообновление включено: новые версии с GitHub скачиваются сами и устанавливаются при закрытии программы." : "Автообновление выключено. Проверить вручную: «Справка → Проверить обновления»."); }, null, null, null, () => App.Settings.AutoUpdate);
        Add("about", "О программе", () => new AboutDialog(this).ShowDialog());

        bool HasDocAny() => _doc is not null;
    }

    private void BuildMenu()
    {
        (string, string[])[] menus =
        [
            ("_Файл", ["open", "openUrl", "importSubs", "setSourceUrl", "-", "save", "saveAs", "-", "saveFragment", "cutSave", "export", "telegram", "trackPassword", "openTracks", "player", "-", "#recent", "-", "close", "exit"]),
            ("_Правка", ["undo", "redo", "-", "cut", "copy", "paste", "delete", "split", "-", "selectAll", "selectNone", "selectCue", "goto", "copyLink", "-", "find", "findNext", "findPrev"]),
            ("_Субтитры", ["editText", "editCue", "addCue", "-", "nextReview", "prevReview", "-", "transcribe", "importSubs2", "fetchSubs", "offset", "-", "fontUp", "fontDown"]),
            ("_Отрезки", ["markIn", "markOut", "marksOff", "marker", "markInPause", "-", "aiMark", "regionFromSel", "exportRegion", "-", "removeMarker", "renameTrack", "selectTrack", "-", "playTrackStart", "playTrackEnd", "prevTrack", "nextTrack", "-", "tracksPanel"]),
            ("_Вид", ["toolSelect", "toolScissors", "toolZoom", "-", "zoomIn", "zoomOut", "zoomSel", "zoomAll", "-", "waveAuto", "waveUp", "waveDown", "subsReset", "-", "tracksPanel", "-", "themeCoffee", "themeSpruce", "themeMidnight", "themeClaude", "themePaper"]),
            ("В_оспроизведение", ["play", "playSel", "stop", "loop", "-", "home", "end", "back1", "fwd1", "back5", "fwd5", "prevCue", "nextCue"]),
            ("_Звук", ["effects"]),
            ("_Справка", ["help", "journal", "clearCache", "-", "checkUpdate", "autoUpdate", "-", "about"]),
        ];
        _cmds["importSubs2"] = _cmds["importSubs"];
        foreach (var (title, ids) in menus)
        {
            var top = new MenuItem { Header = title };
            foreach (var id in ids)
            {
                if (id == "-") { top.Items.Add(new Separator()); continue; }
                if (id == "#recent")
                {
                    var recent = new MenuItem { Header = "Недавние" };
                    top.SubmenuOpened += (_, _) => FillRecent(recent);
                    recent.Items.Add(new MenuItem { Header = "(пусто)", IsEnabled = false });
                    top.Items.Add(recent);
                    continue;
                }
                top.Items.Add(MakeMenuItem(_cmds[id]));
            }
            top.SubmenuOpened += (_, _) => RefreshCommands();
            MainMenu.Items.Add(top);
        }
        _cmds.Remove("importSubs2");
    }

    private MenuItem MakeMenuItem(Cmd c, string? title = null)
    {
        var mi = new MenuItem { Header = title ?? c.Title, InputGestureText = c.Gesture };
        if (c.Icon is not null) mi.Icon = Icons.Make(c.Icon, 17);
        mi.Click += (_, _) => { if (c.Can?.Invoke() ?? true) c.Run(); };
        c.Items.Add(mi);
        return mi;
    }

    private void FillRecent(MenuItem recent)
    {
        recent.Items.Clear();
        foreach (var p in App.Settings.Recent.Where(File.Exists))
        {
            var mi = new MenuItem { Header = Path.GetFileName(p).Replace("_", "__"), ToolTip = p };
            mi.Click += (_, _) => OpenPath(p);
            recent.Items.Add(mi);
        }
        if (recent.Items.Count == 0) recent.Items.Add(new MenuItem { Header = "(пусто)", IsEnabled = false });
    }

    private void BuildToolbar()
    {
        string[] ids = ["open", "openUrl", "save", "|", "undo", "redo", "|", "toolSelect", "toolScissors", "toolZoom", "|", "cut", "copy", "paste", "delete", "split", "|",
            "markIn", "markOut", "marksOff", "tracksPanel", "editText", "|", "zoomIn", "zoomOut", "zoomSel", "zoomAll", "|", "saveFragment", "cutSave", "export", "telegram", "player", "|", "effects"];
        foreach (var id in ids)
        {
            if (id == "|") { ToolBarPanel.Children.Add(ToolSeparator()); continue; }
            ToolBarPanel.Children.Add(MakeToolButton(_cmds[id]));
        }
        foreach (var id in new[] { "play", "stop", "playSel", "loop" })
        {
            var b = MakeToolButton(_cmds[id], id == "play" ? 26 : 20);
            if (id == "play") { b.Width = 48; b.Height = 44; }
            else { b.Width = 40; b.Height = 40; }
            TransportPanel.Children.Add(b);
        }
    }

    private static Border ToolSeparator()
    {
        var b = new Border { Width = 1, Height = 22, Margin = new Thickness(7, 0, 7, 0) };
        b.SetResourceReference(Border.BackgroundProperty, "Border");
        return b;
    }

    private ButtonBase MakeToolButton(Cmd c, double iconSize = 20)
    {
        ButtonBase b = c.Checked is not null ? new ToggleButton() : new Button();
        b.Style = (Style)FindResource("ToolBtn");
        b.Content = Icons.Make(c.Icon ?? "info", iconSize);
        b.ToolTip = (c.Tip ?? c.Title) + (c.Gesture.Length > 0 ? $"  ({c.Gesture})" : "");
        b.Click += (_, _) =>
        {
            if (c.Can?.Invoke() ?? true) c.Run();
            RefreshCommands();
            Timeline.Focus();
        };
        c.Buttons.Add(b);
        return b;
    }

    private void RefreshCommands()
    {
        foreach (var c in _cmds.Values)
        {
            bool can = c.Can?.Invoke() ?? true;
            bool? chk = c.Checked?.Invoke();
            foreach (var mi in c.Items)
            {
                mi.IsEnabled = can;
                if (chk is not null) mi.IsChecked = chk.Value;
            }
            foreach (var b in c.Buttons)
            {
                b.IsEnabled = can;
                if (b is ToggleButton tb) tb.IsChecked = chk == true;
            }
        }
        if (_doc is not null)
        {
            var h = _doc.History;
            foreach (var mi in _cmds["undo"].Items) mi.Header = h.CanUndo ? $"Отменить: {Short(h.UndoName!)}" : "Отменить";
            foreach (var mi in _cmds["redo"].Items) mi.Header = h.CanRedo ? $"Повторить: {Short(h.RedoName!)}" : "Повторить";
        }
        var play = _cmds["play"].Buttons.FirstOrDefault();
        if (play is not null)
        {
            bool playing = _player.IsPlaying;
            if (!Equals(play.Tag, playing))
            {
                play.Tag = playing;
                play.Content = Icons.Make(playing ? "pause" : "play", 26);
                play.SetResourceReference(ForegroundProperty, playing ? "Playhead" : "Text");
            }
        }
        static string Short(string s) => s.Length > 44 ? s[..44] + "…" : s;
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (e.Handled) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LeftAlt or Key.RightAlt) return;
        if (MainMenu.IsKeyboardFocusWithin) return;
        if (Keyboard.FocusedElement is TextBoxBase)
        {
            bool fn = key is >= Key.F1 and <= Key.F12;
            bool ctrlCmd = mods.HasFlag(ModifierKeys.Control) && key is not (Key.Z or Key.Y or Key.X or Key.C or Key.V or Key.A or Key.Left or Key.Right or Key.Home or Key.End or Key.Back or Key.Delete);
            if (!fn && !ctrlCmd) return;
        }
        if (mods == ModifierKeys.Alt && key != Key.F4) return;
        foreach (var c in _cmds.Values)
        {
            if (!c.Keys.Any(k => k.Key == key && k.Mods == mods)) continue;
            if (c.Id == "exit") return;
            e.Handled = true;
            if (c.Can?.Invoke() ?? true)
            {
                c.Run();
                RefreshCommands();
            }
            return;
        }
        if (key == Key.Return && mods == ModifierKeys.None && Keyboard.FocusedElement is TimelineView && _cmds["editCue"].Can!())
        {
            e.Handled = true;
            _cmds["editCue"].Run();
        }
    }

    // ================= Обновление интерфейса =================

    private long Sec(double s) => _doc is null ? 0 : _doc.ToFrames(s);
    private long CurrentPos() => _player.IsActive && !_player.IsFilePreview ? _player.Position : Timeline.CursorPos;
    private Cue? CueAtCursor() => _doc?.State.CueAt(CurrentPos());
    /// <summary>Отрезок, в котором стоит курсор (самый короткий, если отрезки вложены), иначе null.</summary>
    private Track? CurrentTrack()
    {
        if (_doc is null) return null;
        long pos = CurrentPos();
        return _doc.State.GetTracks().Where(t => t.Start <= pos && pos < t.End).OrderBy(t => t.Length).FirstOrDefault();
    }

    private void SetStatus(string text) => StatusText.Text = text;

    private void SetDocument(Document? doc)
    {
        StopPlayback();
        var old = _doc;
        _doc = doc;
        _clipboard = null;
        if (old is not null) { old.Changed -= OnDocChanged; old.Dispose(); }
        if (doc is not null) doc.Changed += OnDocChanged;
        Timeline.Doc = doc;
        EmptyState.Visibility = doc is null ? Visibility.Visible : Visibility.Collapsed;
        Timeline.Visibility = doc is null ? Visibility.Hidden : Visibility.Visible;
        HScroll.Visibility = doc is null ? Visibility.Hidden : Visibility.Visible;
        if (doc is not null && (App.Settings.ShowTracksPanel || doc.State.Markers.Length > 0)) TracksPanel.Visibility = Visibility.Visible;
        if (doc is null) TracksPanel.Visibility = Visibility.Collapsed;
        RunSearch(false);
        OnDocChanged();
        Timeline.Focus();
    }

    private void OnDocChanged()
    {
        Timeline.OnStateChanged();
        UpdateTitle();
        UpdateTracksPanel();
        RunSearch(false);
        UpdateCueStrip(true);
        RefreshCommands();
        TimeTotal.Text = _doc is null ? "" : "/ " + TimeFmt.Hms(_doc.ToSec(_doc.State.Length));
    }

    private void UpdateTitle()
    {
        if (_doc is null) { Title = "AudioMark"; return; }
        var proj = _doc.ProjectPath is null ? "" : $" — {Path.GetFileName(_doc.ProjectPath)}";
        Title = $"{(_doc.Dirty ? "● " : "")}{_doc.Title}{proj} — AudioMark";
    }

    private string SourceSummary()
    {
        if (_doc is null) return "";
        var i = _doc.Audio.Info;
        string subs = _doc.SubtitleKind switch
        {
            SubtitleKind.Author => "субтитры: авторские",
            SubtitleKind.Auto => "субтитры: АВТОМАТИЧЕСКИЕ (возможны ошибки)",
            SubtitleKind.AutoTranslated => "субтитры: АВТОМАТИЧЕСКИЙ ПЕРЕВОД",
            SubtitleKind.Manual => "субтитры: из файла " + Path.GetFileName(_doc.SubtitlePath ?? ""),
            _ => "субтитров нет"
        };
        if (_doc.State.Cues.Length > 0) subs += $" ({_doc.State.Cues.Length})";
        int review = _doc.State.Cues.Count(c => c.NeedsReview);
        return $"{Path.GetFileName(i.Path)} · {i.Describe()} · {TimeFmt.Hms(i.Duration)} · {subs}" +
               (review > 0 ? $" · для проверки: {review} (F8)" : "") + (_doc.Effects.Any ? $" · обработка при экспорте: {_doc.Effects.Summary()}" : "");
    }

    private void SyncScrollBar()
    {
        if (_doc is null) return;
        _updatingScroll = true;
        double view = Timeline.ViewFrames;
        HScroll.Minimum = 0;
        HScroll.Maximum = Math.Max(0, _doc.State.Length - view + 24 * Timeline.Fpp);
        HScroll.ViewportSize = view;
        HScroll.LargeChange = view * 0.9;
        HScroll.SmallChange = view * 0.05;
        HScroll.Value = Timeline.ScrollFrames;
        _updatingScroll = false;
        ScrollLeft.IsEnabled = Timeline.ScrollFrames > 0.5;
        ScrollRight.IsEnabled = Timeline.ScrollFrames < HScroll.Maximum - 0.5 * Timeline.Fpp;
        double secPerScreen = view / _doc.SampleRate;
        ZoomInfo.Text = secPerScreen >= 120 ? $"на экране {secPerScreen / 60:0.#} мин" : secPerScreen >= 1 ? $"на экране {secPerScreen:0.#} с" : $"на экране {secPerScreen * 1000:0} мс";
    }

    private void OnSelectionChanged()
    {
        if (_doc is null)
        {
            TimeNow.Text = "00:00:00.000";
            SelStartBox.Text = SelEndBox.Text = "";
            SelLen.Text = "—";
            return;
        }
        _updatingSelBoxes = true;
        SelLabel.Text = Timeline.HasMarks && !Timeline.HasSelection ? "Отрезок" : "Выделение";
        if (Timeline.HasSelection)
        {
            SelStartBox.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.SelStart));
            SelEndBox.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.SelEnd));
            SelLen.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.SelEnd - Timeline.SelStart));
        }
        else if (Timeline.HasMarks)
        {
            SelStartBox.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.MarkIn));
            SelEndBox.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.MarkOut));
            SelLen.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.MarkOut - Timeline.MarkIn));
        }
        else
        {
            SelStartBox.Text = SelEndBox.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.CursorPos));
            SelLen.Text = "—";
        }
        _updatingSelBoxes = false;
        if (!_player.IsActive) TimeNow.Text = TimeFmt.HmsMs(_doc.ToSec(Timeline.CursorPos));
        UpdateCueStrip(false);
        RefreshCommands();
    }

    private void ApplySelBoxes()
    {
        if (_doc is null || _updatingSelBoxes) return;
        if (TimeFmt.TryParse(SelStartBox.Text, out double a) && TimeFmt.TryParse(SelEndBox.Text, out double b))
        {
            long fa = _doc.ToFrames(a), fb = _doc.ToFrames(b);
            if (Timeline.HasMarks && !Timeline.HasSelection)
            {
                // время показано с точностью до миллисекунды: край сдвигается, только если его действительно изменили
                if (SelStartBox.Text == TimeFmt.HmsMs(_doc.ToSec(Timeline.MarkIn))) fa = Timeline.MarkIn;
                if (SelEndBox.Text == TimeFmt.HmsMs(_doc.ToSec(Timeline.MarkOut))) fb = Timeline.MarkOut;
                if (fb - fa >= Sec(0.2) && (fa, fb) != (Timeline.MarkIn, Timeline.MarkOut)) Timeline.SetMarks(fa, fb); else OnSelectionChanged();
                return;
            }
            if (fb > fa)
            {
                if (fa != Timeline.SelStart || fb != Timeline.SelEnd) Timeline.SetSelection(fa, fb, true);
                return;
            }
            if (fa != Timeline.CursorPos || Timeline.HasSelection) Timeline.SetCursor(fa);
            return;
        }
        OnSelectionChanged();
    }

    private void UpdateCueStrip(bool force)
    {
        var cue = _doc?.State.CueAt(CurrentPos());
        if (!force && ReferenceEquals(cue, _stripCue)) return;
        _stripCue = cue;
        if (_doc is null) { CueText.Text = ""; CueTime.Text = ""; CueEdit.Visibility = Visibility.Hidden; StatusTextDefault(); return; }
        CueEdit.Visibility = cue is null ? Visibility.Hidden : Visibility.Visible;
        if (cue is null)
        {
            CueTime.Text = "";
            CueText.Text = _doc.State.Cues.Length == 0 ? "Субтитров нет. Звук можно редактировать как обычно; текст можно добавить через «Субтитры → Импортировать субтитры SRT/VTT»." : "";
            CueText.SetResourceReference(TextBlock.ForegroundProperty, "TextDim");
        }
        else
        {
            CueTime.Text = $"{TimeFmt.HmsMs(_doc.ToSec(cue.Start))} – {TimeFmt.HmsMs(_doc.ToSec(cue.End))}" + (cue.NeedsReview ? "\n⚠ проверьте текст (F2)" : "");
            CueText.Text = cue.Text;
            CueText.SetResourceReference(TextBlock.ForegroundProperty, cue.NeedsReview ? "Review" : "Text");
        }
        StatusTextDefault();
    }

    private string? _stickyStatus;
    private void StatusTextDefault()
    {
        if (_busy) return;
        if (_stickyStatus is not null) { StatusText.Text = _stickyStatus; _stickyStatus = null; return; }
        if (_doc is not null) StatusText.Text = SourceSummary();
    }

    /// <summary>Сообщение, которое показывается в строке состояния до следующего действия пользователя.</summary>
    private void Notify(string text)
    {
        _stickyStatus = null;
        StatusText.Text = text;
    }

    private void UpdateTracksPanel()
    {
        TracksList.Children.Clear();
        if (_doc is null || TracksPanel.Visibility != Visibility.Visible) return;
        if (_doc.State.GetTracks().Count == 0)
            TracksList.Children.Add(Ui.Text("Список пуст. «Отрезки → Разметить вопросы с помощью ИИ» (F9) расставит отрезки по вопросам автоматически. Вручную: M — начало, M — конец, отрезок сразу открывается в отдельном окне.", 12.5, true).Margin(6, 6, 6, 0));
        foreach (var t in _doc.State.GetTracks())
        {
            var track = t;
            var card = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 6, 8), Margin = new Thickness(0, 0, 0, 6), BorderThickness = new Thickness(1), Cursor = Cursors.Hand };
            card.SetResourceReference(Border.BackgroundProperty, "PanelAlt");
            card.SetResourceReference(Border.BorderBrushProperty, "Border");
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition());
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var sp = new StackPanel();
            var name = Ui.Text($"{(t.Done ? "✓ " : "")}{t.Index}. {t.Name}", 13.5, false, true);
            name.SetResourceReference(TextBlock.ForegroundProperty, t.Done ? "TextDim" : "MarkerBrush");
            sp.Children.Add(name);
            var times = Ui.Text($"{TimeFmt.Hms(_doc.ToSec(t.Start))} – {TimeFmt.Hms(_doc.ToSec(t.End))} · {TimeFmt.Hms(_doc.ToSec(t.Length))}" + (t.Done ? "\nэкспортирован" : ""), 12, true);
            times.FontFamily = (FontFamily)FindResource("MonoFont");
            sp.Children.Add(times);
            g.Children.Add(sp);
            var btns = new StackPanel { Orientation = Orientation.Horizontal };
            ButtonBase Small(string icon, string tip, Action a)
            {
                var b = new Button { Style = (Style)FindResource("ToolBtn"), Width = 30, Height = 30, Content = Icons.Make(icon, 15), ToolTip = tip };
                b.Click += (_, e) => { e.Handled = true; a(); };
                return b;
            }
            btns.Children.Add(Small("play", "Прослушать начало отрезка", () => PlayRange(track.Start, Math.Min(track.End, track.Start + Sec(6)))));
            btns.Children.Add(Small("playsel", "Прослушать конец отрезка", () => PlayRange(Math.Max(track.Start, track.End - Sec(6)), track.End)));
            btns.Children.Add(Small("link", "Скопировать ссылку YouTube на начало отрезка", () => CopyYoutubeLink(track.Start)));
            btns.Children.Add(Small("edit", "Переименовать отрезок", () => RenameTrack(track.MarkerId)));
            if (track.MarkerId is int mid)
                btns.Children.Add(Small("close", "Удалить отрезок из списка (звук лекции не удаляется)", () => Apply(EditEngine.RemoveMarker(_doc.State, mid), "Удаление отрезка")));
            g.Children.Add(btns.At(0, 1));
            var exportBtn = Ui.Button("Открыть…", () => ExportRegion(track), true, "export");
            exportBtn.Margin = new Thickness(0, 8, 0, 0);
            exportBtn.MinHeight = 28;
            exportBtn.Padding = new Thickness(12, 3, 12, 3);
            exportBtn.HorizontalAlignment = HorizontalAlignment.Left;
            exportBtn.Focusable = false;
            exportBtn.ToolTip = "Открыть отрезок: волна, весь текст с правкой, прослушивание и экспорт звука с текстом";
            sp.Children.Add(exportBtn);
            card.Child = g;
            card.MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2) RenameTrack(track.MarkerId);
                else { Timeline.SetSelection(track.Start, track.End); Timeline.ZoomToRange(track.Start, track.End); }
            };
            TracksList.Children.Add(card);
        }
    }

    private void ToggleTracksPanel()
    {
        bool show = TracksPanel.Visibility != Visibility.Visible;
        TracksPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        App.Settings.ShowTracksPanel = show;
        UpdateTracksPanel();
    }

    private void SetTool(TimelineTool tool)
    {
        Timeline.Tool = tool;
        Notify(tool switch
        {
            TimelineTool.Scissors => "Ножницы: щёлкните по волне или тексту, чтобы разрезать запись в этой точке. Клавиша 1 — вернуться к выделению.",
            TimelineTool.Zoom => "Лупа: щелчок — приблизить, правая кнопка или Shift+щелчок — отдалить, протяжка — приблизить участок.",
            _ => "Выделение: щелчок ставит курсор, протяжка выделяет участок, щелчок по реплике переходит к её началу."
        });
    }

    private void SetSubFont(double size)
    {
        size = Math.Clamp(size, 10, 28);
        App.Settings.SubtitleFontSize = size;
        Timeline.SubtitleFontSize = size;
        CueText.FontSize = size + 2;
        Notify($"Размер текста субтитров: {size:0}");
    }

    private void SetTheme(string name)
    {
        App.ApplyTheme(name);
        App.Settings.Save();
    }

    // ================= Поиск =================

    private static string Norm(string s) => s.ToLowerInvariant().Replace('ё', 'е');

    private void RunSearch(bool jump)
    {
        Timeline.SearchHits.Clear();
        Timeline.ActiveHit = null;
        _hits = new List<Cue>();
        _hitIndex = -1;
        var q = Norm(SearchBox.Text.Trim());
        if (_doc is not null && q.Length >= 2)
        {
            _hits = _doc.State.Cues.Where(c => Norm(c.Text).Contains(q)).ToList();
            foreach (var c in _hits) Timeline.SearchHits.Add(c.Id);
        }
        SearchCount.Text = q.Length < 2 ? "" : _hits.Count == 0 ? "нет" : $"{_hits.Count}";
        Timeline.InvalidateVisual();
        if (jump && _hits.Count > 0)
        {
            long pos = Timeline.CursorPos;
            _hitIndex = Math.Max(0, _hits.FindIndex(c => c.Start >= pos)) - 1;
            FindStep(1, false);
        }
    }

    private void FindStep(int dir, bool focusTimeline = true)
    {
        if (_doc is null || _hits.Count == 0) return;
        _hitIndex = ((_hitIndex + dir) % _hits.Count + _hits.Count) % _hits.Count;
        var cue = _hits[_hitIndex];
        Timeline.ActiveHit = cue.Id;
        // если масштаб слишком мелкий, чтобы прочитать текст, приближаем к найденной реплике
        if ((cue.End - cue.Start) / Timeline.Fpp < 120)
            Timeline.SetView(cue.Start - Timeline.ActualWidth * 0.3 * (cue.End - cue.Start) / 260.0, (cue.End - cue.Start) / 260.0);
        Timeline.SetCursor(cue.Start);
        SearchCount.Text = $"{_hitIndex + 1} / {_hits.Count}";
        if (_player.IsPlaying) OnUserSeek(cue.Start);
    }

    // ================= Контекстное меню =================

    private void ShowContextMenu(TimelineHit hit)
    {
        if (_doc is null || _busy) return;
        var menu = new ContextMenu();
        void Item(string title, Action a, string? icon = null, bool enabled = true)
        {
            var mi = new MenuItem { Header = title, IsEnabled = enabled };
            if (icon is not null) mi.Icon = Icons.Make(icon, 17);
            mi.Click += (_, _) => { a(); RefreshCommands(); };
            menu.Items.Add(mi);
        }
        void CmdItem(string id, string? title = null)
        {
            var c = _cmds[id];
            var mi = new MenuItem { Header = title ?? c.Title, InputGestureText = c.Gesture, IsEnabled = c.Can?.Invoke() ?? true };
            if (c.Icon is not null) mi.Icon = Icons.Make(c.Icon, 17);
            mi.Click += (_, _) => { c.Run(); RefreshCommands(); };
            menu.Items.Add(mi);
        }
        string at = TimeFmt.Hms(_doc.ToSec(hit.Frame));
        void MarkItems()
        {
            if (Timeline.MarkIn < 0) Item($"Поставить метку начала здесь ({at})", () => MarkStart(hit.Frame), "flagin");
            else if (Timeline.MarkOut < 0) Item($"Поставить метку конца здесь ({at})", () => MarkEnd(hit.Frame), "flagout");
            else Item("Открыть отрезок между метками…", OpenMarked, "savefrag");
            if (Timeline.MarkIn >= 0) CmdItem("marksOff");
        }

        if (hit.Zone == TimelineZone.Markers)
        {
            var track = hit.Marker is null ? null : _doc.State.GetTracks().FirstOrDefault(t => t.MarkerId == hit.Marker.Id);
            if (track is not null)
            {
                Item($"Открыть «{track.Name}» в отдельном окне…", () => ExportRegion(track), "export");
                Item("Скопировать ссылку YouTube на начало отрезка", () => CopyYoutubeLink(track.Start), "link");
                Item("Переименовать отрезок…", () => RenameTrack(track.MarkerId), "edit");
                Item("Поставить метки по этому отрезку", () => MarksFrom(track), "flagin");
                Item("Выделить отрезок", () => Timeline.SetSelection(track.Start, track.End));
                Item("Прослушать начало отрезка", () => PlayRange(track.Start, Math.Min(track.End, track.Start + Sec(6))), "play");
                Item("Прослушать конец отрезка", () => PlayRange(Math.Max(track.Start, track.End - Sec(6)), track.End), "playsel");
                if (track.MarkerId is int mid)
                    Item("Удалить отрезок (звук остаётся)", () => Apply(EditEngine.RemoveMarker(_doc.State, mid), "Удаление отрезка"), "close");
                menu.Items.Add(new Separator());
            }
            MarkItems();
        }
        else
        {
            if (hit.Cue is { } cue)
            {
                Item("Изменить реплику…", () => EditCue(cue), "edit");
                Item("Выделить участок реплики", () => Timeline.SetSelection(cue.Start, cue.End));
                Item("Прослушать реплику", () => PlayRange(cue.Start, cue.End), "play");
                if (cue.NeedsReview) Item("Снять пометку «требует проверки»", () => Apply(EditEngine.UpdateCue(_doc.State, cue.Id, cue.Start, cue.End, cue.Text, false), "Реплика проверена"));
                Item("Удалить реплику (только текст)", () => Apply(EditEngine.RemoveCue(_doc.State, cue.Id), "Удаление реплики"), "close");
                menu.Items.Add(new Separator());
            }
            var region = _doc.State.GetTracks().Where(t => t.Start <= hit.Frame && hit.Frame < t.End).OrderBy(t => t.Length).FirstOrDefault();
            if (region is not null)
            {
                Item($"Открыть «{region.Name}» в отдельном окне…", () => ExportRegion(region), "export");
                Item("Скопировать ссылку YouTube на начало отрезка", () => CopyYoutubeLink(region.Start), "link");
                Item("Переименовать отрезок…", () => RenameTrack(region.MarkerId), "edit");
                Item("Поставить метки по этому отрезку", () => MarksFrom(region), "flagin");
                Item("Прослушать отрезок", () => PlayRange(region.Start, region.End), "play");
                if (region.MarkerId is int rid)
                    Item("Удалить отрезок (звук остаётся)", () => Apply(EditEngine.RemoveMarker(_doc.State, rid), "Удаление отрезка"), "close");
                menu.Items.Add(new Separator());
            }
            bool inSel = Timeline.HasSelection && hit.Frame >= Timeline.SelStart && hit.Frame <= Timeline.SelEnd && region is null;
            if (inSel)
            {
                CmdItem("playSel");
                CmdItem("cut");
                CmdItem("copy");
                CmdItem("delete");
                menu.Items.Add(new Separator());
                CmdItem("saveFragment");
                CmdItem("cutSave");
                menu.Items.Add(new Separator());
                CmdItem("editText");
                CmdItem("regionFromSel");
                CmdItem("zoomSel");
                CmdItem("addCue");
            }
            else
            {
                Item($"Воспроизвести отсюда ({at})", () => { Timeline.SetCursor(hit.Frame, true, false); StartPlay(hit.Frame); }, "play");
                Item($"Скопировать ссылку YouTube на это место", () => CopyYoutubeLink(hit.Frame), "link");
                Item("Разделить здесь", () => SplitAt(hit.Frame), "split");
                MarkItems();
                Item("Вставить здесь", () => PasteAt(hit.Frame), "paste", _clipboard is not null);
            }
        }
        menu.PlacementTarget = Timeline;
        menu.IsOpen = true;
    }

    // ================= Окно =================

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0 || _busy) return;
        var f = files[0];
        var ext = Path.GetExtension(f).ToLowerInvariant();
        if (ext is ".srt" or ".vtt" && _doc is not null) ImportSubtitlesFrom(f);
        else OpenPath(f);
    }

    public void OpenPathFromCommandLine(string path) => Dispatcher.BeginInvoke(() => OpenPath(path));

    private bool ConfirmDiscard()
    {
        if (_doc is null || !_doc.Dirty) return true;
        int r = Dialogs.Choose(this, "Несохранённые изменения", $"Сохранить изменения в проекте «{_doc.Title}»?\n\nИсходные файлы лекции не изменяются в любом случае.", "Сохранить", "Не сохранять");
        if (r == 0) return SaveProject(false);
        return r == 1;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_busy)
        {
            if (!Dialogs.Confirm(this, "Операция выполняется", "Сейчас выполняется фоновая операция. Прервать её и закрыть программу?", "Прервать и закрыть", "Продолжить работу")) { e.Cancel = true; return; }
            _opCts?.Cancel();
        }
        if (!ConfirmDiscard()) { e.Cancel = true; return; }
        _player.Dispose();
        var s = App.Settings;
        s.Maximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal) { s.WindowWidth = Width; s.WindowHeight = Height; }
        s.Save();
        _doc?.Dispose();
        LaunchPendingUpdate(relaunch: false);
    }
}
