using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using AudioMark.Core;
using AudioMark.Core.Telegram;

namespace AudioMark.App;

/// <summary>
/// «Выпуски в Telegram»: вход владельца, закрытая группа, бот и отправка отрезков. Каждый шаг — своя страница окна;
/// когда всё настроено, открывается сразу страница отправки.
/// </summary>
public sealed class TelegramWindow : ThemedWindow
{
    private readonly ContentControl _page = new() { Focusable = false };
    private readonly TextBlock _status = Ui.Text("", 13);
    private readonly ProgressBar _bar = new() { Height = 7, Maximum = 1, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
    private readonly TelegramStore.Data _data = TelegramStore.Current;
    private readonly Publisher _publisher;
    private CancellationTokenSource? _work;
    private bool _busy, _leaving;

    public TelegramWindow(Window? owner)
    {
        SetupDialog(owner, "Выпуски в Telegram", 800);
        _publisher = new Publisher(TelegramSession.Td, _data.Publisher, TelegramSession.WorkDir, TelegramStore.Save);
        var dock = new DockPanel { Margin = new Thickness(22, 16, 22, 18), LastChildFill = true };
        dock.Children.Add(_buttons.Dock(Dock.Bottom));
        dock.Children.Add(_bar.Dock(Dock.Bottom));
        dock.Children.Add(_status.Margin(0, 12, 0, 0).Dock(Dock.Bottom));
        dock.Children.Add(_page);
        Content = dock;
        Loaded += async (_, _) => await Start();
        Closing += (_, e) =>
        {
            if (!_busy || _leaving) return;
            if (!Dialogs.Confirm(this, "Идёт отправка", "Прервать отправку? То, что уже ушло, останется в группе, остальное можно отправить позже.", "Прервать", "Продолжить")) { e.Cancel = true; return; }
            _leaving = true;
            _work?.Cancel();
        };
        Closed += (_, _) => { if (TelegramSession.Account is { } a) a.Changed -= OnAccount; };
    }

    // ---------- общее ----------

    private async Task Start()
    {
        Wait("Связываюсь с Telegram…");
        try
        {
            await TelegramSession.StartAsync();
            TelegramSession.Account!.Changed += OnAccount;
            Show(TelegramSession.Account.State);
        }
        catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            Wait("");
            Say("Не найдена библиотека Telegram (файл tdjson.dll рядом с программой). Переустановите редактор.", true);
        }
    }

    private void OnAccount(SignInState s) => Dispatcher.BeginInvoke(() => { if (IsLoaded) Show(s); });

    private void Say(string text, bool bad = false)
    {
        _status.Text = text;
        _status.SetResourceReference(TextBlock.ForegroundProperty, bad ? "Review" : "TextDim");
    }

    private void Page(FrameworkElement content, params Button[] buttons)
    {
        _page.Content = content;
        _buttons.Children.Clear();
        foreach (var b in buttons) _buttons.Children.Add(b);
        _buttons.Children.Add(Ui.Button("Закрыть", Close));
    }

    private void Wait(string text) => Page(Ui.Text(text, 14, true).Margin(0, 20, 0, 20));

    /// <summary>Выполняет действие, не давая нажать второй раз; отказ показывает словами.</summary>
    private async Task Do(string doing, Func<CancellationToken, Task> action, string? done = null)
    {
        if (_busy) return;
        _busy = true;
        _work = new CancellationTokenSource();
        _page.IsEnabled = _buttons.IsEnabled = false;
        Say(doing);
        try
        {
            await action(_work.Token);
            Say(done ?? "");
        }
        catch (OperationCanceledException) { Say("Прервано."); }
        catch (Exception ex) { Say(TelegramText.Explain(ex), true); } // любая неудача должна быть видна, а не теряться
        finally
        {
            _busy = false;
            _bar.Visibility = Visibility.Collapsed;
            _page.IsEnabled = _buttons.IsEnabled = true;
        }
    }

