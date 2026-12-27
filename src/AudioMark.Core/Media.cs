using System.Diagnostics;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AudioMark.Core;

public sealed class MediaInfo
{
    public string Path { get; set; } = "";
    public string Title { get; set; } = "";
    public string Container { get; set; } = "";
    public string Codec { get; set; } = "";
    public int SampleRate { get; set; }
    public int Channels { get; set; }
    public long BitRate { get; set; }
    public double Duration { get; set; }
    public int BitsPerSample { get; set; }
    public int AudioStreamOrdinal { get; set; }
    public int AudioStreamCount { get; set; }
    public bool HasVideo { get; set; }

    public bool IsLossy => Codec is "aac" or "mp3" or "opus" or "vorbis" or "ac3" or "eac3" or "wmav2" or "mp2";

    public string Describe()
    {
        var ch = Channels == 1 ? "моно" : Channels == 2 ? "стерео" : $"{Channels} кан.";
        var br = BitRate > 0 ? $", {BitRate / 1000} кбит/с" : "";
        return $"{Codec.ToUpperInvariant()}, {SampleRate} Гц, {ch}{br}";
    }

    public static async Task<MediaInfo> ProbeAsync(string path, CancellationToken ct = default)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("Файл не найден: " + path);
        var r = await ProcessRunner.RunAsync(Tools.Ffprobe,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], ct).ConfigureAwait(false);
        if (r.ExitCode != 0) throw new InvalidDataException("ffprobe не смог прочитать файл: " + ProcessRunner.LastLines(r.StdErr));
        using var doc = JsonDocument.Parse(r.StdOut);
        var root = doc.RootElement;
        var info = new MediaInfo { Path = path, Title = System.IO.Path.GetFileNameWithoutExtension(path) };
        JsonElement? chosen = null;
        int ordinal = -1, chosenRank = -1, count = 0;
        if (root.TryGetProperty("streams", out var streams))
        {
            foreach (var s in streams.EnumerateArray())
            {
                var type = Str(s, "codec_type");
                if (type == "video" && !(s.TryGetProperty("disposition", out var d0) && Int(d0, "attached_pic") == 1)) info.HasVideo = true;
                if (type != "audio") continue;
                ordinal++;
                count++;
                int rank = 1;
                if (s.TryGetProperty("disposition", out var disp) && Int(disp, "default") == 1) rank = 2;
                if (s.TryGetProperty("tags", out var tags) && Str(tags, "language") is "rus" or "ru") rank = 3;
                if (rank > chosenRank) { chosenRank = rank; chosen = s; info.AudioStreamOrdinal = ordinal; }
            }
        }
        if (chosen is null) throw new InvalidDataException("В файле нет звуковой дорожки.");
        var a = chosen.Value;
        info.AudioStreamCount = count;
        info.Codec = Str(a, "codec_name") ?? "?";
        info.SampleRate = int.Parse(Str(a, "sample_rate") ?? "0", CultureInfo.InvariantCulture);
        info.Channels = Int(a, "channels");
        info.BitsPerSample = Math.Max(Int(a, "bits_per_raw_sample"), Int(a, "bits_per_sample"));
        var fmt = Str(a, "sample_fmt") ?? "";
        if (info.BitsPerSample == 0) info.BitsPerSample = fmt.StartsWith("s16") ? 16 : fmt.StartsWith("s32") ? 32 : fmt.StartsWith("u8") ? 8 : 0;
        if (fmt.StartsWith("flt") || fmt.StartsWith("dbl")) info.BitsPerSample = Math.Max(info.BitsPerSample, 32);
        info.BitRate = Lng(a, "bit_rate");
        info.Duration = Dbl(a, "duration");
        if (root.TryGetProperty("format", out var f))
        {
            info.Container = Str(f, "format_long_name") ?? Str(f, "format_name") ?? "";
            if (info.Duration <= 0) info.Duration = Dbl(f, "duration");
            if (info.BitRate <= 0 && !info.HasVideo) info.BitRate = Lng(f, "bit_rate");
            if (f.TryGetProperty("tags", out var ft) && Str(ft, "title") is { Length: > 0 } t) info.Title = t;
        }
        if (info.SampleRate <= 0 || info.Channels <= 0) throw new InvalidDataException("Не удалось определить параметры звука.");
        return info;

        static string? Str(JsonElement e, string n) => e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        static int Int(JsonElement e, string n) => (int)Lng(e, n);
        static long Lng(JsonElement e, string n)
        {
            if (!e.TryGetProperty(n, out var v)) return 0;
            if (v.ValueKind == JsonValueKind.Number) return v.GetInt64();
            return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0;
        }
        static double Dbl(JsonElement e, string n) =>
            e.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String &&
            double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
    }
}

