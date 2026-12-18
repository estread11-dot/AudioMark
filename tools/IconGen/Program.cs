// Генератор многоразмерного ICO из той же геометрии, что и assets/icon/AudioMark.svg.
// Запуск: dotnet run --project tools/IconGen -- <папка assets/icon>
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        string dir = args.Length > 0 ? args[0] : ".";
        Directory.CreateDirectory(dir);
        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        var pngs = sizes.Select(s => (s, Render(s))).ToList();
        File.WriteAllBytes(Path.Combine(dir, "AudioMark-256.png"), pngs[^1].Item2);
        using var fs = File.Create(Path.Combine(dir, "AudioMark.ico"));
        using var bw = new BinaryWriter(fs);
        bw.Write((short)0); bw.Write((short)1); bw.Write((short)pngs.Count);
        int offset = 6 + 16 * pngs.Count;
        foreach (var (s, data) in pngs)
        {
            bw.Write((byte)(s == 256 ? 0 : s)); bw.Write((byte)(s == 256 ? 0 : s));
            bw.Write((byte)0); bw.Write((byte)0);
            bw.Write((short)1); bw.Write((short)32);
            bw.Write(data.Length); bw.Write(offset);
            offset += data.Length;
        }
        foreach (var (_, data) in pngs) bw.Write(data);
        Console.WriteLine($"ICO: {string.Join(", ", sizes)} px");
        return 0;
    }

    private static byte[] Render(int size)
    {
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            double k = size / 256.0;
            dc.PushTransform(new ScaleTransform(k, k));
            var tile = new LinearGradientBrush(Color.FromRgb(0x4A, 0x33, 0x27), Color.FromRgb(0x26, 0x19, 0x12), 90);
            var copper = new LinearGradientBrush(Color.FromRgb(0xF6, 0xB0, 0x6A), Color.FromRgb(0xC8, 0x61, 0x2C), 90);
            var cream = new SolidColorBrush(Color.FromRgb(0xF4, 0xE6, 0xD0));
            var cream2 = new SolidColorBrush(Color.FromArgb(0xD1, 0xF4, 0xE6, 0xD0));
            dc.DrawRoundedRectangle(tile, null, new Rect(8, 8, 240, 240), 52, 52);
            if (size >= 32)
                dc.DrawRoundedRectangle(null, new Pen(new SolidColorBrush(Color.FromRgb(0x6B, 0x4A, 0x38)), 3), new Rect(9.5, 9.5, 237, 237), 50.5, 50.5);

            if (size >= 40)
            {
                double[] h = [28, 56, 88, 120, 72, 104, 60, 84, 36];
                double[] y = [86, 72, 56, 40, 64, 48, 70, 58, 82];
                for (int i = 0; i < 9; i++)
                    dc.DrawRoundedRectangle(copper, null, new Rect(37 + i * 21, y[i], 14, h[i]), 7, 7);
                dc.DrawRoundedRectangle(cream, null, new Rect(44, 178, 168, 16), 8, 8);
                dc.DrawRoundedRectangle(cream2, null, new Rect(44, 206, 116, 16), 8, 8);
            }
            else
            {
                // упрощённый вариант для мелких размеров: 5 толстых столбцов и две строки
                double[] h = [44, 92, 124, 76, 48];
                for (int i = 0; i < 5; i++)
                    dc.DrawRoundedRectangle(copper, null, new Rect(36 + i * 39, 98 - h[i] / 2, 28, h[i]), 10, 10);
                dc.DrawRoundedRectangle(cream, null, new Rect(36, 174, 184, 24), 8, 8);
                dc.DrawRoundedRectangle(cream2, null, new Rect(36, 208, 124, 24), 8, 8);
            }
        }
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }
}