    private static TextBox Field(string name, string text = "")
    {
        var box = new TextBox { Text = text };
        System.Windows.Automation.AutomationProperties.SetName(box, name);
        return box;
    }

    private static void Browse(string url) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

    private static StackPanel Steps(string title, string about)
    {
        var sp = new StackPanel();
        sp.Children.Add(Ui.Text(title, 17, false, true).Margin(0, 0, 0, 6));
        sp.Children.Add(Ui.Text(about, 13, true).Margin(0, 0, 0, 12));
        return sp;
    }

    // ---------- вход ----------

    private void Show(SignInState s)
    {
        if (_busy && s.Step == SignInStep.Ready && _page.Content is FrameworkElement { Tag: "main" }) return;
        switch (s.Step)
        {
            case SignInStep.Loading: Wait("Связываюсь с Telegram…"); break;
            case SignInStep.NeedKeys: KeysPage(s.Detail); break;
            case SignInStep.NeedPhone:
                AskPage("Вход в ваш Telegram", "Введите номер телефона, на который зарегистрирован ваш аккаунт. Вход нужен только вам: слушателям аккаунт не понадобится.", "Телефон", "+", "Получить код",
                    v => TelegramSession.Account!.SendPhoneAsync(v));
                break;
            case SignInStep.NeedCode:
                AskPage("Код из Telegram", s.Detail, "Код", "", "Войти", v => TelegramSession.Account!.SendCodeAsync(new string(v.Where(char.IsDigit).ToArray())),
                    Ui.Button("Прислать ещё раз", () => _ = Do("Прошу новый код…", _ => TelegramSession.Account!.ResendCodeAsync(), "Код отправлен.")));
                break;
            case SignInStep.NeedEmail: AskPage("Почта для входа", "Telegram просит указать адрес почты.", "Почта", "", "Дальше", v => TelegramSession.Account!.SendEmailAsync(v)); break;
            case SignInStep.NeedEmailCode: AskPage("Код из письма", $"Письмо отправлено на {s.Detail}.", "Код", "", "Дальше", v => TelegramSession.Account!.SendEmailCodeAsync(v)); break;
            case SignInStep.NeedPassword:
                AskPage("Облачный пароль", "В аккаунте включена двухэтапная проверка." + (s.Detail.Length > 0 ? $" Подсказка: {s.Detail}." : ""), "Пароль", "", "Войти", v => TelegramSession.Account!.SendPasswordAsync(v), secret: true);
                break;
            case SignInStep.NeedOfficialApp: Wait(""); Say(s.Detail, true); break;
            case SignInStep.Ready: Next(); break;
        }
    }

    private void KeysPage(string refusal)
    {
        var sp = Steps("Ключи Telegram", "Telegram выдаёт их каждому владельцу аккаунта: войдите на my.telegram.org, откройте «API development tools» и скопируйте оттуда два значения. Они останутся на этом компьютере в зашифрованном виде; слушатели их не получат.");
        var id = Field("API ID", _data.ApiId > 0 ? _data.ApiId.ToString() : "");
        var hash = Field("API Hash", _data.ApiHash);
        sp.Children.Add(Ui.Row("API ID", id));
        sp.Children.Add(Ui.Row("API Hash", hash));
        var ok = Ui.Button("Дальше", () => _ = Do("Проверяю ключи…", async _ =>
        {
            if (!int.TryParse(id.Text.Trim(), out int number) || number <= 0) throw new InvalidDataException("API ID — это число.");
            string h = hash.Text.Trim();
            if (h.Length != 32 || !h.All(char.IsAsciiHexDigit)) throw new InvalidDataException("API Hash — это 32 знака: цифры и буквы от a до f.");
            (_data.ApiId, _data.ApiHash) = (number, h);
            TelegramStore.Save();
            await TelegramSession.Account!.UseKeysAsync(_data.Keys());
        }), true);
        ok.IsDefault = true;
        Page(sp, Ui.Button("Открыть my.telegram.org", () => Browse("https://my.telegram.org/apps")), ok);
        if (refusal.Length > 0) Say(refusal, true);
    }

