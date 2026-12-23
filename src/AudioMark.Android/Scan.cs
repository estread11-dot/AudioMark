using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.Hardware.Camera2;
using Android.Hardware.Camera2.Params;
using Android.Media;
using Android.OS;
using Android.Util;
using Android.Views;
using Android.Widget;
using AudioMark.Core;
using ZXing;
using ZXing.Common;

namespace AudioMark.Mobile;

/// <summary>
/// Камера, читающая QR-код с экрана компьютера. Кадры разбираются здесь же и никуда не сохраняются.
/// Текст кода возвращается в <see cref="ResultText"/>.
/// </summary>
[Activity(Label = "Сканировать QR-код", ScreenOrientation = ScreenOrientation.Portrait,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.KeyboardHidden | ConfigChanges.UiMode,
    Theme = "@android:style/Theme.DeviceDefault.NoActionBar")]
public sealed class ScanActivity : Activity, ISurfaceHolderCallback, ImageReader.IOnImageAvailableListener
{
    public const string ResultText = "qr";
    private const int CameraRequest = 1;

    private readonly ZXing.QrCode.QRCodeReader _qr = new();
    private SurfaceView? _preview;
    private TextView? _hint;
    private CameraDevice? _camera;
    private CameraCaptureSession? _session;
    private ImageReader? _reader;
    private HandlerThread? _thread;
    private Handler? _handler;
    private string? _cameraId;
    private Android.Util.Size _size = new(640, 480);
    private bool _surfaceReady, _opening, _done;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _cameraId = ChooseCamera();

        var root = new FrameLayout(this);
        root.SetBackgroundColor(Color.Black);

        // картинка камеры повёрнута на 90°, поэтому в вертикальном положении стороны меняются местами
        var metrics = Resources!.DisplayMetrics!;
        bool portrait = Resources.Configuration!.Orientation != Android.Content.Res.Orientation.Landscape;
        float ratio = (float)_size.Width / _size.Height;
        int width = metrics.WidthPixels, height = (int)(portrait ? width * ratio : width / ratio);
        if (height > metrics.HeightPixels) { height = metrics.HeightPixels; width = (int)(portrait ? height / ratio : height * ratio); }
        _preview = new SurfaceView(this);
        _preview.Holder!.SetFixedSize(_size.Width, _size.Height);
        _preview.Holder.AddCallback(this);
        root.AddView(_preview, new FrameLayout.LayoutParams(width, height, GravityFlags.Center));

        var overlay = new MainActivity.InsetLayout(this) { Orientation = Android.Widget.Orientation.Vertical };
        _hint = new TextView(this) { Text = "Наведите камеру на QR-код AudioMark на экране компьютера.", Gravity = GravityFlags.Center };
        _hint.SetTextSize(ComplexUnitType.Sp, 17);
        _hint.SetTextColor(Color.White);
        _hint.SetBackgroundColor(new Color(0, 0, 0, 170));
        _hint.SetPadding(Dp(20), Dp(14), Dp(20), Dp(14));
        overlay.AddView(_hint, new LinearLayout.LayoutParams(ViewGroup.LayoutParams.MatchParent, ViewGroup.LayoutParams.WrapContent));
        overlay.AddView(new Android.Views.View(this), new LinearLayout.LayoutParams(1, 0, 1));
        var cancel = new Button(this) { Text = "Отмена" };
        cancel.Click += (_, _) => Finish();
        var bottom = new LinearLayout.LayoutParams(ViewGroup.LayoutParams.WrapContent, ViewGroup.LayoutParams.WrapContent) { Gravity = GravityFlags.CenterHorizontal };
        bottom.SetMargins(0, 0, 0, Dp(20));
        overlay.AddView(cancel, bottom);
        root.AddView(overlay);
        SetContentView(root);
        overlay.RequestApplyInsets();

