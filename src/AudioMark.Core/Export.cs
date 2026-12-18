using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AudioMark.Core;

public enum AudioFormat { M4a, Mp3, Flac, Wav }
public enum ChannelMode { Source, Mono }
public enum NormalizeMode { Off, Peak, Loudness }

/// <summary>Необязательная обработка звука. Всё выключено по умолчанию; применяется только при экспорте и предпрослушивании.</summary>
public sealed class EffectSettings
{
    public bool GainEnabled { get; set; }
    public double GainDb { get; set; }
    public NormalizeMode Normalize { get; set; } = NormalizeMode.Off;
    public bool FadeInEnabled { get; set; }
    public double FadeInSec { get; set; } = 1.0;
    public bool FadeOutEnabled { get; set; }
    public double FadeOutSec { get; set; } = 1.5;
    public bool DenoiseEnabled { get; set; }
    public double DenoiseDb { get; set; } = 8;
    public bool EqEnabled { get; set; }
    public int EqLowCutHz { get; set; } = 80;
    public double EqMudDb { get; set; } = -2;
    public double EqPresenceDb { get; set; } = 3;

    public bool Any => (GainEnabled && GainDb != 0) || Normalize != NormalizeMode.Off || FadeInEnabled || FadeOutEnabled || DenoiseEnabled || EqEnabled;
    public EffectSettings Clone() => (EffectSettings)MemberwiseClone();

    public string Summary()
    {
        var parts = new List<string>();
        if (GainEnabled && GainDb != 0) parts.Add($"громкость {GainDb:+0.#;-0.#} дБ");
        if (Normalize == NormalizeMode.Peak) parts.Add("нормализация по пику");
        if (Normalize == NormalizeMode.Loudness) parts.Add("нормализация по громкости");
        if (FadeInEnabled) parts.Add("нарастание");
        if (FadeOutEnabled) parts.Add("затухание");
        if (DenoiseEnabled) parts.Add("шумоподавление");
        if (EqEnabled) parts.Add("эквалайзер");
        return parts.Count == 0 ? "выключены" : string.Join(", ", parts);
    }
}

public sealed class EncodeSettings
{
    public AudioFormat Format { get; set; } = AudioFormat.M4a;
    /// <summary>0 — предустановка для лекций: 64 кбит/с моно, 96 кбит/с стерео.</summary>
    public int AacBitrate { get; set; }
    public int Mp3Bitrate { get; set; } = 128;
    /// <summary>-1 — постоянный битрейт; 0..9 — качество VBR (меньше — лучше).</summary>
    public int Mp3Vbr { get; set; } = -1;
    public int FlacLevel { get; set; } = 5;
    public int WavBits { get; set; } = 16;
    public ChannelMode Channels { get; set; } = ChannelMode.Source;

    public EncodeSettings Clone() => (EncodeSettings)MemberwiseClone();

    public string Extension => Format switch { AudioFormat.M4a => ".m4a", AudioFormat.Mp3 => ".mp3", AudioFormat.Flac => ".flac", _ => ".wav" };

    public int OutChannels(int sourceChannels) => Channels == ChannelMode.Mono ? 1 : sourceChannels;

    public int EffectiveAacBitrate(int sourceChannels) =>
        AacBitrate > 0 ? AacBitrate : OutChannels(sourceChannels) == 1 ? 64 : 96;

    /// <summary>Предварительный размер файла в байтах (для сжатых форматов — оценка).</summary>
    public long EstimateBytes(double seconds, int sampleRate, int sourceChannels, bool sourceIsFloat)
    {
        int ch = OutChannels(sourceChannels);
        switch (Format)
        {
            case AudioFormat.M4a:
                return (long)(seconds * EffectiveAacBitrate(sourceChannels) * 1000 / 8 * 1.02) + 4096;
            case AudioFormat.Mp3:
                {
                    int[] vbr = [245, 225, 190, 175, 165, 130, 115, 100, 85, 65];
                    double kbps = Mp3Vbr < 0 ? Mp3Bitrate : vbr[Math.Clamp(Mp3Vbr, 0, 9)] * (ch == 1 ? 0.6 : 1.0);
                    return (long)(seconds * kbps * 1000 / 8) + 2048;
                }
            case AudioFormat.Flac:
                return (long)(seconds * sampleRate * ch * (sourceIsFloat ? 3 : 2) * 0.5);
            default:
                return (long)(seconds * sampleRate * ch * (WavBits / 8)) + 80;
        }
    }

