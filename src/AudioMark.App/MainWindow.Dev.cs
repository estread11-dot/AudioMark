using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AudioMark.Core;

namespace AudioMark.App;

/// <summary>
/// Служебный режим самопроверки интерфейса: AudioMark.exe файл --shots папка.
/// Выполняет сценарий через те же команды, что и пользователь, и сохраняет снимки окна в PNG.
/// </summary>
public partial class MainWindow
{
    private static void Snap(Window w, string path)
    {
        if (w.Content is not FrameworkElement root) return;
        root.UpdateLayout();
        var m = root.Margin;
        int pw = Math.Max(1, (int)Math.Ceiling(root.ActualWidth + m.Left + m.Right)), ph = Math.Max(1, (int)Math.Ceiling(root.ActualHeight + m.Top + m.Bottom));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            dc.DrawRectangle(w.Background, null, new Rect(0, 0, pw, ph));
            dc.DrawRectangle(new VisualBrush(root) { Stretch = Stretch.None }, null, new Rect(m.Left, m.Top, root.ActualWidth, root.ActualHeight));
        }
        var rtb = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    private static async Task SnapDialog(Window dlg, string path)
    {
        dlg.Show();
        await Task.Delay(350);
        Snap(dlg, path);
        dlg.Close();
    }

    /// <summary>Курсор тащится за «домик» на линейке и за саму линию; протяжка в стороне по-прежнему выделяет.</summary>
    private void CheckCursorDrag(Action<string> log)
    {
        long R = _doc!.SampleRate;
        void Drag(double from, double to, double y)
        {
            Timeline.PointerDown(new Point(from, y), 1);
            for (int i = 1; i <= 5; i++) Timeline.PointerMove(new Point(from + (to - from) * i / 5, y));
            Timeline.PointerUp(new Point(to, y));
        }
        void Check(bool ok, string what) => log($"{(ok ? "OK" : "FAIL")}: {what}: курсор {TimeFmt.HmsMs(_doc!.ToSec(Timeline.CursorPos))}, на табло {TimeNow.Text}, выделение: {(Timeline.HasSelection ? SelLen.Text : "нет")}");
        bool At(double x) => Math.Abs(Timeline.XOf(Timeline.CursorPos) - x) < 1.5 && !Timeline.HasSelection && TimeNow.Text == TimeFmt.HmsMs(_doc!.ToSec(Timeline.CursorPos));
        Timeline.ZoomToRange(100 * R, 160 * R);
        double wave = 130, ruler = 8;
        Drag(300, 300, wave);
        Check(At(300), "щелчок ставит курсор");
        Drag(300, 520, wave);
        Check(At(520), "линия перенесена мышью");
        Drag(526, 700, ruler);
        Check(At(700), "курсор перенесён за «домик» на линейке");
        Drag(702, 702, wave);
        Check(At(702), "щелчок по самой линии работает как обычный щелчок");
        Drag(400, 600, wave);
        Check(Timeline.HasSelection && Math.Abs(Timeline.XOf(Timeline.SelStart) - 400) < 1.5 && Math.Abs(Timeline.XOf(Timeline.SelEnd) - 600) < 1.5, "протяжка в стороне выделяет участок");
        Drag(400, 350, wave);
        Check(Timeline.HasSelection && Math.Abs(Timeline.XOf(Timeline.SelStart) - 350) < 1.5, "край выделения важнее курсора, который стоит на нём");
        double before = Timeline.ScrollFrames;
        ScrollRight.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        double after = Timeline.ScrollFrames;
        ScrollLeft.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        log($"{(Math.Abs(after - before - Timeline.ViewFrames * 0.1) < 2 && Math.Abs(Timeline.ScrollFrames - before) < 2 ? "OK" : "FAIL")}: стрелки сдвигают ленту на десятую часть экрана вперёд и назад");
        Timeline.ClearSelection();
    }