/// <summary>Пирамида пиков (мин/макс) с несколькими уровнями детализации.</summary>
public sealed class PeakData
{
    public const int BaseBin = 256;
    public const int LevelFactor = 4;
    public const int LevelCount = 6;

    public short[][] Min { get; }
    public short[][] Max { get; }
    /// <summary>Средняя громкость (RMS) каждой ячейки — внутренний слой волны.</summary>
    public short[][] Rms { get; }

    public PeakData(short[] baseMin, short[] baseMax, short[] baseRms)
    {
        Min = new short[LevelCount][];
        Max = new short[LevelCount][];
        Rms = new short[LevelCount][];
        Min[0] = baseMin;
        Max[0] = baseMax;
        Rms[0] = baseRms;
        for (int l = 1; l < LevelCount; l++)
        {
            int n = (Min[l - 1].Length + LevelFactor - 1) / LevelFactor;
            var mn = new short[n];
            var mx = new short[n];
            var pm = Min[l - 1];
            var px = Max[l - 1];
            var pr = Rms[l - 1];
            var rm = new short[n];
            for (int i = 0; i < n; i++)
            {
                short a = short.MaxValue, b = short.MinValue;
                int end = Math.Min(pm.Length, (i + 1) * LevelFactor);
                for (int j = i * LevelFactor; j < end; j++)
                {
                    if (pm[j] < a) a = pm[j];
                    if (px[j] > b) b = px[j];
                }
                mn[i] = a;
                mx[i] = b;
                double sq = 0;
                for (int j = i * LevelFactor; j < end; j++) sq += (double)pr[j] * pr[j];
                rm[i] = (short)Math.Sqrt(sq / Math.Max(1, end - i * LevelFactor));
            }
            Min[l] = mn;
            Max[l] = mx;
            Rms[l] = rm;
        }
    }

    public static long BinSize(int level)
    {
        long b = BaseBin;
        for (int i = 0; i < level; i++) b *= LevelFactor;
        return b;
    }

    /// <summary>Самый грубый уровень, у которого размер ячейки не превышает framesPerPixel (или -1, если нужны сами отсчёты).</summary>
    public static int LevelFor(double framesPerPixel)
    {
        int level = -1;
        for (int l = 0; l < LevelCount; l++)
            if (BinSize(l) <= framesPerPixel) level = l;
        return level;
    }

    public void Query(int level, long from, long to, ref short min, ref short max)
    {
        long bin = BinSize(level);
        var mn = Min[level];
        var mx = Max[level];
        long i0 = from / bin, i1 = Math.Min(mn.Length - 1, (to - 1) / bin);
        for (long i = i0; i <= i1; i++)
        {
            if (mn[i] < min) min = mn[i];
            if (mx[i] > max) max = mx[i];
        }
    }

    /// <summary>Накопление суммы квадратов RMS на участке (для внутреннего слоя волны).</summary>
    public void AccumulateRms(int level, long from, long to, ref double sumSq, ref int count)
    {
        long bin = BinSize(level);
        var r = Rms[level];
        long i0 = from / bin, i1 = Math.Min(r.Length - 1, (to - 1) / bin);
        for (long i = i0; i <= i1; i++) { sumSq += (double)r[i] * r[i]; count++; }
    }

    /// <summary>Наибольшая амплитуда всей записи (0..32767) — для автоматической высоты волны.</summary>
    public int GlobalPeak
    {
        get
        {
            int p = 1;
            var mn = Min[LevelCount - 1];
            var mx = Max[LevelCount - 1];
            for (int i = 0; i < mn.Length; i++) p = Math.Max(p, Math.Max(Math.Abs((int)mn[i]), Math.Abs((int)mx[i])));
            return p;
        }
    }

