using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Media.Session;
using Android.OS;
using Android.Widget;
using AudioMark.Core;

namespace AudioMark.Mobile;

/// <summary>
/// Проигрыватель, общий для экрана и фоновой службы. Живёт, пока жив процесс; служба удерживает процесс
/// и процессор, поэтому звук продолжается при выключенном экране.
/// </summary>
public static class Player
{
    public static List<MobileTrack> Queue { get; private set; } = new();
    public static int Index { get; private set; } = -1;
    public static MobileTrack? Current => Index >= 0 && Index < Queue.Count ? Queue[Index] : null;
    public static bool Prepared { get; private set; }
    public static bool Playing { get; private set; }
    /// <summary>Отрезок открывается и сразу заиграет (например, следующий при «Играть подряд»).</summary>
    public static bool Starting => _playWhenReady && (_opening || (_mp is not null && !Prepared));
    public static string? Error { get; private set; }
    public static float Speed { get; private set; } = 1f;
    public static bool AutoNext { get; set; }
    /// <summary>Состояние изменилось: другой отрезок, пуск, пауза, ошибка.</summary>
    public static event Action? Changed;

    private static MediaPlayer? _mp;
    private static Context? _app;
    private static bool _playWhenReady;
    private static int _generation;
    private static bool _opening, _resumePending;
    private static Handler? _ui;
    private static Java.Lang.Runnable? _saver;

    public static int PositionMs
    {
        get { try { return Prepared && _mp is not null ? _mp.CurrentPosition : 0; } catch (Java.Lang.IllegalStateException) { return 0; } }
    }

    public static int DurationMs
    {
        get { try { return Prepared && _mp is not null ? Math.Max(0, _mp.Duration) : 0; } catch (Java.Lang.IllegalStateException) { return 0; } }
    }

    /// <summary>Очередь воспроизведения. Закрытые паролем отрезки в неё не входят: играть их нельзя.</summary>
    public static void SetQueue(List<MobileTrack> tracks)
    {
        var cur = Current;
        Queue = tracks.Where(t => !t.Item.Locked).ToList();
        Index = cur is null ? -1 : Queue.FindIndex(t => t.Key == cur.Key);
    }

