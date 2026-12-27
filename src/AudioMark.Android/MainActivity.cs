using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Graphics.Drawables;
using Android.OS;
using Android.Text;
using Android.Text.Style;
using Android.Util;
using Android.Views;
using Android.Views.InputMethods;
using Android.Widget;
using AudioMark.Core;

namespace AudioMark.Mobile;

/// <summary>
/// Единственное окно приложения. Два экрана: список отрезков и плеер с текстом, который «печатается»
/// вслед за голосом. Звук ведёт <see cref="Player"/>, поэтому он не прерывается, когда экран гаснет.
/// </summary>
[Activity(Label = "AudioMark Плеер", MainLauncher = true, LaunchMode = LaunchMode.SingleTop, Exported = true,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode,
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar")]
public sealed class MainActivity : Activity
{
    private const int PickFolder = 1, ScanCode = 3;
    private static readonly float[] Speeds = [0.75f, 1f, 1.25f, 1.5f, 1.75f, 2f];

    private Palette _p = Palette.All[0];
    private string _look = "classic"; // вид кнопок, см. Looks
    private bool Classic => _look == "classic";
    /// <summary>Телефон боком: по высоте кнопки и текст друг под другом не помещаются.</summary>
    private bool Short => Resources!.Configuration! is { ScreenHeightDp: < 500 } c && c.ScreenWidthDp > c.ScreenHeightDp;
    private List<MobileTrack> _all = new();
    private List<MobileTrack> _shown = new();
    private string _query = "";
    private DateOnly? _day; // выбранный в календаре выпуск; null — показаны все
    private bool _playerScreen, _calendarScreen;
    private bool _scanning, _scanAgain;
    private bool _restored; // последний отрезок восстанавливается один раз за запуск
    /// <summary>Приложение сейчас на экране.</summary>
    public static bool Visible { get; private set; }
    private long _lastAutoSync = -60_000;
    private Action<string, string>? _fillCloud; // поля открытого окна «Облако»
    private Action<string>? _fillPassword; // поле открытого окна «Пароль»
    private string? _openAfterScan; // отрезок, который ждал пароля
    private TextView? _updateBtn; // «Доступна версия…» над списком
    private string _status = "";
    private readonly Handler _ui = new(Looper.MainLooper!);
    private Java.Lang.Runnable? _tick;

    // экран плеера
    private TextView? _text, _time, _timeLeft, _playBtn, _speedBtn, _note, _link;
    private ImageView? _playIcon; // кнопка воспроизведения в новых видах
    private bool? _iconPlaying;
    private SeekBar? _seek;
    private ScrollView? _scroll;
    private bool _seeking;
    private string? _textKey;
    private int[] _wordStart = [];
    private double[] _wordTime = [];
    private int _shownWords = -1;
    private readonly ForegroundColorSpan _hide = new(Color.Transparent);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _p = Palette.Find(Prefs.Theme(this));
        _look = Prefs.Look(this);
        TrackPasswords.Set(Prefs.TrackPasswords(this));
        Player.SetSpeed(Prefs.Speed(this));
        Player.AutoNext = Prefs.AutoNext(this);
        Player.Changed += OnPlayerChanged;
        PhoneUpdate.Changed += OnUpdateChanged;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.PostNotifications], 2);
        _all = Player.Queue;
        _playerScreen = Player.Current is not null && savedInstanceState?.GetBoolean("player") == true;
        Render();
        KeepScreen(); // окно могло открыться заново, пока звук уже играет
        Rescan();
    }

    public override void OnConfigurationChanged(Android.Content.Res.Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        if (_playerScreen || !Classic) Render(); // расположение зависит от поворота экрана
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutBoolean("player", _playerScreen);
    }

    protected override void OnDestroy()
    {
        Player.Changed -= OnPlayerChanged;
        PhoneUpdate.Changed -= OnUpdateChanged;
        StopTick();
        base.OnDestroy();
    }

    protected override void OnStart()
    {
        base.OnStart();
        Visible = true;
    }

    protected override void OnStop()
    {
        Visible = false;
        base.OnStop();
    }

    protected override void OnResume()
    {
        base.OnResume();
        StartTick();
        _ = PhoneUpdate.CheckQuietly(this);
        // при возвращении в приложение — тихо забрать новое с компьютера (не чаще раза в минуту)
        if (Prefs.CloudAuto(this) && Cloud.IsValidCode(Prefs.CloudCode(this)) && System.Environment.TickCount64 - _lastAutoSync > 60_000)
        {
            _lastAutoSync = System.Environment.TickCount64;
            _ = SyncCloud(quiet: true);
        }
    }

    private void OnUpdateChanged()
    {
        if (_playerScreen) return;
        if (_updateBtn is not null && PhoneUpdate.Found is not null) _updateBtn.Text = PhoneUpdate.Status; // ход загрузки — без перерисовки экрана
        else Render();
    }

    private async Task SyncCloud(bool quiet)
    {
        var result = await PhoneCloud.SyncAsync(this);
        if (result is { } r && (r.Downloaded + r.Removed > 0 || PhoneCloud.NewPasswords))
        {
            Toast.MakeText(this, PhoneCloud.Status, ToastLength.Long)!.Show();
            Rescan();
        }
        else if (!quiet && result is not null) Rescan();
        else if (!quiet && _fillCloud is null) Toast.MakeText(this, PhoneCloud.Status, ToastLength.Long)!.Show(); // окно уже закрыли
    }

    /// <summary>Подключение по QR-коду: код и адреса берутся из него, синхронизация начинается сразу.</summary>
    private async Task Pair(string link)
    {
        if (!Cloud.TryParsePairing(link, out var code, out var address)) return;
        _lastAutoSync = System.Environment.TickCount64; // после камеры приложение «просыпается» — тихая проверка не нужна
        Prefs.SetCloudCode(this, code);
        Prefs.SetCloudAddress(this, address);
        if (_fillCloud is { } fill) fill(code, address); else ShowCloud();
        while (PhoneCloud.Busy) await Task.Delay(200);
        await SyncCloud(quiet: false);
    }

    private void ShowCloud()
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.SetPadding(Dp(22), Dp(6), Dp(22), Dp(6));
        TextView Note(string text, float size = 13.5f)
        {
            var t = new TextView(this) { Text = text };
            t.SetTextSize(ComplexUnitType.Sp, size);
            box.AddView(t, Lp(Match, Wrap, 0, 0, Dp(8), 0, 0));
            return t;
        }
        Note("Отрезки с компьютера по домашней сети Wi‑Fi. На компьютере откройте плеер AudioMark → «Облако для телефона» — там будет QR-код.");
        var scan = new Button(this) { Text = "Сканировать QR-код" };
        box.AddView(scan, Lp(Match, Wrap, 0, 0, Dp(10), 0, 0));
        // ответ — сразу под кнопкой: внизу окна его закрывала бы клавиатура
        var status = Note("", 15);
        var progress = new ProgressBar(this, null, Android.Resource.Attribute.ProgressBarStyleHorizontal) { Indeterminate = true };
        box.AddView(progress, Lp(Match, Wrap));
        Note("Или вручную:").SetPadding(0, Dp(6), 0, 0);
        var code = new EditText(this) { Hint = "Код: XXXX-XXXX-XXXX", Text = Prefs.CloudCode(this), InputType = InputTypes.ClassText | InputTypes.TextFlagCapCharacters | InputTypes.TextFlagNoSuggestions | InputTypes.TextVariationVisiblePassword };
        code.SetSingleLine(true);
        code.ImeOptions = (ImeAction)((int)ImeAction.Done | (int)ImeFlags.ForceAscii); // в коде только латиница и цифры
        box.AddView(code, Lp(Match, Wrap));
        var address = new EditText(this) { Hint = "Адрес компьютера (найдётся сам)", Text = Prefs.CloudAddress(this), InputType = InputTypes.ClassText | InputTypes.TextVariationUri };
        address.SetSingleLine(true);
        box.AddView(address, Lp(Match, Wrap));
        var auto = new CheckBox(this) { Text = "Проверять новое при открытии приложения", Checked = Prefs.CloudAuto(this) };
        box.AddView(auto, Lp(Match, Wrap));

        var scroll = new ScrollView(this);
        scroll.AddView(box);
        var dialog = new AlertDialog.Builder(this).SetTitle("Облако AudioMark")!.SetView(scroll)!
            .SetPositiveButton("Синхронизировать", (_, _) => { })!.SetNegativeButton("Закрыть", (_, _) => { })!.Create()!;
        void Save()
        {
            Prefs.SetCloudCode(this, code.Text?.Trim().ToUpperInvariant() ?? "");
            Prefs.SetCloudAddress(this, address.Text?.Trim() ?? "");
            Prefs.SetCloudAuto(this, auto.Checked);
        }
        void Say(string text)
        {
            status.Text = text;
            status.Visibility = text.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        }
        void Update()
        {
            Say(PhoneCloud.Status);
            progress.Visibility = PhoneCloud.Busy ? ViewStates.Visible : ViewStates.Gone;
            if (dialog.GetButton((int)DialogButtonType.Positive) is { } b) b.Enabled = !PhoneCloud.Busy;
        }
        void HideKeyboard()
        {
            ((InputMethodManager)GetSystemService(InputMethodService)!).HideSoftInputFromWindow(box.WindowToken, HideSoftInputFlags.None);
            code.ClearFocus();
            address.ClearFocus();
            scroll.SmoothScrollTo(0, 0);
        }
        PhoneCloud.Changed += Update;
        _fillCloud = (c, a) => { code.Text = c; address.Text = a; HideKeyboard(); };
        dialog.DismissEvent += (_, _) => { PhoneCloud.Changed -= Update; _fillCloud = null; Save(); };
        dialog.Window!.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateHidden);
        dialog.Show();
        scan.Click += (_, _) =>
        {
            Save();
            HideKeyboard();
            StartActivityForResult(new Intent(this, typeof(ScanActivity)), ScanCode);
        };
        // кнопка не закрывает окно: ход синхронизации виден здесь же
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            Save();
            HideKeyboard();
            if (!Cloud.IsValidCode(Prefs.CloudCode(this))) { Say("Введите код из 12 знаков — он показан на компьютере в окне «Облако». Или сканируйте QR-код."); return; }
            _lastAutoSync = System.Environment.TickCount64;
            _ = SyncCloud(quiet: false);
        };
        Update();
    }

    protected override void OnPause()
    {
        StopTick(); // экран погас или приложение свернули: текст не обновляется, звук продолжается
        base.OnPause();
    }