    public void Save(string path)
    {
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs);
        bw.Write(0x324B5041); // "APK2"
        bw.Write(Min[0].Length);
        bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Min[0].AsSpan()));
        bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Max[0].AsSpan()));
        bw.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(Rms[0].AsSpan()));
    }

    public static PeakData? Load(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            if (br.ReadInt32() != 0x324B5041) return null; // кеш старого формата строится заново
            int n = br.ReadInt32();
            var mn = new short[n];
            var mx = new short[n];
            fs.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mn.AsSpan()));
            fs.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(mx.AsSpan()));
            var rm = new short[n];
            fs.ReadExactly(System.Runtime.InteropServices.MemoryMarshal.AsBytes(rm.AsSpan()));
            return new PeakData(mn, mx, rm);
        }
        catch { return null; }
    }
}

/// <summary>Декодированный исходник (рабочий PCM-кеш), отображённый в память. Исходный файл не изменяется.</summary>
public sealed unsafe class PcmSource : IDisposable
{
    private readonly MemoryMappedFile _mmf;
    private readonly MemoryMappedViewAccessor _view;
    private readonly byte* _ptr;

    public int SampleRate { get; }
    public int Channels { get; }
    public bool IsFloat { get; }
    public long Frames { get; }
    public int BytesPerFrame { get; }
    public double Duration => (double)Frames / SampleRate;

    public PcmSource(string path, int sampleRate, int channels, bool isFloat)
    {
        SampleRate = sampleRate;
        Channels = channels;
        IsFloat = isFloat;
        BytesPerFrame = channels * (isFloat ? 4 : 2);
        long size = new FileInfo(path).Length;
        Frames = size / BytesPerFrame;
        if (Frames == 0) throw new InvalidDataException("Звуковая дорожка пуста.");
        _mmf = MemoryMappedFile.CreateFromFile(path, FileMode.Open, null, 0, MemoryMappedFileAccess.Read);
        _view = _mmf.CreateViewAccessor(0, 0, MemoryMappedFileAccess.Read);
        byte* p = null;
        _view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
        _ptr = p + _view.PointerOffset;
    }

    public void CopyRaw(long frame, int frames, Span<byte> dest)
    {
        new ReadOnlySpan<byte>(_ptr + frame * BytesPerFrame, frames * BytesPerFrame).CopyTo(dest);
    }

    /// <summary>Мин/макс по всем каналам на участке исходника, в шкале short.</summary>
    public void MinMax(long from, long to, ref short min, ref short max)
    {
        from = Math.Max(0, from);
        to = Math.Min(Frames, to);
        if (to <= from) return;
        long n = (to - from) * Channels;
        if (IsFloat)
        {
            float* p = (float*)(_ptr + from * BytesPerFrame);
            float a = float.MaxValue, b = float.MinValue;
            for (long i = 0; i < n; i++) { float v = p[i]; if (v < a) a = v; if (v > b) b = v; }
            short sa = (short)(Math.Clamp(a, -1f, 1f) * 32767), sb = (short)(Math.Clamp(b, -1f, 1f) * 32767);
            if (sa < min) min = sa;
            if (sb > max) max = sb;
        }
        else
        {
            short* p = (short*)(_ptr + from * BytesPerFrame);
            short a = min, b = max;
            for (long i = 0; i < n; i++) { short v = p[i]; if (v < a) a = v; if (v > b) b = v; }
            min = a;
            max = b;
        }
    }

    /// <summary>Пиковая амплитуда (0..1+) на участке исходника.</summary>
    public double PeakAbs(long from, long to)
    {
        from = Math.Max(0, from);
        to = Math.Min(Frames, to);
        if (to <= from) return 0;
        long n = (to - from) * Channels;
        if (IsFloat)
        {
            float* p = (float*)(_ptr + from * BytesPerFrame);
            float m = 0;
            for (long i = 0; i < n; i++) { float v = Math.Abs(p[i]); if (v > m) m = v; }
            return m;
        }
        else
        {
            short* p = (short*)(_ptr + from * BytesPerFrame);
            int m = 0;
            for (long i = 0; i < n; i++) { int v = Math.Abs((int)p[i]); if (v > m) m = v; }
            return m / 32768.0;
        }
    }

    public void Dispose()
    {
        _view.SafeMemoryMappedViewHandle.ReleasePointer();
        _view.Dispose();
        _mmf.Dispose();
    }
}

public sealed class LoadedAudio : IDisposable
{
    public required MediaInfo Info { get; init; }
    public required PcmSource Pcm { get; init; }
    public required PeakData Peaks { get; init; }
    public required string CacheDir { get; init; }
    public void Dispose() => Pcm.Dispose();
}

