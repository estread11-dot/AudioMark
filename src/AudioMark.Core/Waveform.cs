namespace AudioMark.Core;

/// <summary>
/// Растеризация волны в пиксельный буфер BGRA. На крупных масштабах использует пирамиду пиков,
/// при сильном приближении читает сами отсчёты из отображённого в память кеша.
/// </summary>
public static class WaveformRasterizer
{
    /// <param name="px">Буфер w*h (BGRA premultiplied, 0 = прозрачно).</param>
    /// <param name="startFrame">Позиция монтажной шкалы у левого края.</param>
    /// <param name="framesPerPixel">Кадров на один пиксель буфера.</param>
    public static void Render(uint[] px, int w, int h, EditState state, PcmSource pcm, PeakData peaks,
        double startFrame, double framesPerPixel, uint waveColor, uint centerColor, double verticalGain = 1.0, uint coreColor = 0)
    {
        Array.Clear(px, 0, w * h);
        if (w <= 0 || h <= 0) return;
        int mid = h / 2;
        double scale = (h / 2.0 - 1) / 32768.0 * verticalGain;
        int level = PeakData.LevelFor(framesPerPixel);
        long length = state.Length;

        int prevTop = int.MinValue, prevBot = int.MinValue;
        int seg = -1;
        for (int x = 0; x < w; x++)
        {
            double f0d = startFrame + x * framesPerPixel;
            long f0 = (long)Math.Floor(f0d);
            long f1 = (long)Math.Floor(f0d + framesPerPixel);
            if (f1 <= f0) f1 = f0 + 1;
            if (f1 <= 0 || f0 >= length) { prevTop = int.MinValue; continue; }
            if (f0 < 0) f0 = 0;
            if (f1 > length) f1 = length;

            short mn = short.MaxValue, mx = short.MinValue;
            double rmsSq = 0;
            int rmsN = 0;
            if (seg < 0 || state.SegmentOffset(seg) > f0 || state.SegmentOffset(seg) + state.Segments[seg].Length <= f0)
                seg = state.FindSegment(f0);
            for (int i = seg; i >= 0 && i < state.Segments.Length; i++)
            {
                long off = state.SegmentOffset(i);
                if (off >= f1) break;
                var s = state.Segments[i];
                long a = Math.Max(f0, off) - off + s.SrcStart;
                long b = Math.Min(f1, off + s.Length) - off + s.SrcStart;
                if (b <= a) continue;
                if (level >= 0)
                {
                    peaks.Query(level, a, b, ref mn, ref mx);
                    if (coreColor != 0) peaks.AccumulateRms(level, a, b, ref rmsSq, ref rmsN);
                }
                else pcm.MinMax(a, b, ref mn, ref mx);
            }
            if (mn > mx) { prevTop = int.MinValue; continue; }

            int top = mid - (int)Math.Round(mx * scale);
            int bot = mid - (int)Math.Round(mn * scale);
            if (prevTop != int.MinValue)
            {
                // соединяем соседние столбцы, чтобы линия была непрерывной при сильном приближении
                if (top > prevBot) top = prevBot;
                if (bot < prevTop) bot = prevTop;
            }
            prevTop = mid - (int)Math.Round(mx * scale);
            prevBot = mid - (int)Math.Round(mn * scale);
            if (top < 0) top = 0;
            if (bot > h - 1) bot = h - 1;
            for (int y = top, idx = top * w + x; y <= bot; y++, idx += w) px[idx] = waveColor;
            if (rmsN > 0)
            {
                // внутренний слой: средняя громкость (как в Audacity)
                int r = (int)Math.Round(Math.Sqrt(rmsSq / rmsN) * scale);
                int ct = Math.Max(top, mid - r), cb = Math.Min(bot, mid + r);
                for (int y = ct, idx = ct * w + x; y <= cb; y++, idx += w) px[idx] = coreColor;
            }
        }

        // осевая линия
        int row = mid * w;
        for (int x = 0; x < w; x++)
        {
            double f = startFrame + x * framesPerPixel;
            if (f < 0 || f >= length) continue;
            if (px[row + x] == 0) px[row + x] = centerColor;
        }
    }
}
