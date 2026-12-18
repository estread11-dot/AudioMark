using System.Diagnostics;
using System.Text;

namespace AudioMark.Core;

/// <summary>Поиск внешних инструментов: сначала рядом с приложением, затем в PATH.</summary>
public static class Tools
{
    public static string? OverrideDir { get; set; }

    public static string? Find(string exe)
    {
        var candidates = new List<string>();
        if (OverrideDir is not null) candidates.Add(Path.Combine(OverrideDir, exe));
        var baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "tools", exe));
        candidates.Add(Path.Combine(baseDir, "ffmpeg", exe));
        candidates.Add(Path.Combine(baseDir, exe));
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var p = Path.Combine(dir.Trim(), exe);
                if (File.Exists(p)) return p;
            }
            catch { /* некорректный элемент PATH */ }
        }
        return null;
    }

    public static string Ffmpeg => Find("ffmpeg.exe") ?? throw new FileNotFoundException("Не найден ffmpeg.exe. Переустановите AudioMark или добавьте FFmpeg в PATH.");
    public static string Ffprobe => Find("ffprobe.exe") ?? throw new FileNotFoundException("Не найден ffprobe.exe. Переустановите AudioMark или добавьте FFmpeg в PATH.");
    public static string? YtDlp => Find("yt-dlp.exe");
}

public sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);

public static class ProcessRunner
{
    public static ProcessStartInfo CreateInfo(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>Запускает процесс и собирает текстовый вывод. При отмене процесс завершается.</summary>
    public static async Task<ProcessResult> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct,
        Action<string>? onOut = null, Action<string>? onErr = null, IDictionary<string, string>? env = null)
    {
        var psi = CreateInfo(exe, args);
        if (env is not null) foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
        using var p = new Process { StartInfo = psi };
        var so = new StringBuilder();
        var se = new StringBuilder();
        p.OutputDataReceived += (_, e) => { if (e.Data is null) return; if (onOut is null) so.AppendLine(e.Data); else onOut(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data is null) return; se.AppendLine(e.Data); onErr?.Invoke(e.Data); };
        p.Start();
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        try
        {
            await p.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(p);
            throw;
        }
        p.WaitForExit();
        return new ProcessResult(p.ExitCode, so.ToString(), se.ToString());
    }

    public static void Kill(Process p)
    {
        try { if (!p.HasExited) p.Kill(true); } catch { /* уже завершён */ }
    }

    public static string LastLines(string text, int n = 6)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join(Environment.NewLine, lines.TakeLast(n));
    }
}

/// <summary>Ход длительной операции.</summary>
public readonly record struct OpProgress(double Fraction, string? Message = null);
