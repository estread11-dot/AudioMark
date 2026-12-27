namespace AudioMark.Core;

/// <summary>
/// Метка, поставленная на ходу, во время прослушивания, всегда опаздывает: пока человек услышал конец фразы и нажал
/// кнопку, запись ушла вперёд, и в отрезок попадает начало следующей фразы. Здесь для такой метки ищется пауза,
/// которая только что прозвучала.
/// </summary>
public static class SpeechPause
{
    private const double Step = 0.01, Back = 1.3, Ahead = 2.0, MinPause = 0.18;

    /// <summary>Место для метки в паузе рядом с pos или null, если паузы нет или метка уже стоит в тишине.</summary>
    /// <param name="isEnd">Метка конца отрезка (иначе — начала).</param>
    public static long? Find(EditState st, PcmSource pcm, long pos, bool isEnd)
    {
        int rate = pcm.SampleRate, step = Math.Max(1, (int)(rate * Step));
        long from = Math.Max(0, pos - 8L * rate), to = Math.Min(st.Length, pos + (long)(Ahead * rate));
        int n = (int)((to - from) / step), p = (int)((pos - from) / step);
        if (n < 60 || p < 10) return null;
        var db = new double[n];
        for (int i = 0; i < n; i++) db[i] = Loudness(st, pcm, from + (long)i * step, step);

        // порог тишины — между фоном записи и громкостью речи на этом месте
        var sorted = db.Order().ToArray();
        double noise = sorted[n / 20], speech = sorted[n * 9 / 10];
        if (speech - noise < 10) return null; // музыка, сплошной шум: пауз не видно
        double limit = noise + 0.35 * (speech - noise);

        // паузы, которые закончились не раньше чем за Back секунд до нажатия или идут прямо сейчас
        (int A, int B)? best = null, current = null;
        for (int i = 0; i < n;)
        {
            if (db[i] > limit) { i++; continue; }
            int a = i;
            while (i < n && db[i] <= limit) i++;
            if ((i - a) * Step < MinPause || a > p || i < p - (int)(Back / Step)) continue;
            if (i > p) current = (a, i);
            if (best is not { } b || i - a >= b.B - b.A) best = (a, i);
        }
        if (best is not { } found) return null;
        // нажали уже в паузе между фразами — метка остаётся точно там, где её поставили
        if (current is { } c && c.B - c.A >= 0.6 * (found.B - found.A)) return null;
        double len = (found.B - found.A) * Step;
        double at = isEnd ? found.A * Step + Math.Min(len / 2, 0.3) : found.B * Step - Math.Min(len / 2, 0.15);
        return Math.Clamp(from + (long)(at * rate), 0, st.Length);
    }

    private static double Loudness(EditState st, PcmSource pcm, long from, int frames)
    {
        Span<byte> buf = new byte[frames * pcm.BytesPerFrame];
        double sum = 0;
        long count = 0;
        foreach (var seg in EditEngine.SliceSegments(st, from, from + frames))
        {
            var part = buf[..(int)(seg.Length * pcm.BytesPerFrame)];
            pcm.CopyRaw(seg.SrcStart, (int)seg.Length, part);
            if (pcm.IsFloat) foreach (float v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(part)) sum += (double)v * v;
            else foreach (short v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(part)) sum += v / 32768.0 * (v / 32768.0);
            count += seg.Length * pcm.Channels;
        }
        return 10 * Math.Log10(sum / Math.Max(1, count) + 1e-10); // не тише −100 дБ
    }
}