    private void AskPage(string title, string about, string label, string initial, string button, Func<string, Task> send, Button? more = null, bool secret = false)
    {
        var sp = Steps(title, about);
        TextBox? box = secret ? null : Field(label, initial);
        var hidden = secret ? new PasswordBox { Padding = new Thickness(10, 8, 10, 8), FontSize = 14 } : null;
        if (hidden is not null)
        {
            hidden.SetResourceReference(BackgroundProperty, "InputBg");
            hidden.SetResourceReference(ForegroundProperty, "Text");
            hidden.SetResourceReference(BorderBrushProperty, "Border");
            System.Windows.Automation.AutomationProperties.SetName(hidden, label);
        }
        sp.Children.Add(Ui.Row(label, (FrameworkElement?)box ?? hidden!));
        var ok = Ui.Button(button, () => _ = Do("Отправляю…", _ => send((box?.Text ?? hidden!.Password).Trim())), true);
        ok.IsDefault = true;
        Page(sp, more is null ? [ok] : [more, ok]);
        Dispatcher.BeginInvoke(() => { if (box is not null) { box.Focus(); box.CaretIndex = box.Text.Length; } else hidden!.Focus(); });
    }

    // ---------- группа и бот ----------

    private void Next()
    {
        if (!_data.Publisher.HasGroup) GroupPage();
        else if (!_data.Publisher.HasBot) BotPage();
        else MainPage();
    }

    private void GroupPage()
    {
        var sp = Steps("Закрытая группа", "Программа создаст в вашем Telegram закрытую группу, где писать можете только вы (в самом Telegram она называется закрытым каналом). Участников в ней не будет: слушатели получат файлы через бота, по ключу.");
        var name = Field("Название", "AudioMark — выпуски");
        sp.Children.Add(Ui.Row("Название", name));
        var ok = Ui.Button("Создать группу", () => _ = Do("Создаю группу…", async _ =>
        {
            if (name.Text.Trim().Length == 0) throw new InvalidDataException("Введите название группы.");
            await _publisher.CreateGroupAsync(name.Text.Trim());
            Next();
        }, "Группа создана."), true);
        ok.IsDefault = true;
        var have = Ui.Button("Группа уже есть…", () =>
        {
            var text = Dialogs.Input(this, "Подключить свою группу", "Вставьте ключ для слушателей от этой группы (он нужен, если вы переехали на новый компьютер):", "");
            if (text is null) return;
            _ = Do("Подключаю группу…", async ct =>
            {
                await _publisher.RestoreAsync(ListenerKey.Parse(text) ?? throw new InvalidDataException("Это не ключ AudioMark, или он скопирован не целиком."), ct);
                Next();
            }, "Группа подключена.");
        });
        Page(sp, have, ok);
    }

    private void BotPage()
    {
        var sp = Steps("Бот для слушателей", "Через бота плеер слушателя скачивает файлы, поэтому слушателю не нужен Telegram. Бот сможет только читать группу: ни написать, ни удалить он ничего не может. Создать его нужно один раз:");
        foreach (var (n, line) in new[] { "Откройте в Telegram @BotFather и нажмите «Начать» (Start).", "Отправьте ему команду /newbot.", "Отправьте название, например: AudioMark выпуски.", "Придумайте имя латинскими буквами, которое кончается на bot, например: my_audiomark_bot. Если оно занято, попробуйте другое.", "BotFather пришлёт токен — строку вида 1234567890:AAE… Скопируйте её сюда." }.Index())
            sp.Children.Add(Ui.Text($"{n + 1}.  {line}", 13.5).Margin(4, 3, 0, 3));
        var token = Field("Токен бота");
        token.FontFamily = (FontFamily)FindResource("MonoFont");
        sp.Children.Add(Ui.Row("Токен бота", token).Margin(0, 12, 0, 0));
        var ok = Ui.Button("Подключить", () => _ = Do("Подключаю бота…", async ct => { await _publisher.ConnectBotAsync(token.Text, ct); Next(); }, "Бот подключён."), true);
        ok.IsDefault = true;
        Page(sp, Ui.Button("Открыть @BotFather", () => Browse("https://t.me/BotFather")), ok);
    }