        if (_cameraId is null) Say("На этом устройстве не нашлась камера. Введите код вручную.");
        else if (CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted)
            RequestPermissions([Android.Manifest.Permission.Camera], CameraRequest);
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != CameraRequest) return;
        if (grantResults is [Permission.Granted]) Open();
        else Say("Без доступа к камере сканировать нельзя. Разрешите камеру в настройках Android или введите код вручную.");
    }

    protected override void OnResume()
    {
        base.OnResume();
        _thread = new HandlerThread("qr");
        _thread.Start();
        _handler = new Handler(_thread.Looper!);
        Open();
    }

    protected override void OnPause()
    {
        Close();
        _thread?.QuitSafely();
        _thread = null;
        _handler = null;
        base.OnPause();
    }

    public void SurfaceCreated(ISurfaceHolder holder) { }
    public void SurfaceChanged(ISurfaceHolder holder, Android.Graphics.Format format, int width, int height)
    {
        // камеру открываем, когда поверхность приняла размер кадра
        _surfaceReady = width == _size.Width && height == _size.Height;
        if (_surfaceReady) Open();
    }
    public void SurfaceDestroyed(ISurfaceHolder holder) { _surfaceReady = false; Close(); }

    private int Dp(float v) => (int)TypedValue.ApplyDimension(ComplexUnitType.Dip, v, Resources!.DisplayMetrics);

    private void Say(string text) => RunOnUiThread(() => { if (_hint is not null) _hint.Text = text; });

    /// <summary>Задняя камера (на планшете без неё — любая) и размер кадра около 1280×960.</summary>
    private string? ChooseCamera()
    {
        try
        {
            var manager = (CameraManager)GetSystemService(CameraService)!;
            var ids = manager.GetCameraIdList();
            var id = ids.FirstOrDefault(i => ((Java.Lang.Integer?)manager.GetCameraCharacteristics(i).Get(CameraCharacteristics.LensFacing!))?.IntValue() == (int)LensFacing.Back)
                     ?? ids.FirstOrDefault();
            if (id is null) return null;
            var map = (StreamConfigurationMap)manager.GetCameraCharacteristics(id).Get(CameraCharacteristics.ScalerStreamConfigurationMap!)!;
            var sizes = map.GetOutputSizes((int)ImageFormatType.Yuv420888) ?? [];
            _size = sizes.Where(s => s.Width <= 1600 && s.Width * 3 == s.Height * 4).OrderByDescending(s => s.Width).FirstOrDefault()
                    ?? sizes.OrderBy(s => Math.Abs(s.Width - 1280)).FirstOrDefault() ?? _size;
            return id;
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.RuntimeException) { return null; }
    }

    private void Open()
    {
        if (_camera is not null || _opening || _done || !_surfaceReady || _cameraId is null || _handler is null) return;
        if (CheckSelfPermission(Android.Manifest.Permission.Camera) != Permission.Granted) return;
        try
        {
            _opening = true;
            ((CameraManager)GetSystemService(CameraService)!).OpenCamera(_cameraId, new DeviceState(this), _handler);
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.RuntimeException)
        {
            _opening = false;
            Say("Камера занята или недоступна. Закройте другие приложения с камерой и попробуйте снова.");
        }
    }

    private void Start(CameraDevice camera)
    {
        _opening = false;
        if (_handler is null || !_surfaceReady || _preview?.Holder?.Surface is not { } surface) { camera.Close(); return; }
        _camera = camera;
        _reader = ImageReader.NewInstance(_size.Width, _size.Height, ImageFormatType.Yuv420888, 2);
        _reader.SetOnImageAvailableListener(this, _handler);
        try
        {
#pragma warning disable CA1422 // прежний способ работает на всех версиях, начиная с Android 8
            camera.CreateCaptureSession([surface, _reader.Surface!], new SessionState(this, camera, surface), _handler);
#pragma warning restore CA1422
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.RuntimeException) { Say("Не удалось включить камеру."); }
    }

    private void Preview(CameraDevice camera, CameraCaptureSession session, Surface surface)
    {
        if (_camera != camera || _reader?.Surface is not { } frames) return;
        _session = session;
        try
        {
            var request = camera.CreateCaptureRequest(CameraTemplate.Preview);
            request.AddTarget(surface);
            request.AddTarget(frames);
            request.Set(CaptureRequest.ControlAfMode!, Java.Lang.Integer.ValueOf((int)ControlAFMode.ContinuousPicture));
            session.SetRepeatingRequest(request.Build(), null, _handler);
        }
        catch (Exception ex) when (ex is CameraAccessException or Java.Lang.RuntimeException) { Say("Не удалось включить камеру."); }
    }

    private void Close()
    {
        _opening = false;
        _session?.Close();
        _camera?.Close();
        _reader?.Close();
        _session = null;
        _camera = null;
        _reader = null;
    }

    public void OnImageAvailable(ImageReader? reader)
    {
        Android.Media.Image? image = null;
        try
        {
            image = reader?.AcquireLatestImage();
            if (image is null || _done) return;
            // для QR-кода хватает яркости — это первая плоскость кадра
            var plane = image.GetPlanes()![0];
            var buffer = plane.Buffer!;
            int width = image.Width, height = image.Height, stride = plane.RowStride;
            var luminance = new byte[stride * height];
            buffer.Get(luminance, 0, Math.Min(buffer.Remaining(), luminance.Length));
            var source = new PlanarYUVLuminanceSource(luminance, stride, height, 0, 0, width, height, false);
            var found = _qr.decode(new BinaryBitmap(new HybridBinarizer(source)));
            _qr.reset();
            if (found?.Text is not { } text) return;
            if (!Cloud.TryParsePairing(text, out _, out _) && !TrackPassword.TryParseLink(text, out _))
            {
                Say("Это другой QR-код. Нужен тот, что показывает AudioMark на компьютере: в окне «Облако» или в окне пароля.");
                return;
            }
            _done = true;
            RunOnUiThread(() =>
            {
                SetResult(Android.App.Result.Ok, new Intent().PutExtra(ResultText, text));
                Finish();
            });
        }
        catch (Java.Lang.IllegalStateException) { /* камеру уже закрыли */ }
        finally { image?.Close(); }
    }

    private sealed class DeviceState(ScanActivity owner) : CameraDevice.StateCallback
    {
        public override void OnOpened(CameraDevice camera) => owner.Start(camera);
        public override void OnDisconnected(CameraDevice camera) { owner._opening = false; camera.Close(); }
        public override void OnError(CameraDevice camera, CameraError error)
        {
            owner._opening = false;
            camera.Close();
            owner.Say("Камера занята или недоступна.");
        }
    }

    private sealed class SessionState(ScanActivity owner, CameraDevice camera, Surface surface) : CameraCaptureSession.StateCallback
    {
        public override void OnConfigured(CameraCaptureSession session) => owner.Preview(camera, session, surface);
        public override void OnConfigureFailed(CameraCaptureSession session) => owner.Say("Не удалось включить камеру.");
    }
}
