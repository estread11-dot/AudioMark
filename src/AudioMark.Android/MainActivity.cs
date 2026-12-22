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
    private const int PickFolder = 1;
    private static readonly float[] Speeds = [0.75f, 1f, 1.25f, 1.5f, 1.75f, 2f];

    private Palette _p = Palette.All[0];
    private List<MobileTrack> _all = new();
    private List<MobileTrack> _shown = new();
    private string _query = "";
    private bool _playerScreen;
    private bool _scanning, _scanAgain;
    private static bool _restored; // последний отрезок восстанавливается один раз за запуск
    private long _lastAutoSync = -60_000;
    private string _status = "";
    private readonly Handler _ui = new(Looper.MainLooper!);
    private Java.Lang.Runnable? _tick;

    // экран плеера
    private TextView? _text, _time, _playBtn, _speedBtn, _note, _link;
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
        Player.SetSpeed(Prefs.Speed(this));
        Player.AutoNext = Prefs.AutoNext(this);
        Player.Changed += OnPlayerChanged;
        if (Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu && CheckSelfPermission(Android.Manifest.Permission.PostNotifications) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.PostNotifications], 2);
        _all = Player.Queue;
        _playerScreen = Player.Current is not null && savedInstanceState?.GetBoolean("player") == true;
        Render();
        Rescan();
    }

    protected override void OnSaveInstanceState(Bundle outState)
    {
        base.OnSaveInstanceState(outState);
        outState.PutBoolean("player", _playerScreen);
    }

    protected override void OnDestroy()
    {
        Player.Changed -= OnPlayerChanged;
        StopTick();
        base.OnDestroy();
    }

    protected override void OnResume()
    {
        base.OnResume();
        StartTick();
        // при возвращении в приложение — тихо забрать новое с компьютера (не чаще раза в минуту)
        if (Prefs.CloudAuto(this) && Cloud.IsValidCode(Prefs.CloudCode(this)) && System.Environment.TickCount64 - _lastAutoSync > 60_000)
        {
            _lastAutoSync = System.Environment.TickCount64;
            _ = SyncCloud(quiet: true);
        }
    }

    private async Task SyncCloud(bool quiet)
    {
        var result = await PhoneCloud.SyncAsync(this);
        if (result is { } r && r.Downloaded + r.Removed > 0)
        {
            Toast.MakeText(this, PhoneCloud.Status, ToastLength.Long)!.Show();
            Rescan();
        }
        else if (!quiet && result is not null) Rescan();
    }

    private void ShowCloud()
    {
        var box = new LinearLayout(this) { Orientation = Orientation.Vertical };
        box.SetPadding(Dp(22), Dp(6), Dp(22), 0);
        TextView Note(string text, float size = 13.5f)
        {
            var t = new TextView(this) { Text = text };
            t.SetTextSize(ComplexUnitType.Sp, size);
            box.AddView(t, Lp(Match, Wrap, 0, 0, Dp(8), 0, 0));
            return t;
        }
        Note("Отрезки с компьютера по домашней сети Wi‑Fi. На компьютере откройте плеер AudioMark → «Облако», включите раздачу и введите сюда код.");
        var code = new EditText(this) { Hint = "Код: XXXX-XXXX-XXXX", Text = Prefs.CloudCode(this), InputType = InputTypes.ClassText | InputTypes.TextFlagCapCharacters | InputTypes.TextFlagNoSuggestions };
        code.SetSingleLine(true);
        box.AddView(code, Lp(Match, Wrap));
        var address = new EditText(this) { Hint = "Адрес компьютера (найдётся сам)", Text = Prefs.CloudAddress(this), InputType = InputTypes.ClassText | InputTypes.TextVariationUri };
        address.SetSingleLine(true);
        box.AddView(address, Lp(Match, Wrap));
        var auto = new CheckBox(this) { Text = "Проверять новое при открытии приложения", Checked = Prefs.CloudAuto(this) };
        box.AddView(auto, Lp(Match, Wrap));
        var status = Note(PhoneCloud.Status, 14);

        var dialog = new AlertDialog.Builder(this).SetTitle("Облако AudioMark")!.SetView(box)!
            .SetPositiveButton("Синхронизировать", (_, _) => { })!.SetNegativeButton("Закрыть", (_, _) => { })!.Create()!;
        void Save()
        {
            Prefs.SetCloudCode(this, code.Text?.Trim().ToUpperInvariant() ?? "");
            Prefs.SetCloudAddress(this, address.Text?.Trim() ?? "");
            Prefs.SetCloudAuto(this, auto.Checked);
        }
        void Update()
        {
            status.Text = PhoneCloud.Status;
            if (dialog.GetButton((int)DialogButtonType.Positive) is { } b) b.Enabled = !PhoneCloud.Busy;
        }
        PhoneCloud.Changed += Update;
        dialog.DismissEvent += (_, _) => { PhoneCloud.Changed -= Update; Save(); };
        dialog.Show();
        // кнопка не закрывает окно: ход синхронизации виден здесь же
        dialog.GetButton((int)DialogButtonType.Positive)!.Click += (_, _) =>
        {
            Save();
            if (!Cloud.IsValidCode(Prefs.CloudCode(this))) { status.Text = "Введите код из 12 знаков — он показан на компьютере в окне «Облако»."; return; }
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
        if (_playerScreen) { _playerScreen = false; Render(); return; }
        base.OnBackPressed();
    }
#pragma warning restore CA1422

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
                if (!_playerScreen) Render();
                if (_scanAgain) { _scanAgain = false; Rescan(); }
            });
        });
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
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
        new AlertDialog.Builder(this).SetTitle("Настройки")!.SetView(box)!
            .SetNeutralButton("Оформление…", (_, _) => ChooseTheme())!
            .SetPositiveButton("Готово", (_, _) => { })!.Show();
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

    private TextView Btn(string text, Action click, bool accent = false, float size = 15)
    {
        var b = Label(text, size, accent ? _p.AccentText : _p.Text, accent);
        b.Gravity = GravityFlags.Center;
        b.SetPadding(Dp(14), Dp(10), Dp(14), Dp(10));
        b.Background = Box(accent ? _p.Accent : _p.PanelAlt, accent ? 0 : _p.Border, 10);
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
        _text = null; _seek = null; _textKey = null; _shownWords = -1;
        if (_playerScreen && Player.Current is not null) BuildPlayer(root); else { _playerScreen = false; BuildList(root); }
        SetContentView(root);
        root.RequestApplyInsets();
        if (_playerScreen) Sync();
    }

    /// <summary>Содержимое не заходит под строку состояния и панель навигации.</summary>
    private sealed class InsetLayout(Context ctx) : LinearLayout(ctx)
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
        head.AddView(Label(_all.Count > 0 ? _all.Count.ToString() : "", 14, _p.TextDim));
        root.AddView(head);

        var search = new EditText(this) { Hint = "Поиск по названию и тексту", Text = _query };
        search.SetSingleLine(true);
        search.SetTextSize(ComplexUnitType.Sp, 16);
        search.SetTextColor(new Color(_p.Text));
        search.SetHintTextColor(new Color(_p.TextDim));
        search.Background = Box(_p.InputBg, _p.Border, 10);
        search.SetPadding(Dp(14), Dp(11), Dp(14), Dp(11));
        root.AddView(search, Lp(Match, Wrap, 0, pad, Dp(6), pad, Dp(8)));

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
            _shown = _all.Where(t => TrackLibrary.Matches(t.Item, _query)).ToList();
            list.Adapter = new TrackAdapter(this, _shown);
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
            var t = _shown[e.Position];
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
            mini.Background = Box(_p.Panel, _p.Border);
            var name = Label(cur.Item.Title, 15, _p.Text, true);
            name.SetSingleLine(true);
            name.Ellipsize = TextUtils.TruncateAt.End;
            mini.AddView(name, Lp(0, Wrap, 1));
            mini.AddView(Btn(Player.Playing ? "❚❚" : "▶", () => Player.Toggle(this), true), Lp(Dp(54), Wrap));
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

    private sealed class TrackAdapter(MainActivity a, List<MobileTrack> items) : BaseAdapter
    {
        public override int Count => items.Count;
        public override Java.Lang.Object? GetItem(int position) => null;
        public override long GetItemId(int position) => position;

        public override View GetView(int position, View? convertView, ViewGroup? parent)
        {
            var t = items[position];
            bool current = Player.Current?.Key == t.Key;
            var card = new LinearLayout(a) { Orientation = Orientation.Vertical };
            card.SetPadding(a.Dp(14), a.Dp(11), a.Dp(14), a.Dp(11));
            card.Background = a.Box(current ? a._p.PanelAlt : a._p.Bg, current ? a._p.Accent : 0);
            card.AddView(a.Label(t.Item.Title, 16.5f, a._p.Text, true));
            if (t.Item.Lecture.Length > 0)
            {
                var l = a.Label(t.Item.Lecture, 13, a._p.TextDim);
                l.SetSingleLine(true);
                l.Ellipsize = TextUtils.TruncateAt.End;
                card.AddView(l);
            }
            string meta = string.Join("  ·  ", new[] { t.Item.Range, Clock(t.Item.DurationSec) }.Where(s => s.Length > 0));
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
        var top = new LinearLayout(this) { Orientation = Orientation.Horizontal };
        top.SetGravity(GravityFlags.CenterVertical);
        top.SetPadding(Dp(8), Dp(8), pad, 0);
        top.AddView(Btn("‹ Отрезки", () => { _playerScreen = false; Render(); }, false, 14));
        root.AddView(top);

        var title = Label(t.Item.Title, 21, _p.Text, true);
        title.SetPadding(pad, Dp(8), pad, 0);
        root.AddView(title);
        string sub = string.Join("  ·  ", new[] { t.Item.Lecture, t.Item.Range.Length > 0 ? "в оригинале " + t.Item.Range : "" }.Where(s => s.Length > 0));
        if (sub.Length > 0)
        {
            var s = Label(sub, 13, _p.TextDim);
            s.SetPadding(pad, Dp(2), pad, 0);
            root.AddView(s);
        }

        // карточка управления
        var card = new LinearLayout(this) { Orientation = Orientation.Vertical };
        card.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
        card.Background = Box(_p.Panel, _p.Border);
        _seek = new SeekBar(this) { Max = 1000 };
        _seek.ProgressTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Accent));
        _seek.ThumbTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Accent));
        _seek.ProgressBackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Border));
        _seek.StartTrackingTouch += (_, _) => _seeking = true;
        _seek.StopTrackingTouch += (_, e) => { _seeking = false; Player.Seek((int)((long)Player.DurationMs * e.SeekBar!.Progress / 1000)); Sync(); };
        card.AddView(_seek, Lp(Match, Wrap));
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
        _speedBtn = Btn("×1", () =>
        {
            int i = Array.FindIndex(Speeds, s => Math.Abs(s - Player.Speed) < 0.01f);
            float next = Speeds[(i + 1 + Speeds.Length) % Speeds.Length];
            Player.SetSpeed(next);
            Prefs.SetSpeed(this, next);
        }, false, 15);
        row.AddView(_speedBtn, Lp(0, Wrap, 1.1f));
        card.AddView(row);
        var auto = new CheckBox(this) { Text = "Играть подряд", Checked = Player.AutoNext };
        auto.SetTextColor(new Color(_p.Text));
        auto.SetTextSize(ComplexUnitType.Sp, 14);
        auto.ButtonTintList = Android.Content.Res.ColorStateList.ValueOf(new Color(_p.Accent));
        auto.CheckedChange += (_, e) => { Player.AutoNext = e.IsChecked; Prefs.SetAutoNext(this, e.IsChecked); };
        card.AddView(auto, Lp(Wrap, Wrap, 0, 0, Dp(4), 0, 0));
        root.AddView(card, Lp(Match, Wrap, 0, pad, Dp(10), pad, 0));

        // текст
        _scroll = new ScrollView(this);
        _scroll.Background = Box(_p.InputBg, _p.Border);
        var inner = new LinearLayout(this) { Orientation = Orientation.Vertical };
        inner.SetPadding(Dp(14), Dp(12), Dp(14), Dp(14));
        _text = Label("", 18, _p.Text);
        _text.SetLineSpacing(0, 1.45f);
        _text.SetTextIsSelectable(false);
        inner.AddView(_text);
        _scroll.AddView(inner);
        root.AddView(_scroll, Lp(Match, 0, 1, pad, Dp(10), pad, 0));
        // пояснение стоит под полем текста: внутри поля место заранее занято ещё не напечатанными словами
        _note = Label("", 12, _p.TextDim);
        _note.SetPadding(pad + Dp(2), Dp(4), pad, 0);
        _note.Visibility = ViewStates.Gone;
        root.AddView(_note);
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
        linkCard.Background = Box(_p.Panel, _p.Border);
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
        root.AddView(linkCard, Lp(Match, Wrap, 0, pad, Dp(10), pad, Dp(12)));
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

    private void OnPlayerChanged()
    {
        if (_playerScreen && Player.Current is null) { _playerScreen = false; Render(); return; }
        if (_playerScreen && Player.Current?.Key != _textKey && _textKey is not null) { Render(); return; } // включился следующий отрезок
        if (_playerScreen) Sync(); else Render();
    }

    /// <summary>Приводит экран плеера в соответствие с проигрывателем.</summary>
    private void Sync()
    {
        if (!_playerScreen || _text is null || Player.Current is not { } t) return;
        if (_textKey != t.Key) LoadText(t);
        _playBtn!.Text = Player.Playing ? "❚❚" : "▶";
        _speedBtn!.Text = "×" + Player.Speed.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        int pos = Player.PositionMs, dur = Player.DurationMs;
        if (dur <= 0) dur = (int)(t.Item.DurationSec * 1000);
        if (!_seeking && dur > 0) _seek!.Progress = (int)((long)pos * 1000 / dur);
        _time!.Text = $"{Clock(pos / 1000.0)} / {Clock(dur / 1000.0)}";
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