#pragma warning disable CA1422 // системная кнопка «Назад»: старый способ работает на всех поддерживаемых версиях
    public override void OnBackPressed()
    {
        if (GoBack()) return;
        base.OnBackPressed();
    }
#pragma warning restore CA1422

    // С Android 16 OnBackPressed не вызывается: «Назад» из плеера к списку ловится здесь.
    // Пока открыт список, обработчика нет, и система сворачивает приложение сама.
    private BackHandler? _back;

    /// <summary>Из плеера и календаря «Назад» ведёт к списку, из выпуска — ко всем отрезкам. False — возвращаться некуда.</summary>
    private bool GoBack()
    {
        if (_playerScreen) _playerScreen = false;
        else if (_calendarScreen) _calendarScreen = false;
        else if (_day is not null) _day = null;
        else return false;
        Render();
        return true;
    }

    private void UpdateBack()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(33)) return;
        bool inside = _playerScreen || _calendarScreen || _day is not null;
        if (inside && _back is null)
        {
            _back = new BackHandler(() => GoBack());
            OnBackInvokedDispatcher.RegisterOnBackInvokedCallback(0, _back);
        }
        else if (!inside && _back is not null)
        {
            OnBackInvokedDispatcher.UnregisterOnBackInvokedCallback(_back);
            _back = null;
        }
    }

    private sealed class BackHandler(Action back) : Java.Lang.Object, Android.Window.IOnBackInvokedCallback
    {
        public void OnBackInvoked() => back();
    }

    // ---------- библиотека ----------

    private void Rescan()
    {
        if (_scanning) { _scanAgain = true; return; } // файлы могли добавиться уже после начала поиска
        _scanning = true;
        _status = "Ищу отрезки…";
        if (!_playerScreen) Render();
        Task.Run(() =>
        {
            var found = Library.Scan(this, out int skipped);
            _ui.Post(() =>
            {
                _scanning = false;
                _all = found;
                Player.SetQueue(found);
                _status = skipped > 0 ? $"Не удалось прочитать файлов: {skipped}" : "";
                RestoreLast();
                if (_openAfterScan is { } wanted && Player.Queue.FindIndex(t => t.Key == wanted) is >= 0 and var ready)
                {
                    _openAfterScan = null;
                    Player.Open(this, ready, true);
                    _playerScreen = true;
                    Render();
                }
                if (!_playerScreen) Render();
                if (_scanAgain) { _scanAgain = false; Rescan(); }
            });
        });
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == ScanCode && resultCode == Result.Ok && data?.GetStringExtra(ScanActivity.ResultText) is { } link)
        {
            if (!TrackPassword.TryParseLink(link, out var password)) _ = Pair(link);
            else if (_fillPassword is { } fill) fill(password);
            else ShowPassword(null, password);
        }
        if (requestCode != PickFolder || resultCode != Result.Ok || data?.Data is not { } uri) return;
        try { ContentResolver!.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission); }
        catch (Java.Lang.SecurityException) { Toast.MakeText(this, "Android не дал доступ к этой папке.", ToastLength.Long)!.Show(); return; }
        var folders = Prefs.Folders(this);
        folders.Add(uri);
        Prefs.SetFolders(this, folders);
        Rescan();
    }

    private void ManageFolders()
    {
        var folders = Prefs.Folders(this);
        var names = folders.Select(f => Uri.UnescapeDataString(f.LastPathSegment ?? f.ToString() ?? "")).Append("＋ Добавить папку…").ToArray();
        new AlertDialog.Builder(this)
            .SetTitle("Папки с отрезками")!
            .SetItems(names, (_, e) =>
            {
                if (e.Which == folders.Count) { StartActivityForResult(new Intent(Intent.ActionOpenDocumentTree), PickFolder); return; }
                var f = folders[e.Which];
                new AlertDialog.Builder(this).SetMessage($"Убрать папку «{names[e.Which]}» из плеера? Сами файлы не удаляются.")!
                    .SetPositiveButton("Убрать", (_, _) =>
                    {
                        try { ContentResolver!.ReleasePersistableUriPermission(f, ActivityFlags.GrantReadUriPermission); } catch (Java.Lang.SecurityException) { }
                        folders.RemoveAt(e.Which);
                        Prefs.SetFolders(this, folders);
                        Rescan();
                    })!.SetNegativeButton("Отмена", (_, _) => { })!.Show();
            })!.Show();
    }

    /// <summary>Ввод пароля к отрезкам. Подошедший пароль запоминается, отрезок <paramref name="track"/> сразу играет.</summary>
    private void ShowPassword(MobileTrack? track, string? ready = null)
    {
        var closed = track is not null ? [track] : _all.Where(t => t.Item.Locked).ToList();
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.SetPadding(Dp(22), Dp(6), Dp(22), Dp(6));
        TextView Note(string text, float size)
        {
            var t = new TextView(this) { Text = text };
            t.SetTextSize(ComplexUnitType.Sp, size);
            box.AddView(t, Lp(Match, Wrap, 0, 0, Dp(8), 0, 0));
            return t;
        }
        Note((track is null ? "" : $"Отрезок «{track.Item.Title}» закрыт паролем.\n") + "Вставьте пароль, который дал автор записи, или сканируйте QR-код. Пароль запомнится.", 14);
        var status = Note("", 15);
        status.Visibility = ViewStates.Gone;
        var input = new EditText(this) { Hint = "Пароль", InputType = InputTypes.ClassText | InputTypes.TextFlagMultiLine | InputTypes.TextFlagNoSuggestions | InputTypes.TextVariationVisiblePassword };
        box.AddView(input, Lp(Match, Wrap, 0, 0, Dp(6), 0, 0));
        var scan = new Button(this) { Text = "Сканировать QR-код" };
        box.AddView(scan, Lp(Match, Wrap, 0, 0, Dp(6), 0, 0));
        var scroll = new ScrollView(this);
        scroll.AddView(box);
        var dialog = new AlertDialog.Builder(this).SetTitle("Пароль к отрезкам")!.SetView(scroll)!
            .SetPositiveButton(closed.Count == 0 ? "Запомнить" : "Открыть", (_, _) => { })!.SetNegativeButton("Закрыть", (_, _) => { })!.Create()!;
        void Say(string text)
        {
            status.Text = text;
            status.Visibility = text.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
        }
        async void Try()
        {
            string password = TrackPassword.Normalize(input.Text ?? "");
            if (TrackPassword.Problem(password) is { } problem) { Say(problem); return; }
            var button = dialog.GetButton((int)DialogButtonType.Positive)!;
            button.Enabled = false;
            Say("Проверяю…");
            bool fits = closed.Count == 0 || await Task.Run(() => closed.Any(t => Opens(t, password)));
            button.Enabled = true;
            if (!fits) { Say("Пароль не подошёл. Проверьте, что он введён целиком: большие и маленькие буквы различаются."); return; }
            Prefs.AddTrackPassword(this, password);
            _openAfterScan = track?.Key;
            if (dialog.IsShowing) dialog.Dismiss();
            Toast.MakeText(this, "Пароль запомнен", ToastLength.Short)!.Show();
            Rescan();
        }
        _fillPassword = p => { input.Text = p; Try(); };
        dialog.DismissEvent += (_, _) => _fillPassword = null;
        dialog.Window!.SetSoftInputMode(SoftInput.AdjustResize | SoftInput.StateHidden);
        dialog.Show();
        scan.Click += (_, _) => StartActivityForResult(new Intent(this, typeof(ScanActivity)), ScanCode);
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) => Try(); // окно остаётся, пока пароль не подойдёт
        if (ready is not null) _fillPassword(ready);
    }

    private bool Opens(MobileTrack track, string password)
    {
        try
        {
            using var s = ContentResolver!.OpenInputStream(track.Source)!;
            return TrackPackage.Opens(s, password);
        }
        catch (Exception) { return false; } // файл удалён или недоступен
    }

    private void ForgetPasswords()
    {
        new AlertDialog.Builder(this).SetTitle("Забыть пароли?")!
            .SetMessage("Отрезки с паролем снова закроются на этом устройстве. Чтобы открыть их, пароль понадобится ввести заново.")!
            .SetPositiveButton("Забыть", (_, _) =>
            {
                Prefs.ForgetTrackPasswords(this);
                Player.Pause();
                if (Player.Current is { Protected: true })
                {
                    Player.Release();
                    foreach (var f in new Java.IO.File(CacheDir, "audio").ListFiles() ?? []) f.Delete(); // расшифрованный звук
                }
                Rescan();
            })!.SetNegativeButton("Отмена", (_, _) => { })!.Show();
    }

    private void ShowSettings()
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.SetPadding(Dp(22), Dp(8), Dp(22), 0);
        var resume = new CheckBox(this) { Text = "Продолжать с того же места", Checked = Prefs.Resume(this) };
        resume.SetTextSize(ComplexUnitType.Sp, 16);
        resume.CheckedChange += (_, e) => Prefs.SetResume(this, e.IsChecked);
        box.AddView(resume, Lp(Match, Wrap));
        var note = new TextView(this) { Text = "Отрезок откроется там, где вы остановились, а после запуска приложения — тот, что слушали последним." };
        note.SetTextSize(ComplexUnitType.Sp, 13);
        box.AddView(note, Lp(Match, Wrap, 0, Dp(32), 0, 0, Dp(4)));

        var lookTitle = new TextView(this) { Text = "Вид кнопок" };
        lookTitle.SetTextSize(ComplexUnitType.Sp, 14);
        lookTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        box.AddView(lookTitle, Lp(Match, Wrap, 0, Dp(4), Dp(14), 0, Dp(2)));
        var group = new RadioGroup(this) { Orientation = Orientation.Vertical };
        var ids = new int[Looks.All.Length];
        for (int i = 0; i < Looks.All.Length; i++)
        {
            var radio = new RadioButton(this) { Text = Looks.All[i].Title, Id = View.GenerateViewId() };
            radio.SetTextSize(ComplexUnitType.Sp, 16);
            ids[i] = radio.Id;
            group.AddView(radio);
        }
        group.Check(ids[Math.Max(0, Array.FindIndex(Looks.All, l => l.Key == _look))]);
        group.CheckedChange += (_, e) =>
        {
            int i = Array.IndexOf(ids, e.CheckedId);
            if (i < 0) return;
            _look = Looks.All[i].Key;
            Prefs.SetLook(this, _look);
            Render(); // меняется сразу, экран виден за окном настроек
        };
        box.AddView(group);

        var passTitle = new TextView(this) { Text = "Пароли к отрезкам" };
        passTitle.SetTextSize(ComplexUnitType.Sp, 14);
        passTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        box.AddView(passTitle, Lp(Match, Wrap, 0, Dp(4), Dp(14), 0, Dp(2)));
        var enter = new Button(this) { Text = "Ввести пароль" };
        box.AddView(enter, Lp(Match, Wrap));
        var forget = new Button(this) { Text = $"Забыть пароли ({TrackPasswords.All.Count})", Visibility = TrackPasswords.All.Count > 0 ? ViewStates.Visible : ViewStates.Gone };
        box.AddView(forget, Lp(Match, Wrap));

        var updTitle = new TextView(this) { Text = "Обновления" };
        updTitle.SetTextSize(ComplexUnitType.Sp, 14);
        updTitle.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        box.AddView(updTitle, Lp(Match, Wrap, 0, Dp(4), Dp(14), 0, Dp(2)));
        var updAuto = new CheckBox(this) { Text = "Сообщать о новой версии", Checked = Prefs.UpdateCheck(this) };
        updAuto.SetTextSize(ComplexUnitType.Sp, 16);
        updAuto.CheckedChange += (_, e) => Prefs.SetUpdateCheck(this, e.IsChecked);
        box.AddView(updAuto, Lp(Match, Wrap));
        var updCheck = new Button(this) { Text = "Проверить обновления" };
        box.AddView(updCheck, Lp(Match, Wrap));
        var updState = new TextView(this) { Text = $"Версия {PhoneUpdate.Current(this)}" };
        updState.SetTextSize(ComplexUnitType.Sp, 13);
        box.AddView(updState, Lp(Match, Wrap, 0, Dp(4), Dp(2), 0, Dp(8)));
        var scroll = new ScrollView(this);
        scroll.AddView(box);
        var dialog = new AlertDialog.Builder(this).SetTitle("Настройки")!.SetView(scroll)!
            .SetNeutralButton("Оформление…", (_, _) => ChooseTheme())!
            .SetPositiveButton("Готово", (_, _) => { })!.Create()!;
        enter.Click += (_, _) => { dialog.Dismiss(); ShowPassword(null); };
        forget.Click += (_, _) => { dialog.Dismiss(); ForgetPasswords(); };
        updCheck.Click += async (_, _) =>
        {
            updCheck.Enabled = false;
            updState.Text = "Проверяю…";
            updState.Text = await PhoneUpdate.CheckAsync(this);
            updCheck.Enabled = true;
            if (PhoneUpdate.Found is not null && dialog.IsShowing) dialog.Dismiss(); // кнопка обновления — над списком
        };
        dialog.Show();
    }

    /// <summary>После запуска приложения открывает на паузе отрезок, который слушали последним.</summary>
    private void RestoreLast()
    {
        if (_restored || Player.Queue.Count == 0) return;
        _restored = true;
        if (!Prefs.Resume(this) || Player.Current is not null) return;
        int i = Player.Queue.FindIndex(t => t.Key == Prefs.LastTrack(this));
        if (i >= 0) Player.Open(this, i, false);
    }

    private void ChooseTheme()
    {
        new AlertDialog.Builder(this).SetTitle("Оформление")!
            .SetItems(Palette.All.Select(p => p.Title).ToArray(), (_, e) =>
            {
                _p = Palette.All[e.Which];
                Prefs.SetTheme(this, _p.Key);
                Render();
            })!.Show();
    }

    // ---------- оформление ----------

    private int Dp(float v) => (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, v, Resources!.DisplayMetrics);

    private GradientDrawable Box(int fill, int stroke, float radius = 12)
    {
        var g = new GradientDrawable();
        g.SetColor(fill);
        g.SetCornerRadius(Dp(radius));
        if (stroke != 0) g.SetStroke(Dp(1), new Color(stroke));
        return g;
    }

    private TextView Label(string text, float size, int color, bool bold = false)
    {
        var t = new TextView(this) { Text = text };
        t.SetTextSize(ComplexUnitType.Sp, size);
        t.SetTextColor(new Color(color));
        if (bold) t.SetTypeface(Typeface.DefaultBold, TypefaceStyle.Bold);
        return t;
    }

    /// <summary>Подложка с заданными скруглениями и отзывом на касание (для новых видов кнопок).</summary>
    private Drawable Touch(Color fill, float tl, float tr, float br, float bl, Color? ring = null)
    {
        float[] radii = [Dp(tl), Dp(tl), Dp(tr), Dp(tr), Dp(br), Dp(br), Dp(bl), Dp(bl)];
        var shape = new GradientDrawable();
        shape.SetColor(fill);
        shape.SetCornerRadii(radii);
        if (ring is { } stroke) shape.SetStroke(Dp(2), stroke);
        var mask = new GradientDrawable();
        mask.SetColor(Color.White);
        mask.SetCornerRadii(radii);
        var ripple = new Color(_p.Light ? 0x22000000 : 0x33FFFFFF);
        return new RippleDrawable(Android.Content.Res.ColorStateList.ValueOf(ripple), shape, mask);
    }

    private Drawable Touch(Color fill, float radius, Color? ring = null) => Touch(fill, radius, radius, radius, radius, ring);

    /// <summary>Кнопка со значком (новые виды).</summary>
    private ImageView IconBtn(string icon, string hint, Action click, int color, Drawable back, int padding)
    {
        var v = new ImageView(this) { Clickable = true, ContentDescription = hint };
        v.SetImageDrawable(new PlayerIcon(icon, new Color(color)));
        v.SetScaleType(ImageView.ScaleType.FitCenter);
        v.SetPadding(padding, padding, padding, padding);
        v.Background = back;
        v.Click += (_, _) => click();
        return v;
    }

    private TextView Btn(string text, Action click, bool accent = false, float size = 15)
    {
        bool minimal = _look == "minimal";
        var b = Label(text, size, accent ? (minimal ? _p.Accent : _p.AccentText) : _p.Text, accent);
        b.Gravity = GravityFlags.Center;
        b.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
        b.Background = Classic ? Box(accent ? _p.Accent : _p.PanelAlt, accent ? 0 : _p.Border, 10)
            : minimal ? Touch(Color.Transparent, 22, accent ? new Color(_p.Accent) : null)
            : Touch(new Color(accent ? _p.Accent : _p.PanelAlt), 24);
        b.Clickable = true;
        b.Click += (_, _) => click();
        return b;
    }

    private static LinearLayout.LayoutParams Lp(int w, int h, float weight = 0, int l = 0, int t = 0, int r = 0, int b = 0)
    {
        var lp = new LinearLayout.LayoutParams(w, h, weight);
        lp.SetMargins(l, t, r, b);
        return lp;
    }

    private const int Match = ViewGroup.LayoutParams.MatchParent, Wrap = ViewGroup.LayoutParams.WrapContent;

    private void Render()
    {
        Window!.DecorView.SetBackgroundColor(new Color(_p.Bg));
        if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
        {
            int light = (int)(WindowInsetsControllerAppearance.LightStatusBars | WindowInsetsControllerAppearance.LightNavigationBars);
            Window.InsetsController?.SetSystemBarsAppearance(_p.Light ? light : 0, light);
        }
        var root = new InsetLayout(this) { Orientation = Orientation.Vertical };
        root.SetBackgroundColor(new Color(_p.Bg));
        _updateBtn = null;
        _text = null; _seek = null; _textKey = null; _shownWords = -1;
        _playBtn = null; _playIcon = null; _timeLeft = null; _iconPlaying = null;
        LinearLayout page = root;
        if (!Classic && !(_playerScreen && Short) && Resources!.Configuration!.ScreenWidthDp > 760)
        {
            page = new LinearLayout(this) { Orientation = Orientation.Vertical };
            root.SetGravity(GravityFlags.CenterHorizontal);
            root.AddView(page, new LinearLayout.LayoutParams(Dp(720), Match));
        }
        if (_playerScreen && Player.Current is not null) BuildPlayer(page); else { _playerScreen = false; if (_calendarScreen) BuildCalendar(page); else BuildList(page); }
        UpdateBack();
        SetContentView(root);
        root.RequestApplyInsets();
        if (_playerScreen) Sync();
    }

    /// <summary>Содержимое не заходит под строку состояния и панель навигации.</summary>
    internal sealed class InsetLayout(Context ctx) : LinearLayout(ctx)
    {
        public override WindowInsets? OnApplyWindowInsets(WindowInsets? insets)
        {
            if (insets is null) return insets;
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            {
                var i = insets.GetInsets(WindowInsets.Type.SystemBars() | WindowInsets.Type.DisplayCutout() | WindowInsets.Type.Ime());
                SetPadding(i.Left, i.Top, i.Right, i.Bottom);
            }
            else
            {
#pragma warning disable CA1422
                SetPadding(insets.SystemWindowInsetLeft, insets.SystemWindowInsetTop, insets.SystemWindowInsetRight, insets.SystemWindowInsetBottom);
#pragma warning restore CA1422
            }
            return insets;
        }
    }

    // ---------- экран списка ----------

    private void BuildList(LinearLayout root)
    {
        int pad = Dp(16);
        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        head.SetGravity(GravityFlags.CenterVertical);
        head.SetPadding(pad, Dp(14), pad, Dp(6));
        head.AddView(Label("AudioMark Плеер", 22, _p.Text, true), Lp(0, Wrap, 1));
        head.AddView(Label(_all.Count == 0 ? "" : _day is null ? _all.Count.ToString() : $"{_all.Count(t => t.Item.Day == _day)} из {_all.Count}", 14, _p.TextDim));
        root.AddView(head);

        var search = new EditText(this) { Hint = "Поиск по названию и тексту", Text = _query };
        search.SetSingleLine(true);
        search.SetTextSize(ComplexUnitType.Sp, 16);
        search.SetTextColor(new Color(_p.Text));
        search.SetHintTextColor(new Color(_p.TextDim));
        search.Background = Box(_p.InputBg, _p.Border, Classic ? 10 : 24);
        search.SetPadding(Dp(14), Dp(11), Dp(14), Dp(11));
        var searchRow = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        searchRow.SetGravity(GravityFlags.CenterVertical);
        searchRow.AddView(search, Lp(0, Wrap, 1));
        searchRow.AddView(IconBtn("calendar", "Календарь выпусков", () => { _calendarScreen = true; Render(); }, _p.Text,
            Classic ? Box(_p.PanelAlt, _p.Border, 10) : _look == "minimal" ? Touch(Color.Transparent, 24) : Touch(new Color(_p.PanelAlt), 24), Dp(11)), Lp(Dp(48), Dp(48), 0, Dp(8)));
        root.AddView(searchRow, Lp(Match, Wrap, 0, pad, Dp(6), pad, Dp(8)));

        if (_day is not null && !_scanning && !_all.Any(t => t.Item.Day == _day)) _day = null; // отрезки этого выпуска удалили
        if (_day is { } day)
            root.AddView(Btn($"{ReleaseDate.DayTitle(day)}   ✕ показать все", () => { _day = null; Render(); }, true, 14.5f), Lp(Match, Wrap, 0, pad, 0, pad, Dp(8)));

        if (PhoneUpdate.Found is not null)
        {
            _updateBtn = Btn(PhoneUpdate.Status, () => _ = PhoneUpdate.InstallAsync(this), true, 14.5f);
            root.AddView(_updateBtn, Lp(Match, Wrap, 0, pad, 0, pad, Dp(8)));
        }
        int closed = _all.Count(t => t.Item.Locked);
        if (closed > 0) root.AddView(Btn($"Ввести пароль (закрыто отрезков: {closed})", () => ShowPassword(null), true, 14.5f), Lp(Match, Wrap, 0, pad, 0, pad, Dp(8)));

        var list = new ListView(this) { Divider = null, DividerHeight = 0 };
        list.Selector = new ColorDrawable(Color.Transparent);
        var empty = Label("", 15, _p.TextDim);
        empty.SetPadding(Dp(24), Dp(30), Dp(24), Dp(30));
        empty.SetLineSpacing(0, 1.3f);
        var body = new FrameLayout(this);
        body.AddView(list, new FrameLayout.LayoutParams(Match, Match));
        body.AddView(empty, new FrameLayout.LayoutParams(Match, Wrap));
        root.AddView(body, Lp(Match, 0, 1));

        void Fill()
        {
            _shown = _all.Where(t => (_day is null || t.Item.Day == _day) && TrackLibrary.Matches(t.Item, _query)).ToList();
            list.Adapter = new TrackAdapter(this, WithDays(_shown));
            empty.Visibility = _shown.Count == 0 ? ViewStates.Visible : ViewStates.Gone;
            empty.Text = _scanning ? "Ищу отрезки…"
                : _all.Count == 0 && Prefs.Folders(this).Count == 0 ? "Отрезков пока нет.\n\nНажмите «Облако», чтобы получить их с компьютера по Wi‑Fi, или «Папки», чтобы выбрать папку на телефоне: файлы .amtrack либо звук вместе с текстовым файлом."
                : _all.Count == 0 ? "В выбранных папках отрезков не найдено.\n\nПлеер показывает файлы .amtrack и звуковые файлы, рядом с которыми лежит TXT с тем же именем."
                : "По этому запросу ничего не найдено.";
        }
        Fill();
        search.TextChanged += (_, _) => { _query = search.Text ?? ""; Fill(); };
        list.ItemClick += (_, e) =>
        {
            if (((TrackAdapter)list.Adapter!).At(e.Position) is not { } t) return; // заголовок дня
            if (t.Item.Locked) { ShowPassword(t); return; }
            int idx = Player.Queue.FindIndex(x => x.Key == t.Key);
            if (idx < 0) return;
            if (Player.Current?.Key != t.Key) Player.Open(this, idx, true);
            _playerScreen = true;
            Render();
        };

        if (_status.Length > 0)
        {
            var st = Label(_status, 12.5f, _p.TextDim);
            st.SetPadding(pad, Dp(4), pad, 0);
            root.AddView(st);
        }
        if (Player.Current is { } cur)
        {
            // мини-плеер: что играет сейчас
            var mini = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            mini.SetGravity(GravityFlags.CenterVertical);
            mini.SetPadding(Dp(14), Dp(8), Dp(8), Dp(8));
            mini.Background = Classic ? Box(_p.Panel, _p.Border) : Box(_p.Panel, 0, 32);
            var name = Label(cur.Item.Title, 15, _p.Text, true);
            name.SetSingleLine(true);
            name.Ellipsize = TextUtils.TruncateAt.End;
            mini.AddView(name, Lp(0, Wrap, 1));
            if (Classic)
                mini.AddView(Btn(Player.Playing ? "❚❚" : "▶", () => Player.Toggle(this), true), Lp(Dp(54), Wrap));
            else
            {
                bool minimal = _look == "minimal";
                var back = minimal ? Touch(Color.Transparent, 24, new Color(_p.Accent)) : Touch(new Color(_p.Accent), 24);
                mini.AddView(IconBtn(Player.Playing ? "pause" : "play", Player.Playing ? "Пауза" : "Воспроизвести",
                    () => Player.Toggle(this), minimal ? _p.Accent : _p.AccentText, back, Dp(12)), Lp(Dp(_look == "capsule" ? 76 : 48), Dp(48)));
            }
            mini.Clickable = true;
            mini.Click += (_, _) => { _playerScreen = true; Render(); };
            root.AddView(mini, Lp(Match, Wrap, 0, pad, Dp(8), pad, 0));
        }
        var bar = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        bar.SetPadding(pad, Dp(10), pad, Dp(12));
        void Add(string text, Action click, float weight, int gap)
        {
            var b = Btn(text, click, false, 13.5f);
            b.SetPadding(Dp(4), Dp(10), Dp(4), Dp(10)); // четыре кнопки должны помещаться и на узком телефоне
            b.SetSingleLine(true);
            bar.AddView(b, Lp(0, Wrap, weight, 0, 0, gap, 0));
        }
        Add("Облако", ShowCloud, 1, Dp(6));
        Add("Папки", ManageFolders, 0.9f, Dp(6));
        Add("Обновить", Rescan, 1.15f, Dp(6));
        Add("Настройки", ShowSettings, 1.25f, 0);
        root.AddView(bar);
    }

    /// <summary>Список с заголовками дней (если выпусков несколько): строка — день или отрезок.</summary>
    private static List<(DateOnly Day, MobileTrack? Track)> WithDays(List<MobileTrack> tracks)
    {
        var rows = new List<(DateOnly, MobileTrack?)>();
        bool headers = tracks.Select(t => t.Item.Day).Distinct().Skip(1).Any();
        DateOnly? group = null;
        foreach (var t in tracks)
        {
            if (headers && t.Item.Day != group) rows.Add((t.Item.Day, null));
            group = t.Item.Day;
            rows.Add((t.Item.Day, t));
        }
        return rows;
    }

    // ---------- календарь выпусков ----------

    private void BuildCalendar(LinearLayout root)
    {
        int pad = Dp(16);
        var head = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        head.SetGravity(GravityFlags.CenterVertical);
        head.AddView(Label("Выпуски по дням", 22, _p.Text, true), Lp(0, Wrap, 1));
        var close = Btn("✕", () => GoBack());
        close.ContentDescription = "Вернуться к списку";
        head.AddView(close, Lp(Dp(48), Wrap));
        root.AddView(head, Lp(Match, Wrap, 0, pad, Dp(14), pad, Dp(6)));

        LinearLayout Row(int height)
        {
            var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            row.LayoutParameters = Lp(Match, Dp(height), 0, Dp(8), 0, Dp(8));
            return row;
        }
        TextView Number(string text, float size, int color, bool bold = false)
        {
            var t = Label(text, size, color, bold);
            t.Gravity = GravityFlags.Center;
            return t;
        }
        var week = Row(30);
        foreach (var name in new[] { "пн", "вт", "ср", "чт", "пт", "сб", "вс" }) week.AddView(Number(name, 13, _p.TextDim), Lp(0, Match, 1));
        root.AddView(week);

        var months = new LinearLayout(this) { Orientation = Orientation.Vertical };
        months.SetPadding(0, 0, 0, Dp(16));
        var scroll = new ScrollView(this);
        scroll.AddView(months);
        root.AddView(scroll, Lp(Match, 0, 1));
        var days = ReleaseCalendar.Days(_all.Select(t => t.Item));
        if (days.Count == 0) months.AddView(Label("Отрезков пока нет.", 15, _p.TextDim), Lp(Match, Wrap, 0, pad, Dp(16), pad));
        View? target = null;
        foreach (var month in ReleaseCalendar.Months(days.Keys))
        {
            var title = Number(ReleaseDate.MonthTitle(month), 17, _p.Text, true);
            months.AddView(title, Lp(Match, Wrap, 0, 0, Dp(18), 0, Dp(6)));
            if (target is null || _day is null || month <= _day) target = title;
            int offset = ReleaseCalendar.Offset(month), count = DateTime.DaysInMonth(month.Year, month.Month);
            LinearLayout? row = null;
            for (int cell = 0; cell < (offset + count + 6) / 7 * 7; cell++)
            {
                if (cell % 7 == 0) months.AddView(row = Row(50));
                int day = cell - offset + 1;
                View view = day < 1 || day > count ? new View(this) : DayCell(new DateOnly(month.Year, month.Month, day), days);
                row!.AddView(view, Lp(0, Match, 1));
            }
        }
        if (target is not null) scroll.Post(() => scroll.ScrollTo(0, target.Top - Dp(8)));

        View DayCell(DateOnly date, SortedDictionary<DateOnly, int> filled)
        {
            if (!filled.TryGetValue(date, out int tracks)) return Number(date.Day.ToString(), 15.5f, _p.Text);
            var cell = new FrameLayout(this) { Clickable = true, ContentDescription = $"{ReleaseDate.DayTitle(date)}, отрезков: {tracks}" };
            cell.Click += (_, _) => { _day = date; _query = ""; _calendarScreen = false; Render(); };
            var circle = Number(date.Day.ToString(), 15.5f, _p.AccentText, true);
            circle.Background = Touch(new Color(_p.Accent), 21, date == _day ? new Color(_p.Text) : null);
            cell.AddView(circle, new FrameLayout.LayoutParams(Dp(42), Dp(42), GravityFlags.Center));
            var badge = Number(tracks.ToString(), 11, _p.Bg, true);
            badge.SetMinWidth(Dp(18));
            badge.SetPadding(Dp(4), 0, Dp(4), 0);
            badge.Background = Box(_p.Text, 0, 9);
            var place = new FrameLayout.LayoutParams(Wrap, Dp(18), GravityFlags.Top | GravityFlags.CenterHorizontal);
            place.SetMargins(Dp(17), Dp(1), 0, 0); // от середины клетки — к правому верхнему краю кружка
            cell.AddView(badge, place);
            return cell;
        }
    }

    private sealed class TrackAdapter(MainActivity a, List<(DateOnly Day, MobileTrack? Track)> items) : BaseAdapter
    {
        public MobileTrack? At(int position) => items[position].Track;
        public override bool AreAllItemsEnabled() => false;
        public override bool IsEnabled(int position) => At(position) is not null;
        public override int Count => items.Count;
        public override Java.Lang.Object? GetItem(int position) => null;
        public override long GetItemId(int position) => position;

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            if (At(position) is not { } t)
            {
                var day = a.Label(ReleaseDate.DayTitle(items[position].Day), 13.5f, a._p.TextDim, true);
                day.SetPadding(a.Dp(24), a.Dp(12), a.Dp(24), a.Dp(4));
                return day;
            }
            bool current = Player.Current?.Key == t.Key;
            var card = new LinearLayout(a) { Orientation = Orientation.Vertical };
            card.SetPadding(a.Dp(14), a.Dp(11), a.Dp(14), a.Dp(11));
            card.Background = a.Box(current ? a._p.PanelAlt : a._p.Bg, current ? a._p.Accent : 0, a.Classic ? 12 : a._look == "capsule" ? 28 : 20);
            card.AddView(a.Label(t.Item.Title, 16.5f, a._p.Text, true));
            if (t.Item.Lecture.Length > 0)
            {
                var l = a.Label(t.Item.Lecture, 13, a._p.TextDim);
                l.SetSingleLine(true);
                l.Ellipsize = TextUtils.TruncateAt.End;
                card.AddView(l);
            }
            string meta = t.Item.Locked ? "Закрыт паролем — нажмите, чтобы ввести" : string.Join("  ·  ", new[] { t.Item.Range, Clock(t.Item.DurationSec) }.Where(s => s.Length > 0));
            var m = a.Label(meta, 12.5f, a._p.TextDim);
            card.AddView(m);
            var wrap = new FrameLayout(a);
            wrap.SetPadding(a.Dp(10), a.Dp(3), a.Dp(10), a.Dp(3));
            wrap.AddView(card);
            return wrap;
        }
    }

    // ---------- экран плеера ----------

    private void BuildPlayer(LinearLayout root)
    {
        var t = Player.Current!;
        int pad = Dp(16);
        // на невысоком экране — две колонки: слева кнопки, справа текст
        LinearLayout left = root, right = root;
        if (Short)
        {
            root.Orientation = Orientation.Horizontal;
            left = new LinearLayout(this) { Orientation = Orientation.Vertical };
            right = new LinearLayout(this) { Orientation = Orientation.Vertical };
            var controls = new ScrollView(this);
            controls.AddView(left);
            root.AddView(controls, new LinearLayout.LayoutParams(0, Match, 1));
            root.AddView(right, new LinearLayout.LayoutParams(0, Match, 1));
        }
        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        top.SetGravity(GravityFlags.CenterVertical);
        top.SetPadding(Dp(8), Dp(8), pad, 0);
        top.AddView(Btn("‹ Отрезки", () => { _playerScreen = false; Render(); }, false, 14));
        left.AddView(top);

        var title = Label(t.Item.Title, 21, _p.Text, true);
        title.SetPadding(pad, Dp(8), pad, 0);
        left.AddView(title);
        string sub = string.Join("  ·  ", new[] { t.Item.Lecture, t.Item.Range.Length > 0 ? "в оригинале " + t.Item.Range : "" }.Where(s => s.Length > 0));
        if (sub.Length > 0)
        {
            var s = Label(sub, 13, _p.TextDim);
            s.SetPadding(pad, Dp(2), pad, 0);
            left.AddView(s);
        }

        // карточка управления
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        card.Background = Classic ? Box(_p.Panel, _p.Border) : _look == "minimal" ? null : Box(_p.Panel, 0, _look == "capsule" ? 32 : 28);
        _seek = new SeekBar(this) { Max = 1000 };
        _seek.StartTrackingTouch += (_, _) => _seeking = true;
        _seek.StopTrackingTouch += (_, e) => { _seeking = false; Player.Seek((int)((long)Player.DurationMs * e.SeekBar!.Progress / 1000)); Sync(); };
        if (Classic) BuildClassicControls(card); else BuildModernControls(card);
        left.AddView(card, Lp(Match, Wrap, 0, pad, Dp(10), pad, Short ? Dp(10) : 0));

        // текст
        _scroll = new ScrollView(this);
        _scroll.Background = Classic ? Box(_p.InputBg, _p.Border) : Box(_p.InputBg, _look == "minimal" ? _p.Border : 0, 24);
        var inner = new LinearLayout(this) { Orientation = Orientation.Vertical };
        inner.SetPadding(Dp(14), Dp(12), Dp(14), Dp(14));
        _text = Label("", 18, _p.Text);
        _text.SetLineSpacing(0, 1.45f);
        _text.SetTextIsSelectable(false);
        inner.AddView(_text);
        _scroll.AddView(inner);
        right.AddView(_scroll, Lp(Match, 0, 1, pad, Dp(10), pad, 0));
        // пояснение стоит под полем текста: внутри поля место заранее занято ещё не напечатанными словами
        _note = Label("", 12, _p.TextDim);
        _note.SetPadding(pad + Dp(2), Dp(4), pad, 0);
        _note.Visibility = ViewStates.Gone;
        right.AddView(_note);
        // касание слова — переход к нему
        float downX = 0, downY = 0;
        _text.Touch += (_, e) =>
        {
            var ev = e.Event!;
            e.Handled = false;
            if (ev.Action == MotionEventActions.Down) { downX = ev.GetX(); downY = ev.GetY(); e.Handled = true; }
            else if (ev.Action == MotionEventActions.Up && Math.Abs(ev.GetX() - downX) < Dp(10) && Math.Abs(ev.GetY() - downY) < Dp(10) && _wordStart.Length > 0)
            {
                int off = _text.GetOffsetForPosition(ev.GetX(), ev.GetY());
                int w = Array.FindLastIndex(_wordStart, s => s <= off);
                if (w >= 0) { Player.Seek((int)(_wordTime[w] * 1000)); if (!Player.Playing) Player.Play(this); }
                e.Handled = true;
            }
        };

        // ссылка на YouTube
        var linkCard = new LinearLayout(this) { Orientation = Orientation.Vertical };
        linkCard.SetPadding(Dp(12), Dp(8), Dp(12), Dp(10));
        linkCard.Background = Classic ? Box(_p.Panel, _p.Border) : Box(_p.Panel, 0, 24);
        _link = Label("", 13, _p.TextDim);
        _link.SetSingleLine(true);
        _link.Ellipsize = TextUtils.TruncateAt.Middle;
        linkCard.AddView(_link, Lp(Match, Wrap, 0, 0, 0, 0, Dp(6)));
        if (t.Item.YoutubeUrl is not null)
        {
            var lr = new LinearLayout(this) { Orientation = Orientation.Horizontal };
            lr.AddView(Btn("Скопировать", () => CopyLink(false), false, 13.5f), Lp(0, Wrap, 1, 0, 0, Dp(6), 0));
            lr.AddView(Btn("На этот момент", () => CopyLink(true), false, 13.5f), Lp(0, Wrap, 1.2f, 0, 0, Dp(6), 0));
            lr.AddView(Btn("Открыть", OpenLink, false, 13.5f), Lp(0, Wrap, 0.9f));
            linkCard.AddView(lr);
        }
        right.AddView(linkCard, Lp(Match, Wrap, 0, pad, Dp(10), pad, Dp(12)));
    }

    // ---------- кнопки управления ----------

    private void NextSpeed()
    {
        int i = Array.FindIndex(Speeds, s => Math.Abs(s - Player.Speed) < 0.01f);
        float next = Speeds[(i + 1 + Speeds.Length) % Speeds.Length];
        Player.SetSpeed(next);
        Prefs.SetSpeed(this, next);
    }

    private CheckBox AutoNextBox()
    {
        var auto = new CheckBox(this) { Text = "Играть подряд", Checked = Player.AutoNext };
        auto.SetTextColor(new Color(_p.Text));
        auto.SetTextSize(ComplexUnitType.Sp, 14);
        auto.ButtonTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Accent));
        auto.CheckedChange += (_, e) => { Player.AutoNext = e.IsChecked; Prefs.SetAutoNext(this, e.IsChecked); };
        return auto;
    }

    private void BuildClassicControls(LinearLayout card)
    {
        _seek!.ProgressTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Accent));
        _seek.ThumbTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Accent));
        _seek.ProgressBackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Border));
        card.AddView(_seek!, Lp(Match, Wrap));
        _time = Label("00:00 / 00:00", 13, _p.TextDim);
        _time.FontFeatureSettings = "tnum"; // цифры одной ширины: время не «дрожит»
        _time.Gravity = GravityFlags.Right;
        card.AddView(_time, Lp(Match, Wrap, 0, 0, 0, Dp(8), Dp(6)));
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.CenterVertical);
        row.AddView(Btn("⏮", () => Player.Step(this, -1), false, 18), Lp(0, Wrap, 1, 0, 0, Dp(8), 0));
        _playBtn = Btn("▶", () => Player.Toggle(this), true, 20);
        row.AddView(_playBtn, Lp(0, Wrap, 1.6f, 0, 0, Dp(8), 0));
        row.AddView(Btn("⏭", () => Player.Step(this, 1), false, 18), Lp(0, Wrap, 1, 0, 0, Dp(8), 0));
        _speedBtn = Btn("×1", NextSpeed, false, 15);
        row.AddView(_speedBtn, Lp(0, Wrap, 1.1f));
        card.AddView(row);
        card.AddView(AutoNextBox(), Lp(Wrap, Wrap, 0, 0, Dp(4), 0, 0));
    }

    /// <summary>Новые виды: дорожка во всю ширину, время по краям, кнопки по центру, ниже скорость и «подряд».</summary>
    private void BuildModernControls(LinearLayout card)
    {
        bool capsule = _look == "capsule", minimal = _look == "minimal";
        var accent = new Color(_p.Accent);
        _seek!.ProgressDrawable = Looks.Track(Dp(capsule ? 14 : minimal ? 2 : 5), Dp(capsule ? 7 : 3), new Color(_p.Border), accent);
        _seek.SetThumb(capsule ? Looks.Thumb(Dp(6), Dp(34), Dp(3), accent, Dp(5), new Color(_p.Panel))
            : Looks.Thumb(Dp(minimal ? 11 : 17), Dp(minimal ? 11 : 17), Dp(9), accent));
        _seek.SplitTrack = false;
        card.AddView(_seek, Lp(Match, Wrap, 0, 0, Dp(4), 0, 0));

        var times = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        times.SetPadding(Dp(15), 0, Dp(15), 0);
        _timeLeft = Label("00:00", 13, _p.TextDim);
        _time = Label("00:00", 13, _p.TextDim);
        _timeLeft.FontFeatureSettings = _time.FontFeatureSettings = "tnum";
        _time.Gravity = GravityFlags.Right;
        times.AddView(_timeLeft, Lp(0, Wrap, 1));
        times.AddView(_time, Lp(0, Wrap, 1));
        card.AddView(times);

        void Prev() => Player.Step(this, -1);
        void Next() => Player.Step(this, 1);
        void Toggle() => Player.Toggle(this);
        var row = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        row.SetGravity(GravityFlags.Center);
        int width = Match;
        if (capsule)
        {
            // связанная группа «пилюль»: наружные углы круглые, внутренние — небольшие
            var tonal = new Color(_p.PanelAlt);
            row.AddView(IconBtn("prev", "Предыдущий отрезок", Prev, _p.Text, Touch(tonal, 32, 12, 12, 32), Dp(20)), Lp(0, Dp(64), 1));
            _playIcon = IconBtn("play", "Воспроизвести", Toggle, _p.AccentText, Touch(accent, 32), Dp(16));
            row.AddView(_playIcon, Lp(0, Dp(64), 1.7f, Dp(6), 0, Dp(6), 0));
            row.AddView(IconBtn("next", "Следующий отрезок", Next, _p.Text, Touch(tonal, 12, 32, 32, 12), Dp(20)), Lp(0, Dp(64), 1));
            width = Math.Min(Dp(340), Resources!.DisplayMetrics!.WidthPixels - Dp(56));
        }
        else
        {
            int side = minimal ? 52 : 58, big = minimal ? 68 : 78;
            var skipBack = () => Touch(Color.Transparent, side / 2f);
            int skipColor = minimal ? _p.TextDim : _p.Text;
            row.AddView(IconBtn("prev", "Предыдущий отрезок", Prev, skipColor, skipBack(), Dp(minimal ? 14 : 15)), Lp(Dp(side), Dp(side)));
            _playIcon = minimal
                ? IconBtn("play", "Воспроизвести", Toggle, _p.Accent, Touch(Color.Transparent, big / 2f, accent), Dp(22))
                : IconBtn("play", "Воспроизвести", Toggle, _p.AccentText, Touch(accent, big / 2f), Dp(23));
            if (!minimal) _playIcon.Elevation = Dp(6);
            row.AddView(_playIcon, Lp(Dp(big), Dp(big), 0, Dp(26), Dp(4), Dp(26), Dp(6)));
            row.AddView(IconBtn("next", "Следующий отрезок", Next, skipColor, skipBack(), Dp(minimal ? 14 : 15)), Lp(Dp(side), Dp(side)));
        }
        var holder = new LinearLayout(this) { Orientation = Orientation.Vertical };
        holder.SetGravity(GravityFlags.CenterHorizontal);
        holder.SetClipChildren(false);
        row.SetClipChildren(false);
        row.SetClipToPadding(false);
        holder.AddView(row, new LinearLayout.LayoutParams(width, Wrap));
        card.AddView(holder, Lp(Match, Wrap, 0, 0, Dp(6), 0, 0));

        var extra = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        extra.SetGravity(GravityFlags.Center);
        _speedBtn = Btn("×1", NextSpeed, false, 14);
        _speedBtn.SetPadding(Dp(8), Dp(7), Dp(8), Dp(7));
        extra.AddView(_speedBtn, Lp(Dp(72), Wrap));
        extra.AddView(AutoNextBox(), Lp(Wrap, Wrap, 0, Dp(20), 0, 0, 0));
        card.AddView(extra, Lp(Match, Wrap, 0, 0, Dp(8), 0, 0));
    }

    private string? CurrentLink(bool atMoment)
    {
        var item = Player.Current?.Item;
        if (item?.YoutubeUrl is null) return null;
        return atMoment ? item.LinkAt(Player.PositionMs / 1000.0) ?? item.YoutubeUrl : item.YoutubeUrl;
    }

    private void CopyLink(bool atMoment)
    {
        if (CurrentLink(atMoment) is not { } url) return;
        ((Android.Content.ClipboardManager)GetSystemService(ClipboardService)!).PrimaryClip = ClipData.NewPlainText("YouTube", url);
        Toast.MakeText(this, atMoment ? "Ссылка на текущий момент скопирована" : "Ссылка скопирована", ToastLength.Short)!.Show();
    }

    private void OpenLink()
    {
        if (CurrentLink(true) is not { } url) return;
        try { StartActivity(new Intent(Intent.ActionView, Android.Net.Uri.Parse(url))); }
        catch (ActivityNotFoundException) { Toast.MakeText(this, "Нет приложения, которое открывает ссылки.", ToastLength.Long)!.Show(); }
    }

    /// <summary>Готовит текст отрезка: одна строка со всеми словами и таблица «слово → место в строке и время».</summary>
    private void LoadText(MobileTrack t)
    {
        _textKey = t.Key;
        _shownWords = -1;
        var item = t.Item;
        if (!item.HasTimings)
        {
            _wordStart = []; _wordTime = [];
            _text!.Text = item.Lines.Count > 0 ? string.Join("\n", Sentences.Split(string.Join(" ", item.Lines))) : "У этого отрезка нет текста.";
            _note!.Text = item.Lines.Count > 0 ? "Текст показан целиком: у отрезка нет времени фраз (рядом со звуком не было файла субтитров)." : "";
            _note.Visibility = _note.Text.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
            return;
        }
        var sb = new System.Text.StringBuilder();
        var starts = new List<int>();
        var times = new List<double>();
        // каждое предложение начинается с новой строки, после долгой паузы — с пустой строкой
        foreach (var line in Sentences.Lines(item.Cues))
        {
            if (sb.Length > 0) { sb.Length--; sb.Append(line.AfterPause ? "\n\n" : "\n"); }
            foreach (var w in line.Words)
            {
                starts.Add(sb.Length);
                times.Add(w.Time);
                sb.Append(w.Text.Trim()).Append(' ');
            }
        }
        _wordStart = starts.ToArray();
        _wordTime = times.ToArray();
        _text!.SetText(new SpannableString(sb.ToString().TrimEnd()), TextView.BufferType.Spannable);
        _note!.Text = item.HasWordTimings ? "" : "Слова появляются приблизительно: у этого отрезка известно время фраз, но не отдельных слов.";
        _note.Visibility = _note.Text.Length > 0 ? ViewStates.Visible : ViewStates.Gone;
    }

    /// <summary>Показывает только уже прозвучавшие слова; пока отрезок не запущен — весь текст.</summary>
    private void ShowWords(double posSec)
    {
        if (_text is null || _wordStart.Length == 0) return;
        int lo = 0, hi = _wordTime.Length - 1, idx = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (_wordTime[mid] <= posSec + 0.03) { idx = mid; lo = mid + 1; } else hi = mid - 1;
        }
        int shown = idx <= 0 && !Player.Playing ? _wordStart.Length : idx + 1;
        if (shown == _shownWords) return;
        _shownWords = shown;
        if (_text.TextFormatted is not ISpannable sp) return;
        sp.RemoveSpan(_hide);
        if (shown < _wordStart.Length) sp.SetSpan(_hide, _wordStart[shown], sp.Length(), SpanTypes.ExclusiveExclusive);
        if (Player.Playing && idx >= 0 && _text.Layout is { } layout && _scroll is not null)
        {
            // строка с последним напечатанным словом держится в нижней трети поля
            int line = layout.GetLineForOffset(_wordStart[idx]);
            int y = layout.GetLineBottom(line) + _text.Top - _scroll.Height * 2 / 3;
            if (Math.Abs(y - _scroll.ScrollY) > Dp(24)) _scroll.SmoothScrollTo(0, Math.Max(0, y));
        }
    }

    /// <summary>
    /// Пока отрезок играет (и пока открывается следующий при «Играть подряд»), экран сам не гаснет.
    /// Кнопка питания гасит его как обычно, звук при этом продолжается; на паузе экран снова гаснет сам.
    /// </summary>
    private void KeepScreen()
    {
        if (Player.Playing || Player.Starting) Window!.AddFlags(WindowManagerFlags.KeepScreenOn);
        else Window!.ClearFlags(WindowManagerFlags.KeepScreenOn);
    }

    private void OnPlayerChanged()
    {
        KeepScreen();
        if (_playerScreen && Player.Current is null) { _playerScreen = false; Render(); return; }
        if (_playerScreen && Player.Current?.Key != _textKey && _textKey is not null) { Render(); return; } // включился следующий отрезок
        if (_playerScreen) Sync(); else Render();
    }

    /// <summary>Приводит экран плеера в соответствие с проигрывателем.</summary>
    private void Sync()
    {
        if (!_playerScreen || _text is null || Player.Current is not { } t) return;
        if (_textKey != t.Key) LoadText(t);
        if (_playBtn is not null) _playBtn.Text = Player.Playing ? "❚❚" : "▶";
        else if (_playIcon is not null && _iconPlaying != Player.Playing)
        {
            _iconPlaying = Player.Playing;
            _playIcon.SetImageDrawable(new PlayerIcon(Player.Playing ? "pause" : "play", new Color(_look == "minimal" ? _p.Accent : _p.AccentText)));
            _playIcon.ContentDescription = Player.Playing ? "Пауза" : "Воспроизвести";
        }
        _speedBtn!.Text = "×" + Player.Speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        int pos = Player.PositionMs, dur = Player.DurationMs;
        if (dur <= 0) dur = (int)(t.Item.DurationSec * 1000);
        if (!_seeking && dur > 0) _seek!.Progress = (int)((long)pos * 1000 / dur);
        if (_timeLeft is null) _time!.Text = $"{Clock(pos / 1000.0)} / {Clock(dur / 1000.0)}";
        else { _timeLeft.Text = Clock(pos / 1000.0); _time!.Text = Clock(dur / 1000.0); }
        _link!.Text = Player.Error ?? (t.Item.YoutubeUrl is null ? "Ссылки на YouTube нет: отрезок сделан из локального файла." : CurrentLink(false));
        _link.SetTextColor(new Color(Player.Error is null ? _p.TextDim : _p.Accent));
        ShowWords(pos / 1000.0);
    }

    private void StartTick()
    {
        StopTick();
        _tick = new Java.Lang.Runnable(() =>
        {
            if (_playerScreen && Player.Playing) Sync();
            if (_tick is not null) _ui.PostDelayed(_tick, 80);
        });
        _ui.Post(_tick);
        if (_playerScreen) Sync();
    }

    private void StopTick()
    {
        if (_tick is not null) _ui.RemoveCallbacks(_tick);
        _tick = null;
    }

    private static string Clock(double sec)
    {
        long t = (long)Math.Max(0, Math.Floor(sec));
        return t >= 3600 ? $"{t / 3600}:{t / 60 % 60:00}:{t % 60:00}" : $"{t / 60:00}:{t % 60:00}";
    }
}