/// <summary>Импорт: однократное декодирование исходника в рабочий PCM-кеш и построение пиков в одном проходе.</summary>
public static class AudioCache
{
    public static string Root { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMark", "cache");

    private sealed class CacheMeta
    {
        public MediaInfo Info { get; set; } = new();
        public bool IsFloat { get; set; }
        public int Channels { get; set; }
        public long Frames { get; set; }
        public long SourceSize { get; set; }
        public long SourceTicks { get; set; }
    }

    private static string KeyFor(string path)
    {
        var fi = new FileInfo(path);
        var hash = SHA1.HashData(Encoding.UTF8.GetBytes($"{fi.FullName.ToLowerInvariant()}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}"));
        return Convert.ToHexString(hash, 0, 8);
    }

    /// <param name="cacheDir">Своя папка для рабочего кеша; null — общая папка по имени исходника.</param>
    public static async Task<LoadedAudio> LoadAsync(string sourcePath, IProgress<OpProgress>? progress, CancellationToken ct, string? cacheDir = null)
    {
        sourcePath = Path.GetFullPath(sourcePath);
        var dir = cacheDir ?? Path.Combine(Root, KeyFor(sourcePath));
        var metaPath = Path.Combine(dir, "info.json");
        var pcmPath = Path.Combine(dir, "audio.pcm");
        var peakPath = Path.Combine(dir, "peaks.bin");

        if (File.Exists(metaPath) && File.Exists(pcmPath) && File.Exists(peakPath))
        {
            try
            {
                var meta = JsonSerializer.Deserialize<CacheMeta>(await File.ReadAllTextAsync(metaPath, ct).ConfigureAwait(false));
                var peaks = PeakData.Load(peakPath);
                if (meta is not null && peaks is not null &&
                    new FileInfo(pcmPath).Length == meta.Frames * meta.Channels * (meta.IsFloat ? 4 : 2))
                {
                    progress?.Report(new OpProgress(1, "Открытие кеша волны"));
                    meta.Info.Path = sourcePath;
                    return new LoadedAudio
                    {
                        Info = meta.Info,
                        Pcm = new PcmSource(pcmPath, meta.Info.SampleRate, meta.Channels, meta.IsFloat),
                        Peaks = peaks,
                        CacheDir = dir
                    };
                }
            }
            catch (JsonException) { /* повреждённый кеш — строим заново */ }
        }

        progress?.Report(new OpProgress(0, "Чтение сведений о файле"));
        var info = await MediaInfo.ProbeAsync(sourcePath, ct).ConfigureAwait(false);
        Directory.CreateDirectory(dir);
        bool isFloat = !info.IsLossy && info.BitsPerSample > 16;
        int channels = Math.Min(info.Channels, 2);
        int bps = isFloat ? 4 : 2;
        int blockAlign = bps * channels;

        var args = new List<string> { "-v", "error", "-nostdin", "-i", sourcePath, "-map", $"0:a:{info.AudioStreamOrdinal}", "-vn", "-sn", "-dn" };
        if (info.Channels > 2) args.AddRange(["-ac", "2"]);
        args.AddRange(isFloat ? new[] { "-f", "f32le", "-c:a", "pcm_f32le" } : new[] { "-f", "s16le", "-c:a", "pcm_s16le" });
        args.Add("pipe:1");

        var psi = ProcessRunner.CreateInfo(Tools.Ffmpeg, args);
        psi.StandardOutputEncoding = null;
        using var proc = new Process { StartInfo = psi };
        var err = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) err.AppendLine(e.Data); };
        proc.Start();
        proc.BeginErrorReadLine();