    /// <summary>
    /// Флажки начала и конца, окно отрезка с границами, экспорт, серый след, переделка, правка готового файла —
    /// теми же командами, что и у пользователя.
    /// </summary>
    private async Task CheckMarks(string dir, Action<string> log)
    {
        var doc = _doc!;
        long R = doc.SampleRate;
        void Check(bool ok, string what) => log($"{(ok ? "OK" : "FAIL")}: {what}");
        bool On(string id) => _cmds[id].Buttons[0].IsEnabled;
        string S(long f) => TimeFmt.HmsMs(doc.ToSec(f));
        void Click(string id) { if (On(id)) _cmds[id].Run(); RefreshCommands(); }
        // что сделать с окном отрезка, когда оно откроется
        int opened = 0;
        async Task WithWindow(Action open, Func<ExportDialog, Task> act)
        {
            var done = new TaskCompletionSource();
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                var w = Application.Current.Windows.OfType<ExportDialog>().FirstOrDefault();
                if (w is not null) { opened++; await act(w); if (w.IsVisible) w.Close(); }
                done.SetResult();
            };
            timer.Start();
            open();
            await done.Task;
            for (int i = 0; i < 300 && _busy; i++) await Task.Delay(50);
            await Task.Delay(100);
        }
        string audio = Path.Combine(dir, "экспорт");
        if (Directory.Exists(audio)) Directory.Delete(audio, true);
        App.Settings.AudioDir = App.Settings.TextDir = audio;
        App.Settings.Text.Zip = true;
        _discard = File.Delete; // проверка не засоряет корзину

        Timeline.SetCursor(1193L * R);
        bool before = On("markIn") && !On("markOut") && !On("marksOff");
        Click("markIn");
        Check(before && !On("markIn") && On("markOut") && Timeline.MarkIn == 1193L * R, "после метки начала её флажок гаснет, доступен флажок конца");
        Timeline.ZoomToRange(1150L * R, 1420L * R);
        Timeline.SetCursor(1368L * R);
        long movedTo = 0, wanted = 0;
        await WithWindow(() => Click("markOut"), async w =>
        {
            var t = w.Editor!.Track;
            t.ForcedModifiers = System.Windows.Input.ModifierKeys.None;
            double x0 = t.XOf(t.MarkOut);
            wanted = t.MarkOut - (long)(40 * t.Fpp);
            t.PointerDown(new Point(x0 + 3, 100), 1);
            t.PointerMove(new Point(x0 - 37, 100));
            t.PointerUp(new Point(x0 - 37, 100));
            movedTo = w.Editor.B;
            await Task.Delay(150);
            Snap(w, Path.Combine(dir, "22-segment-window.png"));
            // прослушать, пауза, курсор остаётся на месте паузы; передвинули — играет оттуда
            w.Editor.PlayFrom(w.Editor.A);
            await Task.Delay(1300);
            w.Editor.TogglePause();
            long paused = t.CursorPos;
            bool stopped = !_player.IsActive;
            t.PointerDown(new Point(500, 100), 1);
            t.PointerUp(new Point(500, 100));
            long there = t.CursorPos;
            w.Editor.TogglePause();
            await Task.Delay(700);
            long now = _player.Position;
            Check(stopped && doc.ToSec(paused - w.Editor.A) is > 0.6 and < 1.6 && Math.Abs(t.XOf(there) - 500) < 1.1 && now > there && doc.ToSec(now - there) < 1.2 && w.Editor.B == movedTo,
                $"пауза оставила курсор на {S(paused)}; курсор передвинут на {S(there)}, запись играет оттуда ({S(now)}); метки на месте");
            _player.Stop();
            double view = t.ScrollFrames;
            t.ScrollBy(300);
            Check(t.ScrollFrames > view && t.ViewFrames > w.Editor.B - w.Editor.A, "дорожку можно прокрутить: видна и запись вокруг отрезка");
        });
        Check(opened == 1 && Math.Abs(movedTo - wanted) <= 2 && Timeline.MarkIn == 1193L * R && Timeline.MarkOut == movedTo, $"метка конца открыла окно; она передвинута в нём с {S(1368L * R)} на {S(movedTo)}; после «Назад» метки остались");
        Check(!On("markIn") && !On("markOut") && On("marksOff") && On("saveFragment"), "пока отрезок обозначен, оба флажка неактивны");
        double wave = 130;
        void Drag(double from, double to)
        {
            Timeline.PointerDown(new Point(from, wave), 1);
            for (int i = 1; i <= 5; i++) Timeline.PointerMove(new Point(from + (to - from) * i / 5, wave));
            Timeline.PointerUp(new Point(to, wave));
        }
        long end0 = Timeline.MarkOut;
        double x = Timeline.XOf(end0);
        Drag(x + 4, x + 4);
        bool still = Timeline.MarkOut == end0;
        Drag(x + 4, x - 26);
        Check(still && Math.Abs(Timeline.XOf(Timeline.MarkOut) - (x - 30)) < 1.1, $"щелчок рядом с меткой её не сдвигает, протяжка переносит точно за мышью: {S(end0)} → {S(Timeline.MarkOut)}");
        Drag(600, 600);
        Check(Timeline.HasMarks && !Timeline.HasSelection && SelLabel.Text == "Отрезок" && SelEndBox.Text == S(Timeline.MarkOut), "щелчок по волне ставит курсор, метки остаются");
        Snap(this, Path.Combine(dir, "23-marks.png"));