    // ---------- отправка ----------

    private sealed class Row
    {
        public TrackItem? Track;
        public ReleaseItem? Sent;
        public bool Changed;
        public required CheckBox Box;
        public DateOnly Day;
        public bool CanSend => Track is { Locked: false } && (Sent is null || Changed);
    }

    private List<Row> _rows = [];
    private Button? _send, _remove, _key;

    private string Folder => _data.Folder ?? App.Settings.AudioDir ?? Path.Combine(AppSettings.DefaultDocs, "Аудио");

    private async void MainPage()
    {
        var state = _data.Publisher;
        var sp = new StackPanel { Tag = "main" };
        var head = new DockPanel();
        var folder = Ui.Button("Папка…", () =>
        {
            var d = new Microsoft.Win32.OpenFolderDialog { Title = "Где лежат отрезки .amtrack" };
            if (Directory.Exists(Folder)) d.InitialDirectory = Folder;
            if (d.ShowDialog(this) != true) return;
            _data.Folder = d.FolderName;
            TelegramStore.Save();
            MainPage();
        });
        head.Children.Add(folder.Dock(Dock.Right));
        head.Children.Add(Ui.Text($"Группа «{state.ChatTitle}», бот @{state.BotName}. Отрезки из папки: {Folder}", 13, true));
        sp.Children.Add(head);
        var list = new StackPanel();
        sp.Children.Add(new ScrollViewer { Content = list, Height = 400, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(0, 0, 8, 0) });
        _send = Ui.Button("Отправить", () => _ = Send(), true);
        _remove = Ui.Button("Убрать из группы", () => _ = Remove());
        _key = Ui.Button("Ключ для слушателей…", () => { new ListenerKeyDialog(this, _publisher).ShowDialog(); MainPage(); });
        Page(sp, _key, _remove, _send);
        if (TrackPasswordStore.Password is { } own) TrackPasswords.Set(TrackPasswords.All.Append(own)); // свои файлы с паролем открываются без вопросов
        list.Children.Add(Ui.Text("Ищу отрезки…", 13, true));
        string where = Folder;
        var known = state.Index.Items.ToDictionary(i => i.Id);
        var found = await Task.Run(async () =>
        {
            var result = new List<(TrackItem Track, ReleaseItem? Sent, bool Changed)>();
            foreach (var t in ReleaseCalendar.Sorted(TrackLibrary.Scan([where]).Where(t => TrackPackage.IsPackage(t.AudioPath)), t => t))
            {
                var sent = t.Locked ? null : known.GetValueOrDefault(Publisher.IdOf(t));
                result.Add((t, sent, sent is not null && sent.Source != await Publisher.SourceHashAsync(t.AudioPath, default)));
            }
            return result;
        });
        if (!ReferenceEquals(_page.Content, sp)) return;
        _rows = [];
        list.Children.Clear();
        var here = found.Where(f => f.Sent is not null).Select(f => f.Sent!.Id).ToHashSet();
        var all = found.Select(f => (Day: f.Track.Day, f.Track, f.Sent, f.Changed))
            .Concat(state.Index.Items.Where(i => !here.Contains(i.Id)).Select(i => (Day: i.Released ?? default, Track: (TrackItem)null!, Sent: (ReleaseItem?)i, Changed: false)))
            .OrderByDescending(x => x.Day).ToList();
        DateOnly? fresh = all.Where(x => x.Track is { Locked: false } && (x.Sent is null || x.Changed)).Select(x => (DateOnly?)x.Day).FirstOrDefault();
        foreach (var day in all.GroupBy(x => x.Day))
        {
            var whole = new CheckBox { Content = Ui.Text($"{ReleaseDate.DayTitle(day.Key)}  ·  отрезков: {day.Count()}", 14, false, true), Margin = new Thickness(0, 10, 0, 4) };
            list.Children.Add(whole);
            var rows = new List<Row>();
            foreach (var x in day)
            {
                var line = new DockPanel { Width = 670 }; // состояние стоит ровным столбцом справа
                bool locked = x.Track is { Locked: true };
                string status = locked ? "закрыт неизвестным паролем" : x.Track is null ? "✓ в группе, файла здесь нет" : x.Sent is null ? "не отправлен" : x.Changed ? "изменён после отправки" : "✓ отправлен";
                var st = Ui.Text(status, 12.5, !status.StartsWith('✓'), false, false);
                if (status.StartsWith('✓')) st.SetResourceReference(TextBlock.ForegroundProperty, "Selection");
                line.Children.Add(st.Margin(12, 0, 4, 0).Dock(Dock.Right));
                line.Children.Add(Ui.Text(x.Track?.Title ?? x.Sent!.Title, 13.5, false, false, false));
                var box = new CheckBox { Content = line, Margin = new Thickness(26, 2, 0, 2), HorizontalContentAlignment = HorizontalAlignment.Stretch, IsEnabled = !locked, IsChecked = x.Day == fresh && !locked && x.Track is not null && (x.Sent is null || x.Changed) };
                var row = new Row { Track = x.Track, Sent = x.Sent, Changed = x.Changed, Box = box, Day = x.Day };
                box.Checked += (_, _) => Count();
                box.Unchecked += (_, _) => Count();
                rows.Add(row);
                _rows.Add(row);
                list.Children.Add(box);
            }
            whole.IsChecked = rows.Any(r => r.CanSend) && rows.Where(r => r.CanSend).All(r => r.Box.IsChecked == true);
            whole.Click += (_, _) => { foreach (var r in rows.Where(r => r.Box.IsEnabled)) r.Box.IsChecked = whole.IsChecked; };
        }
        if (all.Count == 0) list.Children.Add(Ui.Text("В этой папке нет файлов .amtrack. Экспортируйте отрезки из лекции с галочкой «Один защищённый файл AudioMark» или выберите другую папку.", 13.5, true));
        if (state.Unpublished) Say("Прошлая отправка прервалась. Нажмите «Отправить», чтобы закончить её.");
        Count();
    }