    /// <summary>Открывает отрезок из очереди. Защищённый файл расшифровывается во временную папку приложения.</summary>
    public static void Open(Context ctx, int index, bool play)
    {
        if (index < 0 || index >= Queue.Count) return;
        _app = ctx.ApplicationContext!;
        Release();
        Index = index;
        Error = null;
        _playWhenReady = play;
        _opening = true;
        int gen = ++_generation;
        var track = Queue[index];
        var app = _app;
        int resumeAt = Prefs.Resume(app) ? Prefs.Position(app, track.Key) : 0; // где остановились в прошлый раз
        Prefs.SetLastTrack(app, track.Key);
        Changed?.Invoke();
        Task.Run(() =>
        {
            try
            {
                string? file = null;
                if (track.Protected)
                {
                    var dir = new Java.IO.File(app.CacheDir, "audio");
                    dir.Mkdirs();
                    foreach (var old in dir.ListFiles() ?? []) old.Delete(); // расшифрованный звук прошлого отрезка не хранится
                    file = Path.Combine(dir.AbsolutePath, "track" + Path.GetExtension(track.Item.ZipEntry ?? ".m4a"));
                    using var s = app.ContentResolver!.OpenInputStream(track.Source)!;
                    TrackPackage.ExtractAudio(s, file);
                }
                new Handler(Looper.MainLooper!).Post(() =>
                {
                    if (gen != _generation) return;
                    try
                    {
                        var mp = new MediaPlayer();
                        mp.SetAudioAttributes(new AudioAttributes.Builder()!.SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Speech)!.Build()!);
                        mp.SetWakeMode(app, WakeLockFlags.Partial);
                        if (file is not null) mp.SetDataSource(file); else mp.SetDataSource(app, track.Source);
                        mp.Prepared += (_, _) =>
                        {
                            if (gen != _generation) return;
                            Prepared = true;
                            // почти дослушанный отрезок начинается сначала
                            if (resumeAt > 1000 && resumeAt < mp.Duration - 3000)
                            {
                                _resumePending = true;
                                mp.SeekTo(resumeAt);
                                var at = TimeSpan.FromMilliseconds(resumeAt);
                                Toast.MakeText(app, "Продолжаю с " + at.ToString(at.TotalHours >= 1 ? @"h\:mm\:ss" : @"mm\:ss"), ToastLength.Short)!.Show();
                            }
                            if (_playWhenReady) Play(app); else Changed?.Invoke();
                        };
                        mp.SeekComplete += (_, _) =>
                        {
                            if (gen != _generation) return;
                            _resumePending = false;
                            SavePosition();
                            Changed?.Invoke();
                        };
                        mp.Completion += (_, _) =>
                        {
                            if (gen != _generation) return;
                            Playing = false;
                            if (AutoNext && Index + 1 < Queue.Count) Open(app, Index + 1, true);
                            else { try { mp.SeekTo(0); } catch (Java.Lang.IllegalStateException) { } Changed?.Invoke(); }
                        };
                        mp.Error += (_, e) =>
                        {
                            if (gen != _generation) return;
                            Fail("Не удалось воспроизвести звук (код " + e.What + ").");
                            e.Handled = true;
                        };
                        _mp = mp;
                        _opening = false;
                        mp.PrepareAsync();
                    }
                    catch (Exception ex) { Fail("Не удалось открыть звук: " + ex.Message); }
                });
            }
            catch (Exception ex)
            {
                new Handler(Looper.MainLooper!).Post(() => { if (gen == _generation) Fail("Не удалось открыть отрезок: " + ex.Message); });
            }
        });
    }

    private static void Fail(string message)
    {
        Release();
        Error = message;
        Changed?.Invoke();
    }

    public static void Play(Context ctx)
    {
        if (Current is null) return;
        if (!Prepared || _mp is null)
        {
            _playWhenReady = true;
            if (_mp is null && !_opening) Open(ctx, Index, true); // проигрыватель был закрыт — открываем заново
            return;
        }
        try
        {
            _mp.Start();
            // скорость задаётся после пуска: у остановленного проигрывателя её установка сама запускает звук
            _mp.PlaybackParams = new PlaybackParams().SetSpeed(Speed)!;
            Playing = true;
        }
        catch (Java.Lang.IllegalStateException) { Playing = false; }
        PlaybackService.Ensure(ctx);
        StartSaving();
        Changed?.Invoke();
    }

    /// <summary>Запоминает место в открытом отрезке; в самом начале и в самом конце — «слушать сначала».</summary>
    private static void SavePosition()
    {
        if (_app is null || _resumePending || !Prepared || Current is not { } t) return;
        int pos = PositionMs, dur = DurationMs;
        if (dur > 0) Prefs.SetPosition(_app, t.Key, pos > 1000 && pos < dur - 3000 ? pos : 0);
    }

    /// <summary>Пока играет, место запоминается раз в несколько секунд — на случай, если телефон закроет приложение.</summary>
    private static void StartSaving()
    {
        _ui ??= new Handler(Looper.MainLooper!);
        _saver ??= new Java.Lang.Runnable(() =>
        {
            if (!Playing) return;
            SavePosition();
            _ui!.PostDelayed(_saver!, 5000);
        });
        _ui.RemoveCallbacks(_saver);
        _ui.PostDelayed(_saver, 5000);
    }

    public static void Pause()
    {
        _playWhenReady = false;
        try { if (_mp is not null && Prepared && _mp.IsPlaying) _mp.Pause(); } catch (Java.Lang.IllegalStateException) { }
        Playing = false;
        SavePosition();
        Changed?.Invoke();
    }

    public static void Toggle(Context ctx) { if (Playing) Pause(); else Play(ctx); }

    public static void Seek(int ms)
    {
        try { if (_mp is not null && Prepared) _mp.SeekTo(Math.Clamp(ms, 0, Math.Max(0, DurationMs - 50))); } catch (Java.Lang.IllegalStateException) { }
        Changed?.Invoke();
    }

    public static void Step(Context ctx, int delta)
    {
        int next = Index + delta;
        if (next >= 0 && next < Queue.Count) Open(ctx, next, Playing || _playWhenReady);
    }

    public static void SetSpeed(float speed)
    {
        Speed = speed;
        try { if (_mp is not null && Prepared && _mp.IsPlaying) _mp.PlaybackParams = new PlaybackParams().SetSpeed(speed)!; } catch (Java.Lang.IllegalStateException) { }
        Changed?.Invoke();
    }

    public static void Release()
    {
        SavePosition();
        _generation++;
        _opening = _resumePending = false;
        Prepared = false;
        Playing = false;
        var mp = _mp;
        _mp = null;
        if (mp is null) return;
        try { mp.Release(); } catch (Java.Lang.Exception) { /* уже освобождён */ }
    }

    /// <summary>Закрывает плеер совсем: место в отрезке запоминается, расшифрованный звук удаляется.</summary>
    public static void Close()
    {
        bool had = Current is not null;
        _playWhenReady = false;
        Release();
        Index = -1;
        if (_app is { } app)
            foreach (var f in new Java.IO.File(app.CacheDir, "audio").ListFiles() ?? []) f.Delete();
        if (had) Changed?.Invoke();
    }
}