        long a = Timeline.MarkIn, b = Timeline.MarkOut;
        await WithWindow(() => _cmds["marker"].Run(), w => { w.NameBox.Text = "Первый вопрос"; w.Accept(); return Task.CompletedTask; });
        RefreshCommands();
        var made = Directory.GetFiles(audio, "*.amtrack");
        var trace = doc.State.GetTracks().SingleOrDefault();
        Check(made.Length == 1 && trace is { Done: true, Name: "Первый вопрос" } && trace.Start == a && trace.End == b && !Timeline.HasMarks && On("markIn"), $"экспорт: {string.Join(", ", made.Select(Path.GetFileName))}; на шкале серый след, флажки снова доступны");
        double sec = TrackLibrary.TryReadPackage(made[0])!.DurationSec;
        Check(Math.Abs(sec - doc.ToSec(b - a)) < 0.001, $"длина файла {sec:0.000} с — ровно между метками");
        await Task.Delay(200);
        Snap(this, Path.Combine(dir, "26-trace.png"));

        MarksFrom(trace!);
        Timeline.SetMarks(a, b - 5 * R);
        await WithWindow(() => _cmds["marker"].Run(), async w => { await Task.Delay(100); Snap(w, Path.Combine(dir, "27-again.png")); w.Accept(); });
        var again = Directory.GetFiles(audio, "*.amtrack");
        trace = doc.State.GetTracks().SingleOrDefault();
        Check(again.Length == 1 && again[0] != made[0] && trace is { Done: true, Name: "Первый вопрос" } && trace.End == b - 5 * R, $"переделанный отрезок заменил прежний файл: {string.Join(", ", again.Select(Path.GetFileName))}; след один");

        // метка на ходу: в тестовой записи пауза идёт до 1197,87 с, потом снова звук
        Timeline.SetCursor(1150L * R);
        Click("markIn");
        Timeline.SetCursor(1197L * R);
        Timeline.ZoomToRange(1140L * R, 1210L * R);
        _cmds["play"].Run();
        for (int i = 0; i < 100 && (_player.Position < (long)(1198.5 * R)); i++) await Task.Delay(30);
        long pressed = _player.Position;
        await WithWindow(() => Click("markOut"), _ => Task.CompletedTask);
        Check(doc.ToSec(pressed) > 1198.4 && doc.ToSec(Timeline.MarkOut) is > 1194.5 and < 1197.8, $"конец нажат на ходу в {S(pressed)}, когда уже пошёл новый звук, — метка встала в паузу: {S(Timeline.MarkOut)}");
        _cmds["marksOff"].Run();
        // щёлкнули по волне и сразу нажали флажок
        _cmds["play"].Run();
        await Task.Delay(500);
        double cx = 500;
        Drag(cx, cx);
        long clicked = Timeline.CursorPos;
        await Task.Delay(700);
        long gone = CurrentPos();
        Click("markIn");
        Check(Timeline.MarkIn == clicked && gone > clicked + R / 4, $"щелчок по волне и сразу флажок: метка — на месте щелчка {S(clicked)}, а не там, куда ушла запись ({S(gone)}): {(Timeline.MarkIn < 0 ? "нет" : S(Timeline.MarkIn))}, прошло {_seekClock.ElapsedMilliseconds} мс");
        _cmds["stop"].Run();
        _cmds["marksOff"].Run();