    private void Count()
    {
        int n = _rows.Count(r => r.CanSend && r.Box.IsChecked == true);
        _send!.Content = n > 0 ? $"Отправить ({n})" : "Отправить";
        _send.IsEnabled = n > 0 || _data.Publisher.Unpublished;
        _remove!.IsEnabled = _rows.Any(r => r.Sent is not null && r.Box.IsChecked == true);
        _key!.IsEnabled = _data.Publisher.Index.Items.Count > 0 && !_data.Publisher.Unpublished;
        _key.ToolTip = _key.IsEnabled ? null : "Сначала отправьте хотя бы один отрезок";
        ToolTipService.SetShowOnDisabled(_key, true);
    }

    internal async Task Send()
    {
        var tracks = _rows.Where(r => r.CanSend && r.Box.IsChecked == true).Select(r => r.Track!).ToList();
        var progress = new Progress<SendProgress>(p =>
        {
            if (!_busy) return;
            _bar.Visibility = Visibility.Visible;
            _bar.Value = p.Total == 0 ? 0 : (p.Done + p.Fraction) / p.Total;
            Say(p.Done >= p.Total ? "Обновляю список выпусков…" : $"Отправляю {p.Done + 1} из {p.Total}: {p.Title}");
        });
        await Do("Отправляю…", ct => Task.Run(() => _publisher.SendAsync(tracks, progress, ct), CancellationToken.None), $"Готово. Слушатели получат отрезки при следующей проверке.");
        if (!_leaving) { string said = _status.Text; bool bad = _data.Publisher.Unpublished; MainPage(); Say(said, bad); }
    }