/// <summary>
/// Фоновая служба воспроизведения: уведомление с кнопками, управление с экрана блокировки и гарнитуры.
/// Пока она запущена, Android не останавливает звук при выключенном экране.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeMediaPlayback)]
public sealed class PlaybackService : Service
{
    private const string Channel = "playback";
    private const int NoteId = 1;
    public const string ActionToggle = "audiomark.toggle", ActionNext = "audiomark.next", ActionPrev = "audiomark.prev", ActionStop = "audiomark.stop";

    private MediaSession? _session;
    private Noisy? _noisy;
    private AudioManager? _audio;
    private AudioFocusRequestClass? _focus;
    private bool _foreground;

    public static void Ensure(Context ctx)
    {
        try { ctx.StartForegroundService(new Intent(ctx, typeof(PlaybackService))); }
        catch (Java.Lang.IllegalStateException) { /* Android не разрешил запуск из фона: звук идёт и без него */ }
    }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnCreate()
    {
        base.OnCreate();
        var nm = (NotificationManager)GetSystemService(NotificationService)!;
        nm.CreateNotificationChannel(new NotificationChannel(Channel, "Воспроизведение", NotificationImportance.Low) { Description = "Управление воспроизведением отрезков" });
        _session = new MediaSession(this, "AudioMarkPlayer");
        _session.SetCallback(new SessionCallback(this));
        _session.Active = true;
        _noisy = new Noisy();
        RegisterReceiver(_noisy, new IntentFilter(AudioManager.ActionAudioBecomingNoisy));
        _audio = (AudioManager)GetSystemService(AudioService)!;
        _focus = new AudioFocusRequestClass.Builder(AudioFocus.Gain)
            .SetAudioAttributes(new AudioAttributes.Builder()!.SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Speech)!.Build()!)!
            .SetOnAudioFocusChangeListener(new FocusListener())!.Build();
        Player.Changed += Update;
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (intent?.Action == ActionStop) { CloseApp(); return StartCommandResult.NotSticky; }
        if (_session is not null) _session.Active = true;
        // служба, запущенная как фоновая, обязана сразу показать уведомление
        Show(true);
        switch (intent?.Action)
        {
            case ActionToggle: Player.Toggle(this); break;
            case ActionNext: Player.Step(this, 1); break;
            case ActionPrev: Player.Step(this, -1); break;
        }
        if (Player.Current is null) { Quit(); return StartCommandResult.NotSticky; }
        return StartCommandResult.NotSticky;
    }

    /// <summary>
    /// Закрывает плеер и убирает его карточку из шторки. На паузе уведомление уже отвязано от службы,
    /// и StopForeground его не трогает — поэтому оно снимается отдельно, иначе висело бы и без приложения.
    /// </summary>
    private void Quit()
    {
        Player.Close();
        if (_session is not null) _session.Active = false;
        StopForeground(StopForegroundFlags.Remove);
        _foreground = false;
        RemoveCard();
        StopSelf();
    }

    private void RemoveCard() => ((NotificationManager)GetSystemService(NotificationService)!).Cancel(NoteId);

    /// <summary>«Закрыть» на карточке или смахнутое уведомление. Приложение, которого нет на экране, уходит и из списка недавних.</summary>
    internal void CloseApp()
    {
        Quit();
        if (MainActivity.Visible) return;
        foreach (var task in ((ActivityManager)GetSystemService(ActivityService)!).AppTasks ?? []) task.FinishAndRemoveTask();
    }

    private void Update()
    {
        if (Player.Current is null) { Quit(); return; }
        if (Player.Playing && _focus is not null) _audio?.RequestAudioFocus(_focus);
        Show();
    }

    private PendingIntent Action(string action, int code) =>
        PendingIntent.GetService(this, code, new Intent(this, typeof(PlaybackService)).SetAction(action), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent)!;

    private void Show(bool started = false)
    {
        var t = Player.Current;
        string title = t?.Item.Title ?? "AudioMark Плеер", sub = t?.Item.Lecture ?? "";
        if (_session is not null)
        {
            _session.SetMetadata(new MediaMetadata.Builder()
                .PutString(MediaMetadata.MetadataKeyTitle, title)!
                .PutString(MediaMetadata.MetadataKeyArtist, sub)!
                .PutLong(MediaMetadata.MetadataKeyDuration, Player.DurationMs)!.Build());
            _session.SetPlaybackState(new PlaybackState.Builder()
                .SetActions(PlaybackState.ActionPlay | PlaybackState.ActionPause | PlaybackState.ActionPlayPause | PlaybackState.ActionSkipToNext | PlaybackState.ActionSkipToPrevious | PlaybackState.ActionSeekTo | PlaybackState.ActionStop)!
                // начиная с Android 13 кнопки карточки берутся отсюда, а не из уведомления
                .AddCustomAction(new PlaybackState.CustomAction.Builder(ActionStop, "Закрыть", Resource.Drawable.ic_close).Build())!
                .SetState(Player.Playing ? PlaybackStateCode.Playing : PlaybackStateCode.Paused, Player.PositionMs, Player.Playing ? Player.Speed : 0f)!.Build());
        }
        var open = PendingIntent.GetActivity(this, 0, new Intent(this, typeof(MainActivity)).AddFlags(ActivityFlags.SingleTop), PendingIntentFlags.Immutable | PendingIntentFlags.UpdateCurrent);
        var b = new Notification.Builder(this, Channel)
            .SetSmallIcon(Android.Resource.Drawable.IcMediaPlay)!
            .SetContentTitle(title)!
            .SetContentText(sub)!
            .SetContentIntent(open)!
            .SetVisibility(NotificationVisibility.Public)!
            .SetOngoing(Player.Playing)!
            .SetDeleteIntent(Action(ActionStop, 4))!
            .AddAction(new Notification.Action.Builder(Android.Graphics.Drawables.Icon.CreateWithResource(this, Android.Resource.Drawable.IcMediaPrevious), "Предыдущий", Action(ActionPrev, 1)).Build())!
            .AddAction(new Notification.Action.Builder(Android.Graphics.Drawables.Icon.CreateWithResource(this, Player.Playing ? Android.Resource.Drawable.IcMediaPause : Android.Resource.Drawable.IcMediaPlay), Player.Playing ? "Пауза" : "Играть", Action(ActionToggle, 2)).Build())!
            .AddAction(new Notification.Action.Builder(Android.Graphics.Drawables.Icon.CreateWithResource(this, Android.Resource.Drawable.IcMediaNext), "Следующий", Action(ActionNext, 3)).Build())!
            .AddAction(new Notification.Action.Builder(Android.Graphics.Drawables.Icon.CreateWithResource(this, Resource.Drawable.ic_close), "Закрыть", Action(ActionStop, 5)).Build())!
            .SetStyle(new Notification.MediaStyle().SetMediaSession(_session?.SessionToken)!.SetShowActionsInCompactView(0, 1, 2))!;
        var note = b.Build()!;
        // Из фона Android 12+ не даёт поднимать службу заново — приложение падало, когда отрезок доигрывал
        // при погашенном экране. Поэтому: только пока идёт звук (или вот-вот пойдёт) и при самом запуске службы.
        bool active = Player.Playing || Player.Starting;
        if (!(started || active) || !Foreground(note))
            ((NotificationManager)GetSystemService(NotificationService)!).Notify(NoteId, note);
        // на паузе уведомление можно смахнуть: служба перестаёт быть «обязательной», но остаётся в памяти
        if (!active && _foreground) { StopForeground(StopForegroundFlags.Detach); _foreground = false; }
    }

    private bool Foreground(Notification note)
    {
        try
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q) StartForeground(NoteId, note, ForegroundService.TypeMediaPlayback);
            else StartForeground(NoteId, note);
            return _foreground = true;
        }
        catch (Java.Lang.IllegalStateException) { return false; }
    }

    public override void OnTaskRemoved(Intent? rootIntent)
    {
        // приложение смахнули из списка недавних: на паузе плеер закрывается, при воспроизведении продолжает играть
        if (!Player.Playing && !Player.Starting) Quit();
        base.OnTaskRemoved(rootIntent);
    }

    public override void OnDestroy()
    {
        Player.Changed -= Update;
        if (_noisy is not null) UnregisterReceiver(_noisy);
        if (_focus is not null) _audio?.AbandonAudioFocusRequest(_focus);
        _session?.Release();
        RemoveCard(); // без службы кнопки карточки не работают
        base.OnDestroy();
    }

    private sealed class SessionCallback(PlaybackService svc) : MediaSession.Callback
    {
        public override void OnPlay() => Player.Play(svc);
        public override void OnPause() => Player.Pause();
        public override void OnSkipToNext() => Player.Step(svc, 1);
        public override void OnSkipToPrevious() => Player.Step(svc, -1);
        public override void OnSeekTo(long pos) => Player.Seek((int)pos);
        public override void OnStop() => svc.CloseApp();
        public override void OnCustomAction(string action, Bundle? extras) { if (action == ActionStop) svc.CloseApp(); }
    }

    /// <summary>Наушники отключили — ставим паузу, чтобы звук не пошёл из динамика.</summary>
    private sealed class Noisy : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent) => Player.Pause();
    }

    /// <summary>Звонок или другое приложение забрало звук — пауза.</summary>
    private sealed class FocusListener : Java.Lang.Object, AudioManager.IOnAudioFocusChangeListener
    {
        public void OnAudioFocusChange(AudioFocus focusChange)
        {
            if (focusChange is AudioFocus.Loss or AudioFocus.LossTransient) Player.Pause();
        }
    }
}