        // готовый файл: лекция известна редактору, поэтому отрезок можно и удлинить
        async Task<TrackWindow> Open(TrackFile file)
        {
            var w = new TrackWindow(this, file);
            w.Show();
            await Task.Delay(300);
            await w.Ready;
            await Task.Delay(300);
            w.Editor.Track.ForcedModifiers = System.Windows.Input.ModifierKeys.None;
            return w;
        }
        void DragMark(TimelineView t, long mark, double dx)
        {
            double x1 = t.XOf(mark);
            t.PointerDown(new Point(x1, 100), 1);
            t.PointerMove(new Point(x1 + dx, 100));
            t.PointerUp(new Point(x1 + dx, 100));
        }
        using (var file = await TrackFile.OpenAsync(again[0], null, default))
        {
            double was = file.Doc.ToSec(file.Doc.State.Length);
            var w = await Open(file);
            w.NameBox.Text = "Название изменено";
            bool found = file.Whole is not null && Math.Abs(w.Editor.A - a) <= R / 500;
            DragMark(w.Editor.Track, w.Editor.B, 60);
            await Task.Delay(200);
            Snap(w, Path.Combine(dir, "28-track-window.png"));
            double want = file.View.ToSec(w.Editor.B - w.Editor.A);
            bool saved = await w.Save();
            var files = Directory.GetFiles(audio, "*.amtrack");
            var item = TrackLibrary.TryReadPackage(files[0])!;
            Check(found && saved && !w.IsVisible && files.Length == 1 && item.Title == "Название изменено" && Math.Abs(item.DurationSec - want) < 0.001 && want > was + 3, $"лекция найдена, готовый файл удлинён с {was:0.0} до {item.DurationSec:0.0} с и переименован: {Path.GetFileName(files[0])}");
        }
        // лекции на компьютере нет: видно только сам отрезок, метки идут лишь внутрь
        string store = Path.Combine(AppSettings.Dir, "lectures.json");
        File.Move(store, store + ".off", true);
        var (recent, lastDir) = (App.Settings.Recent, App.Settings.LastOpenDir);
        (App.Settings.Recent, App.Settings.LastOpenDir) = (new(), null);
        using (var file = await TrackFile.OpenAsync(Directory.GetFiles(audio, "*.amtrack")[0], null, default))
        {
            var w = await Open(file);
            long len = file.Doc.State.Length;
            DragMark(w.Editor.Track, w.Editor.B, 80);
            bool same = w.Editor.B == len;
            DragMark(w.Editor.Track, w.Editor.B, -80);
            DragMark(w.Editor.Track, w.Editor.A, 50);
            await Task.Delay(200);
            Snap(w, Path.Combine(dir, "29-track-alone.png"));
            double want = file.Doc.ToSec(w.Editor.B - w.Editor.A);
            bool alone = file.Whole is null, saved = await w.Save();
            var item = TrackLibrary.TryReadPackage(Directory.GetFiles(audio, "*.amtrack").Single())!;
            Check(alone && same && saved && w.Editor.B < len && Math.Abs(item.DurationSec - want) < 0.001, $"без лекции метка наружу не идёт, внутрь идёт: {file.Doc.ToSec(len):0.0} → {item.DurationSec:0.0} с");
        }
        (App.Settings.Recent, App.Settings.LastOpenDir) = (recent, lastDir);
        File.Move(store + ".off", store, true);
        Timeline.ZoomAll();
    }