    public string Describe(int sourceChannels) => Format switch
    {
        AudioFormat.M4a => $"M4A (AAC-LC), {EffectiveAacBitrate(sourceChannels)} кбит/с",
        AudioFormat.Mp3 => Mp3Vbr < 0 ? $"MP3, {Mp3Bitrate} кбит/с" : $"MP3, VBR V{Mp3Vbr}",
        AudioFormat.Flac => $"FLAC, уровень {FlacLevel}",
        _ => $"WAV, {WavBits} бит"
    } + (Channels == ChannelMode.Mono && sourceChannels > 1 ? ", моно" : "");
}

public sealed record AudioTags(string? Title, string? Album, string? Comment, int? TrackNumber = null, int? TrackTotal = null);

public sealed class ExportException(string message) : Exception(message);

/// <summary>Окончательный экспорт: монтаж собирается из PCM-кеша и кодируется FFmpeg один раз.</summary>
public static class Exporter
{
    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    public static string? BuildFilters(EffectSettings fx, double durationSec, double peakAbs)
    {
        var f = new List<string>();
        if (fx.EqEnabled)
        {
            if (fx.EqLowCutHz > 0) f.Add($"highpass=f={fx.EqLowCutHz}");
            if (fx.EqMudDb != 0) f.Add($"equalizer=f=250:t=q:w=1.0:g={F(fx.EqMudDb)}");
            if (fx.EqPresenceDb != 0) f.Add($"equalizer=f=3200:t=q:w=0.9:g={F(fx.EqPresenceDb)}");
        }
        if (fx.DenoiseEnabled) f.Add($"afftdn=nr={F(Math.Clamp(fx.DenoiseDb, 1, 24))}:nf=-45:tn=1");
        if (fx.GainEnabled && fx.GainDb != 0) f.Add($"volume={F(fx.GainDb)}dB");
        if (fx.Normalize == NormalizeMode.Peak && peakAbs > 1e-6)
        {
            double gain = 20 * Math.Log10(0.891 / peakAbs); // до −1 дБFS
            if (fx.GainEnabled) gain -= fx.GainDb;
            f.Add($"volume={F(gain)}dB");
        }
        if (fx.Normalize == NormalizeMode.Loudness) f.Add("loudnorm=I=-16:TP=-1.5:LRA=11");
        if (fx.FadeInEnabled && fx.FadeInSec > 0) f.Add($"afade=t=in:st=0:d={F(Math.Min(fx.FadeInSec, durationSec / 2))}");
        if (fx.FadeOutEnabled && fx.FadeOutSec > 0)
        {
            double d = Math.Min(fx.FadeOutSec, durationSec / 2);
            f.Add($"afade=t=out:st={F(durationSec - d)}:d={F(d)}");
        }
        return f.Count == 0 ? null : string.Join(",", f);
    }

    public static double PeakOf(PcmSource pcm, IEnumerable<Segment> segs)
    {
        double peak = 0;
        foreach (var s in segs) peak = Math.Max(peak, pcm.PeakAbs(s.SrcStart, s.SrcEnd));
        return peak;
    }

