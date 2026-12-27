using Android.Graphics;
using Android.Graphics.Drawables;
using Android.Views;

namespace AudioMark.Mobile;

/// <summary>Виды кнопок плеера — те же, что в плеере для Windows. Здесь общие части: дорожка и ручка.</summary>
public static class Looks
{
    public static readonly (string Key, string Title)[] All =
    [
        ("classic", "Классика"), ("round", "Круглые"), ("capsule", "Капсулы"), ("minimal", "Минимализм")
    ];

    /// <summary>Дорожка заданной толщины: фон и пройденная часть.</summary>
    public static Drawable Track(int thickness, float radius, Color back, Color done)
    {
        var rest = new GradientDrawable();
        rest.SetColor(back);
        rest.SetCornerRadius(radius);
        var passed = new GradientDrawable();
        passed.SetColor(done);
        passed.SetCornerRadius(radius);
        var layers = new LayerDrawable([rest, new ClipDrawable(passed, GravityFlags.Left, ClipDrawableOrientation.Horizontal)]);
        layers.SetId(0, Android.Resource.Id.Background);
        layers.SetId(1, Android.Resource.Id.Progress);
        for (int i = 0; i < 2; i++)
        {
            layers.SetLayerHeight(i, thickness);
            layers.SetLayerGravity(i, GravityFlags.CenterVertical);
        }
        return layers;
    }

    /// <summary>Ручка дорожки; <paramref name="gap"/> — просвет по бокам цветом подложки.</summary>
    public static Drawable Thumb(int width, int height, float radius, Color color, int gap = 0, Color under = default)
    {
        var bar = new GradientDrawable();
        bar.SetColor(color);
        bar.SetCornerRadius(radius);
        bar.SetSize(width, height);
        if (gap == 0) return bar;
        var halo = new GradientDrawable();
        halo.SetColor(under);
        halo.SetSize(width + 2 * gap, height);
        var layers = new LayerDrawable([halo, bar]);
        layers.SetLayerInset(1, gap, 0, gap, 0);
        return layers;
    }
}

/// <summary>Значки кнопок плеера, нарисованные кодом (сетка 24×24): на всех телефонах одинаковые.</summary>
public sealed class PlayerIcon : Drawable
{
    private readonly string _kind;
    private readonly Paint _paint = new(PaintFlags.AntiAlias);

    public PlayerIcon(string kind, Color color)
    {
        _kind = kind;
        _paint.Color = color;
        _paint.SetStyle(Paint.Style.FillAndStroke);
        _paint.StrokeWidth = 1.7f;
        _paint.StrokeJoin = Paint.Join.Round;
        _paint.StrokeCap = Paint.Cap.Round;
    }

    public override void Draw(Canvas canvas)
    {
        var b = Bounds;
        float scale = Math.Min(b.Width(), b.Height()) / 24f;
        using var path = new Android.Graphics.Path();
        _paint.SetStyle(_kind == "calendar" ? Paint.Style.Stroke : Paint.Style.FillAndStroke); // календарь — контур, остальное залито
        switch (_kind)
        {
            case "calendar":
                Bar(path, 4, 6, 20, 20);
                foreach (var (x1, y1, x2, y2) in new[] { (4f, 10.5f, 20f, 10.5f), (8f, 3.5f, 8f, 7.5f), (16f, 3.5f, 16f, 7.5f), (8f, 14f, 10f, 14f), (14f, 14f, 16f, 14f), (8f, 17f, 10f, 17f) })
                {
                    path.MoveTo(x1, y1);
                    path.LineTo(x2, y2);
                }
                break;
            case "play": Triangle(path, 8, 4.8f, 19.5f, 12, 8, 19.2f); break;
            case "pause": Bar(path, 6.5f, 5, 9.5f, 19); Bar(path, 14.5f, 5, 17.5f, 19); break;
            // все контуры обходятся по часовой стрелке, иначе при FillAndStroke один из них выходит пустым
            case "prev": Bar(path, 5, 5.5f, 6.8f, 18.5f); Triangle(path, 19, 5.5f, 19, 18.5f, 9.5f, 12); break;
            case "next": Triangle(path, 5, 5.5f, 14.5f, 12, 5, 18.5f); Bar(path, 17.2f, 5.5f, 19, 18.5f); break;
        }
        canvas.Save();
        canvas.Translate(b.ExactCenterX() - 12 * scale, b.ExactCenterY() - 12 * scale);
        canvas.Scale(scale, scale);
        canvas.DrawPath(path, _paint);
        canvas.Restore();
    }

    private static void Triangle(Android.Graphics.Path p, float x1, float y1, float x2, float y2, float x3, float y3)
    {
        p.MoveTo(x1, y1);
        p.LineTo(x2, y2);
        p.LineTo(x3, y3);
        p.Close();
    }

    private static void Bar(Android.Graphics.Path p, float left, float top, float right, float bottom) =>
        p.AddRect(left, top, right, bottom, Android.Graphics.Path.Direction.Cw!);

    public override int Opacity => (int)Format.Translucent;
    public override void SetAlpha(int alpha) => _paint.Alpha = alpha;
    public override void SetColorFilter(ColorFilter? colorFilter) => _paint.SetColorFilter(colorFilter);
}