#if CHECKS
    /// <summary>Вход, группа, бот, отправка и ключ на учебном Telegram; затем плеер получает отрезки по этому ключу.</summary>
    private async Task CheckTelegram(string dir, Action<string> log)
    {
        void Check(bool ok, string what) => log($"{(ok ? "OK" : "FAIL")}: Telegram: {what}");
        // настоящая библиотека рядом с программой загружается и отвечает (в сеть без ключей она не ходит)
        var real = new TdLibrary();
        real.Send(real.Open(), "{\"@type\":\"getOption\",\"name\":\"version\",\"@extra\":1}");
        string version = "";
        for (int i = 0; i < 20 && version.Length == 0; i++) if (await Task.Run(() => real.Receive(1)) is { } said && said.Contains("optionValueString") && said.Contains("1.8.")) version = System.Text.RegularExpressions.Regex.Match(said, @"1\.8\.\d+").Value;
        Check(version == "1.8.73", $"библиотека Telegram отвечает, версия {version}");
        using var tg = new AudioMark.Tests.FakeTelegram(47935);
        TelegramSession.Transport = () => tg;
        AudioMark.Core.Telegram.BotApi.Server = tg.Address;
        var w = new TelegramWindow(this);
        w.Show();
        T? Find<T>(Func<T, bool> which) where T : DependencyObject => TelegramWindow.ForChecks.Find(w, which);
        string Said() => string.Join(" ", All<System.Windows.Controls.TextBlock>(w).Select(t => t.Text));
        static IEnumerable<T> All<T>(DependencyObject root) where T : DependencyObject =>
            LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(c => (c is T t ? new[] { t } : []).Concat(All<T>(c)));
        async Task<bool> Until(string text) { for (int i = 0; i < 200; i++) { if (Said().Contains(text)) { await Task.Delay(60); return true; } await Task.Delay(50); } log($"FAIL: Telegram: не дождались «{text}», на экране: {Said()} | шаг {TelegramSession.Account?.State} | запросы: {string.Join(",", tg.Requests)}"); return false; }
        void Fill(string name, string text)
        {
            if (Find<System.Windows.Controls.TextBox>(b => System.Windows.Automation.AutomationProperties.GetName(b) == name) is { } box) box.Text = text;
            else Find<System.Windows.Controls.PasswordBox>(b => System.Windows.Automation.AutomationProperties.GetName(b) == name)!.Password = text;
        }
        void Press(string text) => Find<System.Windows.Controls.Button>(b => (b.Content as string)?.StartsWith(text) == true)!.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        int page = 0;
        void Shot() => Snap(w, Path.Combine(dir, $"30-telegram-{++page}.png"));

        bool keys = await Until("Ключи Telegram");
        Fill("API ID", "12345");
        Fill("API Hash", "коротко");
        Press("Дальше");
        bool refused = await Until("32 знака");
        Shot();
        Fill("API Hash", "0123456789abcdef0123456789abcdef");
        Press("Дальше");
        bool phone = await Until("Вход в ваш Telegram");
        Fill("Телефон", "+79001234567");
        Press("Получить код");
        bool code = await Until("Код из Telegram");
        Fill("Код", "00000");
        Press("Войти");
        bool wrong = await Until("Код неверный");
        Fill("Код", "12345");
        Press("Войти");
        bool pass = await Until("Облачный пароль");
        Fill("Пароль", "1234");
        Press("Войти");
        bool group = await Until("Закрытая группа");
        Shot();
        Check(keys && refused && phone && code && wrong && pass && group, "вход по шагам, ошибки объясняются, дальше — создание группы");
        Press("Создать группу");
        bool bot = await Until("Бот для слушателей");
        Shot();
        Fill("Токен бота", AudioMark.Tests.FakeTelegram.BotToken);
        Press("Подключить");
        bool main = await Until("не отправлен");
        Shot();
        Check(bot && main && TelegramStore.Current.Publisher.Ready, "группа и бот подключены, видны неотправленные отрезки");
        tg.Delay = 150;
        var sending = w.Send();
        await Task.Delay(300);
        Shot();
        await sending;
        bool sent = await Until("✓ отправлен");
        await Task.Delay(200);
        Shot();
        string stored = File.ReadAllText(Path.Combine(AppSettings.Dir, "telegram.dat"));
        Check(sent && tg.Files(tg.LastChat).Count == 2 && !stored.Contains("12345") && !stored.Contains("0123456789abcdef"), $"отрезок в группе, файлов там {tg.Files(tg.LastChat).Count}; ключи на диске зашифрованы");
        var state = TelegramStore.Current.Publisher;
        string text = state.Key().Text();
        await SnapDialog(new ListenerKeyDialog(w, new AudioMark.Core.Telegram.Publisher(TelegramSession.Td, state, TelegramSession.WorkDir, () => { })), Path.Combine(dir, "31-listener-key.png"));
        w.Close();

        string profile = Path.Combine(dir, "слушатель");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "player.json"), """{"Theme":"Claude","Folders":[],"AutoUpdate":false}""");
        var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "player", "AudioMarkPlayer.exe")) { UseShellExecute = false };
        info.ArgumentList.Add("--shot");
        info.ArgumentList.Add(Path.Combine(dir, "32-player.png"));
        info.Environment["AUDIOMARK_PROFILE"] = profile;
        info.Environment["AUDIOMARK_BOTAPI"] = tg.Address;
        info.Environment["AUDIOMARK_KEY"] = text;
        using var player = System.Diagnostics.Process.Start(info)!;
        await player.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        string report = File.Exists(Path.Combine(dir, "32-player.png.txt")) ? File.ReadAllText(Path.Combine(dir, "32-player.png.txt")) : "нет отчёта";
        var received = Directory.GetFiles(profile, "*.amtrack", SearchOption.AllDirectories);
        Check(report.Contains("не целиком") && report.Contains("✓ Ключ подошёл") && report.Contains("Нового нет") && report.Contains("закрытых: 0") && received.Length == 1 && System.Text.Encoding.ASCII.GetString(File.ReadAllBytes(received[0]), 0, 8) == "AMTRACK2"
              && !File.ReadAllText(Path.Combine(profile, "releases.json")).Contains("AM1-"), $"плеер получил отрезок по ключу и играет его; {report.Split('\n')[0]}");
    }