    private async Task Remove()
    {
        var ids = _rows.Where(r => r.Sent is not null && r.Box.IsChecked == true).Select(r => r.Sent!.Id).ToList();
        if (ids.Count == 0 || !Dialogs.Confirm(this, "Убрать из группы?", $"Отрезков: {ids.Count}. Они удалятся из группы, а у слушателей исчезнут при следующей проверке. Файлы на вашем компьютере останутся.", "Убрать")) return;
        await Do("Убираю…", ct => Task.Run(() => _publisher.RemoveAsync(ids, ct), CancellationToken.None), "Убрано.");
        MainPage();
    }

    internal static class ForChecks
    {
        public static T? Find<T>(DependencyObject root, Func<T, bool> which) where T : DependencyObject
        {
            foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            {
                if (child is T t && which(t)) return t;
                if (Find(child, which) is { } deeper) return deeper;
            }
            return null;
        }
    }
}

/// <summary>Ключ для слушателей: скопировать или сменить.</summary>
public sealed class ListenerKeyDialog : ThemedWindow
{
    private readonly TextBox _key = new() { IsReadOnly = true, TextWrapping = TextWrapping.Wrap, FontSize = 15 };

    public ListenerKeyDialog(Window owner, Publisher publisher)
    {
        SetupDialog(owner, "Ключ для слушателей", 620);
        var body = new StackPanel();
        body.Children.Add(Ui.Text("Отдайте этот ключ слушателю. Он вставит его в «AudioMark Плеер»: кнопка «Выпуски по ключу». Telegram слушателю не нужен, пароль к файлам уже внутри ключа.", 13.5, true).Margin(0, 0, 0, 10));
        _key.FontFamily = (FontFamily)FindResource("MonoFont");
        _key.Text = publisher.State.Key().Text();
        System.Windows.Automation.AutomationProperties.SetName(_key, "Ключ для слушателей");
        body.Children.Add(_key);
        var note = Ui.Text("• Ваших API ID и API Hash в ключе нет, войти в ваш Telegram по нему нельзя.\n• Кто получил ключ, тот может слушать. Если он попал не туда, смените его: новых отрезков по старому ключу не увидят, но уже скачанное у людей останется.\n• Сохраните копию ключа: по нему вы подключите свою группу на новом компьютере.", 12.5, true);
        body.Children.Add(note.Margin(0, 12, 0, 0));
        Button? copy = null, change = null;
        copy = Ui.Button("Скопировать", () =>
        {
            try { Clipboard.SetText(_key.Text); copy!.Content = "Скопировано"; }
            catch (System.Runtime.InteropServices.ExternalException) { copy!.Content = "Буфер занят"; }
        }, true);
        change = Ui.Button("Сменить ключ…", async () =>
        {
            if (!Dialogs.Confirm(this, "Сменить ключ?", "Всем слушателям понадобится новый ключ: со старым они не увидят новых отрезков. Уже скачанное у них останется.", "Сменить")) return;
            change!.IsEnabled = copy.IsEnabled = false;
            change.Content = "Меняю…";
            try
            {
                await Task.Run(() => publisher.ChangeKeyAsync(default));
                _key.Text = publisher.State.Key().Text();
                copy.Content = "Скопировать";
            }
            catch (Exception ex) { Dialogs.Error(this, Title, "Сменить ключ не удалось.\n\n" + TelegramText.Explain(ex)); }
            finally { change.IsEnabled = copy.IsEnabled = true; change.Content = "Сменить ключ…"; }
        });
        SetBody(body, change, copy, Ui.Button("Закрыть", Close));
    }
}
