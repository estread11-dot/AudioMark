using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AudioMark.App;

/// <summary>QR-код для телефона: чёрное на белом при любой теме — так камера читает его надёжнее.</summary>
public static class Qr
{
    public static Image Image(string text, double size)
    {
        var hints = new Dictionary<ZXing.EncodeHintType, object>
        {
            [ZXing.EncodeHintType.ERROR_CORRECTION] = ZXing.QrCode.Internal.ErrorCorrectionLevel.M,
            [ZXing.EncodeHintType.MARGIN] = 3,
        };
        var matrix = new ZXing.QrCode.QRCodeWriter().encode(text, ZXing.BarcodeFormat.QR_CODE, 0, 0, hints);
        var pixels = new byte[matrix.Width * matrix.Height];
        for (int y = 0; y < matrix.Height; y++)
            for (int x = 0; x < matrix.Width; x++)
                pixels[y * matrix.Width + x] = matrix[x, y] ? (byte)0 : (byte)255;
        var image = new Image
        {
            Width = size, Height = size,
            Source = BitmapSource.Create(matrix.Width, matrix.Height, 96, 96, PixelFormats.Gray8, null, pixels, matrix.Width),
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        return image;
    }

    /// <summary>QR-код на белой подложке со скруглёнными углами.</summary>
    public static Border Card(string text, double size) =>
        new() { Child = Image(text, size), Background = Brushes.White, Padding = new Thickness(4), CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Top };
}