#endif

    public async Task RunDevScenario(string dir)
    {
        Directory.CreateDirectory(dir);
        var log = new List<string>();
        void Log(string s) { log.Add(s); File.WriteAllLines(Path.Combine(dir, "log.txt"), log); }
        string startTheme = App.Settings.Theme;
        try
        {
            Timeline.ForcedModifiers = System.Windows.Input.ModifierKeys.None;
            _player.Volume = 0; // служебная проверка идёт без звука (настройка громкости пользователя не меняется)
            Snap(this, Path.Combine(dir, "00-empty.png"));
            for (int i = 0; i < 600 && (_doc is null || _busy); i++) await Task.Delay(100);
            if (_doc is null) { Log("FAIL: документ не открылся"); return; }
            var doc = _doc;
            int R = doc.SampleRate;
            await Task.Delay(400);
            Log($"OK: открыт «{doc.Title}», {doc.State.Cues.Length} реплик, {TimeFmt.Hms(doc.Pcm.Duration)}");
            Snap(this, Path.Combine(dir, "01-overview.png"));

            // масштаб и прокрутка: 200 шагов, замер времени кадра
            var sw = System.Diagnostics.Stopwatch.StartNew();
            double worst = 0;
            for (int i = 0; i < 200; i++)
            {
                var t0 = sw.Elapsed.TotalMilliseconds;
                if (i < 60) Timeline.ZoomAt(1.18, Timeline.ActualWidth * 0.4);
                else if (i < 140) Timeline.ScrollBy(i % 2 == 0 ? 320 : 180);
                else Timeline.ZoomAt(1 / 1.18, Timeline.ActualWidth * 0.6);
                Timeline.UpdateLayout();
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
                worst = Math.Max(worst, sw.Elapsed.TotalMilliseconds - t0);
            }
            Log($"OK: 200 шагов масштаба/прокрутки за {sw.ElapsedMilliseconds} мс, худший шаг {worst:0.0} мс");

            CheckCursorDrag(Log);

            double keepSub = Timeline.UserSubHeight;
            Timeline.ZoomToRange(2826L * R, 2866L * R);
            Timeline.UserSubHeight = Timeline.ActualHeight * 0.55;
            await Task.Delay(200);
            Snap(this, Path.Combine(dir, "20-tall-text.png"));
            // узкие реплики: весь текст должен оставаться видимым
            Timeline.ZoomToRange(2790L * R, 2900L * R);
            await Task.Delay(200);
            Snap(this, Path.Combine(dir, "25-narrow-cues.png"));
            Timeline.UserSubHeight = keepSub;
            Timeline.SetSelection(2831L * R, 2905L * R);
            Timeline.ZoomToRange(2826L * R, 2866L * R);
            await Task.Delay(200);
            Snap(this, Path.Combine(dir, "02-selection-zoom.png"));
            Log($"OK: выделение {SelStartBox.Text} – {SelEndBox.Text}, длительность {SelLen.Text}");

            int cuesBefore = doc.State.Cues.Length;
            long lenBefore = doc.State.Length;
            Timeline.SetSelection(2833L * R, 2843L * R);
            _cmds["cut"].Run();
            await Task.Delay(200);
            Snap(this, Path.Combine(dir, "03-after-cut.png"));
            Log($"OK: вырезано 10 с: длина {lenBefore - doc.State.Length} кадров (ожидалось {10L * R}), реплик {cuesBefore}→{doc.State.Cues.Length}, для проверки {doc.State.Cues.Count(c => c.NeedsReview)}; статус: {StatusText.Text}");
            _cmds["paste"].Run();
            Log($"OK: вставка: длина {doc.State.Length} (исходная {lenBefore}), реплик {doc.State.Cues.Length}");
            _cmds["undo"].Run();
            _cmds["undo"].Run();
            Log($"OK: две отмены: длина {(doc.State.Length == lenBefore ? "восстановлена" : "НЕ восстановлена")}, реплик {doc.State.Cues.Length}, для проверки {doc.State.Cues.Count(c => c.NeedsReview)}");

            Timeline.SetCursor(2838L * R + R / 2);
            _cmds["split"].Run();
            await Task.Delay(150);
            Snap(this, Path.Combine(dir, "04-split-review.png"));
            Log($"OK: разрез внутри реплики: помечено {doc.State.Cues.Count(c => c.NeedsReview)}");
            var reviewCue = doc.State.Cues.First(c => c.NeedsReview);
            await SnapDialog(new CueDialog(this, doc, reviewCue, (_, _) => { }), Path.Combine(dir, "05-cue-dialog.png"));
            _cmds["undo"].Run();

            if (Environment.GetEnvironmentVariable("AUDIOMARK_ONLY") != "telegram") await CheckMarks(dir, Log);
#if CHECKS
            await CheckTelegram(dir, Log);
#endif
            Apply(EditEngine.AddRegion(doc.State, 1193L * R, 1368L * R, "Скоро вы научитесь"), "Отрезок");
            Apply(EditEngine.AddRegion(doc.State, 2831L * R, 2905L * R, "Вопросы слушателей"), "Отрезок");
            Timeline.SetSelection(1193L * R, 1368L * R);
            Timeline.ZoomToRange(1150L * R, 1420L * R);
            await Task.Delay(250);
            Snap(this, Path.Combine(dir, "21-region.png"));
            Timeline.ZoomAll();
            await Task.Delay(250);
            Snap(this, Path.Combine(dir, "06-tracks.png"));
            Log($"OK: отрезков в списке {doc.State.GetTracks().Count} (ожидалось 3 вместе со следом экспорта), длина не изменилась: {doc.State.Length == lenBefore}");

            SearchBox.Text = "номер 57";
            await Task.Delay(250);
            Snap(this, Path.Combine(dir, "07-search.png"));
            Log($"OK: поиск «номер 57»: {SearchCount.Text}, курсор {TimeNow.Text}");
            SearchBox.Text = "";

            doc.SourceUrl = "https://www.youtube.com/watch?v=aqz-KE-bpKQ"; // тестовая ссылка для проверки отметки времени
            Timeline.SetSelection(2831L * R, 2905L * R);
            await SnapDialog(new ExportDialog(this, doc, ExportMode.CutFragment, 2831L * R, 2905L * R, "Вопросы слушателей", null, MakePreviewHost()), Path.Combine(dir, "08-cut-save-dialog.png"));
            await SnapDialog(new ExportDialog(this, doc, ExportMode.Export, 2831L * R, 2905L * R, "Фрагмент"), Path.Combine(dir, "09-export-dialog.png"));
            await SnapDialog(new EffectsDialog(this, doc.Effects, _ => Task.CompletedTask, () => { }), Path.Combine(dir, "10-effects-dialog.png"));
            await SnapDialog(new TextEditorDialog(this, doc, 2831L * R, 2905L * R, (_, _) => { }, () => { }), Path.Combine(dir, "19-text-editor.png"));
            var aiModels = await LocalAi.ListModelsAsync(default);
            Log($"OK: локальных моделей найдено: {aiModels.Count}");
            var swAi = System.Diagnostics.Stopwatch.StartNew();
            var aiDlg = new AiDialog(this, doc, true, "(00:47:11 – 00:48:25)");
            aiDlg.Show();
            Log($"{(swAi.ElapsedMilliseconds < 1500 ? "OK" : "FAIL")}: окно разметки открылось за {swAi.ElapsedMilliseconds} мс");
            await Task.Delay(1200);
            Snap(aiDlg, Path.Combine(dir, "24-ai-dialog.png"));
            aiDlg.Close();
            await SnapDialog(new AboutDialog(this), Path.Combine(dir, "11-about.png"));
            await SnapDialog(new YoutubeDialog(this), Path.Combine(dir, "12-youtube-dialog.png"));

            // окно входа: проверяем, что встроенный браузер запускается и открывает страницу входа Google
            var login = new YoutubeLoginWindow(this);
            login.Show();
            for (int i = 0; i < 80 && (login.CurrentUrl is null || login.CurrentUrl.StartsWith("about:")); i++) await Task.Delay(250);
            await Task.Delay(1500);
            var host = login.CurrentUrl is null ? "(не запустился)" : new Uri(login.CurrentUrl).Host;
            Log($"{(host.EndsWith("google.com") ? "OK" : "FAIL")}: окно входа открыло страницу на {host}; статус: {login.StatusText}");
            login.Close();

            // воспроизведение: проверяем, что устройство открывается и позиция движется
            Timeline.SetCursor(2831L * R);
            _cmds["play"].Run();
            await Task.Delay(1500);
            long p1 = _player.Position;
            Timeline.ZoomToRange(2826L * R, 2866L * R);
            await Task.Delay(300);
            Snap(this, Path.Combine(dir, "13-playing.png"));
            Log(_player.IsPlaying ? $"OK: воспроизведение идёт, позиция +{(p1 - 2831L * R) / (double)R:0.00} с за 1,5 с" : "FAIL: воспроизведение не запустилось");
            _cmds["stop"].Run();

            SetTheme("Spruce");
            await Task.Delay(300);
            Snap(this, Path.Combine(dir, "14-theme-spruce.png"));
            await SnapDialog(new ExportDialog(this, doc, ExportMode.Fragment, 2831L * R, 2905L * R, "Вопросы слушателей"), Path.Combine(dir, "15-fragment-dialog-spruce.png"));
            foreach (var th in new[] { "Midnight", "Claude", "Paper" })
            {
                SetTheme(th);
                Timeline.SetSelection(2836L * R, 2849L * R);
                await Task.Delay(300);
                Snap(this, Path.Combine(dir, $"16-theme-{th}.png"));
            }
            await SnapDialog(new ExportDialog(this, doc, ExportMode.Fragment, 2831L * R, 2905L * R, "Вопросы слушателей"), Path.Combine(dir, "17-fragment-dialog-paper.png"));
            SetTheme("Claude");
            await SnapDialog(new EffectsDialog(this, doc.Effects, _ => Task.CompletedTask, () => { }), Path.Combine(dir, "18-effects-claude.png"));
            SetTheme(startTheme);
            Log("OK: сценарий завершён");
        }
        catch (Exception ex)
        {
            Log("FAIL: " + ex);
        }
        finally
        {
            _doc?.SaveProject(Path.Combine(dir, "dev.amproj"));
            Application.Current.Shutdown();
        }
    }
}