        var mins = new List<short>(1 << 20);
        var maxs = new List<short>(1 << 20);
        var rmss = new List<short>(1 << 20);
        double sumSq = 0;
        long totalBytes = 0;
        double expectedBytes = Math.Max(1, info.Duration * info.SampleRate * blockAlign);
        var tmpPcm = pcmPath + ".part";
        try
        {
            await using (var fs = new FileStream(tmpPcm, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan))
            {
                var buf = new byte[1 << 20];
                int carry = 0;
                short curMin = short.MaxValue, curMax = short.MinValue;
                int inBin = 0;
                var stdout = proc.StandardOutput.BaseStream;
                var sw = Stopwatch.StartNew();
                long lastReport = 0;
                while (true)
                {
                    int n = await stdout.ReadAsync(buf.AsMemory(carry, buf.Length - carry), ct).ConfigureAwait(false);
                    if (n == 0) break;
                    await fs.WriteAsync(buf.AsMemory(carry, n), ct).ConfigureAwait(false);
                    totalBytes += n;
                    int avail = carry + n;
                    int frames = avail / blockAlign;
                    Accumulate(buf, frames, channels, isFloat, mins, maxs, rmss, ref curMin, ref curMax, ref inBin, ref sumSq);
                    carry = avail - frames * blockAlign;
                    if (carry > 0) Buffer.BlockCopy(buf, frames * blockAlign, buf, 0, carry);
                    if (sw.ElapsedMilliseconds - lastReport > 100)
                    {
                        lastReport = sw.ElapsedMilliseconds;
                        progress?.Report(new OpProgress(Math.Min(0.99, totalBytes / expectedBytes), "Декодирование и построение волны"));
                    }
                }
                if (inBin > 0) { mins.Add(curMin); maxs.Add(curMax); rmss.Add((short)Math.Sqrt(sumSq / (inBin * channels))); }
            }
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            ProcessRunner.Kill(proc);
            TryDelete(tmpPcm);
            throw;
        }
        long framesTotal = totalBytes / blockAlign;
        if (proc.ExitCode != 0 && framesTotal == 0)
        {
            TryDelete(tmpPcm);
            throw new InvalidDataException("FFmpeg не смог декодировать звук: " + ProcessRunner.LastLines(err.ToString()));
        }
        if (framesTotal == 0)
        {
            TryDelete(tmpPcm);
            throw new InvalidDataException("Звуковая дорожка пуста.");
        }
        File.Move(tmpPcm, pcmPath, true);
        var peakData = new PeakData(mins.ToArray(), maxs.ToArray(), rmss.ToArray());
        peakData.Save(peakPath);
        info.Duration = (double)framesTotal / info.SampleRate;
        var fi = new FileInfo(sourcePath);
        var metaOut = new CacheMeta { Info = info, IsFloat = isFloat, Channels = channels, Frames = framesTotal, SourceSize = fi.Length, SourceTicks = fi.LastWriteTimeUtc.Ticks };
        await File.WriteAllTextAsync(metaPath, JsonSerializer.Serialize(metaOut), ct).ConfigureAwait(false);
        progress?.Report(new OpProgress(1, "Готово"));
        return new LoadedAudio
        {
            Info = info,
            Pcm = new PcmSource(pcmPath, info.SampleRate, channels, isFloat),
            Peaks = peakData,
            CacheDir = dir
        };
    }

    private static unsafe void Accumulate(byte[] buf, int frames, int channels, bool isFloat,
        List<short> mins, List<short> maxs, List<short> rmss, ref short curMin, ref short curMax, ref int inBin, ref double sumSq)
    {
        fixed (byte* pb = buf)
        {
            short* ps = (short*)pb;
            float* pf = (float*)pb;
            int idx = 0;
            for (int f = 0; f < frames; f++)
            {
                for (int c = 0; c < channels; c++, idx++)
                {
                    short v = isFloat ? (short)(Math.Clamp(pf[idx], -1f, 1f) * 32767) : ps[idx];
                    if (v < curMin) curMin = v;
                    if (v > curMax) curMax = v;
                    sumSq += (double)v * v;
                }
                if (++inBin == PeakData.BaseBin)
                {
                    mins.Add(curMin);
                    maxs.Add(curMax);
                    rmss.Add((short)Math.Sqrt(sumSq / (PeakData.BaseBin * channels)));
                    sumSq = 0;
                    curMin = short.MaxValue;
                    curMax = short.MinValue;
                    inBin = 0;
                }
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* не критично */ }
    }

    public static long CacheSizeBytes()
    {
        if (!Directory.Exists(Root)) return 0;
        return new DirectoryInfo(Root).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
    }

    /// <summary>Удаляет кеш (кроме указанной папки открытого проекта). Исходные файлы не затрагиваются.</summary>
    public static void Clear(string? exceptDir = null)
    {
        if (!Directory.Exists(Root)) return;
        foreach (var d in Directory.GetDirectories(Root))
        {
            if (exceptDir is not null && string.Equals(Path.GetFullPath(d), Path.GetFullPath(exceptDir), StringComparison.OrdinalIgnoreCase)) continue;
            try { Directory.Delete(d, true); } catch { /* занят */ }
        }
    }
}