    /// <summary>
    /// Кодирует участок [a, b) монтажной шкалы в файл. Пишет во временный «.part» и переименовывает
    /// только после успешного завершения FFmpeg; при ошибке или отмене неполный файл удаляется.
    /// </summary>
    public static async Task EncodeAsync(EditState state, PcmSource pcm, long a, long b, EncodeSettings enc, EffectSettings? fx,
        string outPath, AudioTags? tags, IProgress<double>? progress, CancellationToken ct)
    {
        var segs = EditEngine.SliceSegments(state, a, b);
        long totalFrames = segs.Sum(s => s.Length);
        if (totalFrames <= 0) throw new ExportException("Пустой участок: нечего экспортировать.");
        double duration = (double)totalFrames / pcm.SampleRate;

        var args = new List<string>
        {
            "-y", "-nostdin", "-v", "error",
            "-f", pcm.IsFloat ? "f32le" : "s16le", "-ar", pcm.SampleRate.ToString(CultureInfo.InvariantCulture),
            "-ac", pcm.Channels.ToString(CultureInfo.InvariantCulture), "-i", "pipe:0"
        };
        string? filters = null;
        if (fx is { Any: true })
        {
            double peak = fx.Normalize == NormalizeMode.Peak ? await Task.Run(() => PeakOf(pcm, segs), ct).ConfigureAwait(false) : 0;
            filters = BuildFilters(fx, duration, peak);
        }
        if (filters is not null) args.AddRange(["-af", filters]);
        if (enc.Channels == ChannelMode.Mono && pcm.Channels > 1) args.AddRange(["-ac", "1"]);
        if (filters is not null && filters.Contains("loudnorm")) args.AddRange(["-ar", pcm.SampleRate.ToString(CultureInfo.InvariantCulture)]);

        switch (enc.Format)
        {
            case AudioFormat.M4a:
                args.AddRange(["-c:a", "aac", "-b:a", enc.EffectiveAacBitrate(pcm.Channels) + "k", "-movflags", "+faststart", "-f", "ipod"]);
                break;
            case AudioFormat.Mp3:
                args.AddRange(["-c:a", "libmp3lame"]);
                args.AddRange(enc.Mp3Vbr >= 0 ? new[] { "-q:a", enc.Mp3Vbr.ToString() } : new[] { "-b:a", enc.Mp3Bitrate + "k" });
                args.AddRange(["-id3v2_version", "3", "-f", "mp3"]);
                break;
            case AudioFormat.Flac:
                args.AddRange(["-c:a", "flac", "-compression_level", enc.FlacLevel.ToString()]);
                if (pcm.IsFloat) args.AddRange(["-sample_fmt", "s32", "-bits_per_raw_sample", "24"]);
                else args.AddRange(["-sample_fmt", "s16"]);
                args.AddRange(["-f", "flac"]);
                break;
            default:
                args.AddRange(["-c:a", enc.WavBits switch { 24 => "pcm_s24le", 32 => "pcm_f32le", _ => "pcm_s16le" }, "-f", "wav"]);
                break;
        }
        if (tags is not null)
        {
            if (!string.IsNullOrEmpty(tags.Title)) args.AddRange(["-metadata", "title=" + tags.Title]);
            if (!string.IsNullOrEmpty(tags.Album)) args.AddRange(["-metadata", "album=" + tags.Album]);
            if (!string.IsNullOrEmpty(tags.Comment)) args.AddRange(["-metadata", "comment=" + tags.Comment]);
            if (tags.TrackNumber is int tn) args.AddRange(["-metadata", "track=" + (tags.TrackTotal is int tt ? $"{tn}/{tt}" : tn.ToString())]);
        }
        var partPath = outPath + ".part";
        args.Add(partPath);

        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(outPath))!);
        var psi = ProcessRunner.CreateInfo(Tools.Ffmpeg, args);
        psi.RedirectStandardInput = true;
        using var proc = new Process { StartInfo = psi };
        var err = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) err.AppendLine(e.Data); };
        proc.OutputDataReceived += (_, _) => { };
        try
        {
            proc.Start();
            proc.BeginErrorReadLine();
            proc.BeginOutputReadLine();
            var stdin = proc.StandardInput.BaseStream;
            const int chunkFrames = 32768;
            var buf = new byte[chunkFrames * pcm.BytesPerFrame];
            long done = 0;
            try
            {
                foreach (var seg in segs)
                {
                    long pos = seg.SrcStart;
                    long left = seg.Length;
                    while (left > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = (int)Math.Min(chunkFrames, left);
                        pcm.CopyRaw(pos, n, buf);
                        await stdin.WriteAsync(buf.AsMemory(0, n * pcm.BytesPerFrame), ct).ConfigureAwait(false);
                        pos += n;
                        left -= n;
                        done += n;
                        progress?.Report((double)done / totalFrames);
                    }
                }
                stdin.Close();
            }
            catch (IOException)
            {
                // FFmpeg закрыл канал раньше времени — причина будет в stderr
            }
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new ExportException("FFmpeg завершился с ошибкой: " + ProcessRunner.LastLines(err.ToString()));
            var fi = new FileInfo(partPath);
            if (!fi.Exists || fi.Length == 0) throw new ExportException("FFmpeg не создал выходной файл.");
            File.Move(partPath, outPath, true);
        }
        catch (Exception ex)
        {
            ProcessRunner.Kill(proc);
            try { proc.WaitForExit(3000); } catch { /* ignore */ }
            TryDelete(partPath);
            if (ex is OperationCanceledException or ExportException) throw;
            throw new ExportException(ex.Message);
        }
    }

    /// <summary>Проверяет, что файл открывается и имеет ожидаемую длительность.</summary>
    public static async Task<double> VerifyAsync(string path, double expectedSec, CancellationToken ct)
    {
        var info = await MediaInfo.ProbeAsync(path, ct).ConfigureAwait(false);
        double tol = Math.Max(0.15, expectedSec * 0.002);
        if (Math.Abs(info.Duration - expectedSec) > tol)
            throw new ExportException($"Длительность записанного файла ({info.Duration:0.00} с) не совпадает с ожидаемой ({expectedSec:0.00} с).");
        return info.Duration;
    }

    internal static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* не критично */ }
    }
}
