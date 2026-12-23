using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace AudioMark.Core;

public sealed record UpdateInfo(Version Version, string Tag, string Url, long Size, string? Sha256, string Notes, string Asset);

/// <summary>
/// Обновление с GitHub Releases. Программа обращается только к странице релизов своего репозитория,
/// ничего о пользователе не передаёт; при отсутствии сети проверка молча пропускается.
/// Редактор и оба плеера выходят одним релизом с общим номером версии, у каждого в нём свой файл.
/// </summary>
public static class Updater
{
    public const string Repository = "estread11-dot/AudioMark";
    public const string AssetName = "AudioMarkEditor-Setup.exe";
    public const string PlayerAsset = "AudioMarkPlayer-Setup.exe";
    public const string AndroidAsset = "AudioMarkPlayer.apk";

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AudioMark-Updater");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return c;
    }

    public static string UpdateDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMark", "update");

    public static Version? ParseVersion(string tag) =>
        Version.TryParse(tag.TrimStart('v', 'V').Split('-', '+')[0], out var v) ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : null;

    /// <summary>Разбирает ответ GitHub «последний релиз». Возвращает null, если в нём нет нужного файла или версии.</summary>
    public static UpdateInfo? ParseRelease(string json, string asset = AssetName)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
        if (root.TryGetProperty("prerelease", out var p) && p.GetBoolean()) return null;
        string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
        if (ParseVersion(tag) is not { } version) return null;
        if (!root.TryGetProperty("assets", out var assets)) return null;
        foreach (var a in assets.EnumerateArray())
        {
            if (!string.Equals(a.GetProperty("name").GetString(), asset, StringComparison.OrdinalIgnoreCase)) continue;
            string url = a.GetProperty("browser_download_url").GetString() ?? "";
            // установщик принимается только с GitHub и только из своего репозитория
            if (!url.StartsWith($"https://github.com/{Repository}/releases/download/", StringComparison.OrdinalIgnoreCase)) return null;
            string? sha = a.TryGetProperty("digest", out var dg) && dg.GetString() is { } s && s.StartsWith("sha256:") ? s[7..] : null;
            string notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            return new UpdateInfo(version, tag, url, a.GetProperty("size").GetInt64(), sha, notes, asset);
        }
        return null;
    }

    /// <summary>Есть ли на GitHub версия новее текущей. Любая сетевая ошибка — «обновлений нет».</summary>
    public static async Task<UpdateInfo?> CheckAsync(Version current, CancellationToken ct)
    {
        try
        {
            return await LatestAsync(current, AssetName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    /// <summary>То же для любого файла релиза, но сетевая ошибка не скрывается: после нажатия кнопки её нужно показать.</summary>
    public static async Task<UpdateInfo?> LatestAsync(Version current, string asset, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        string json = await Http.GetStringAsync($"https://api.github.com/repos/{Repository}/releases/latest", cts.Token).ConfigureAwait(false);
        var info = ParseRelease(json, asset);
        return info is not null && info.Version > new Version(current.Major, current.Minor, Math.Max(0, current.Build)) ? info : null;
    }

    /// <param name="dir">Папка загрузки; у каждой программы своя, потому что прежние загрузки в ней стираются.</param>
    public static string InstallerPath(UpdateInfo info, string? dir = null) =>
        Path.Combine(dir ?? UpdateDir, $"{Path.GetFileNameWithoutExtension(info.Asset)}-{info.Version}{Path.GetExtension(info.Asset)}");

    /// <summary>Скачивает установщик и проверяет размер и контрольную сумму. Неполный или повреждённый файл не остаётся.</summary>
    public static async Task<string> DownloadAsync(UpdateInfo info, IProgress<OpProgress>? progress, CancellationToken ct, string? dir = null)
    {
        dir ??= UpdateDir;
        Directory.CreateDirectory(dir);
        string final = InstallerPath(info, dir), part = final + ".part";
        if (File.Exists(final) && await VerifyAsync(final, info, ct).ConfigureAwait(false)) return final;
        foreach (var old in Directory.GetFiles(dir))
            try { File.Delete(old); } catch (IOException) { /* занят */ } catch (UnauthorizedAccessException) { /* занят */ }
        try
        {
            using var resp = await Http.GetAsync(info.Url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
            {
                var buf = new byte[1 << 20];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    done += n;
                    progress?.Report(new OpProgress(info.Size > 0 ? Math.Min(1, (double)done / info.Size) : 0, $"Загрузка обновления {info.Version}"));
                }
            }
            if (!await VerifyAsync(part, info, ct).ConfigureAwait(false))
                throw new InvalidDataException("Скачанный установщик не прошёл проверку размера или контрольной суммы.");
            File.Move(part, final, true);
            return final;
        }
        catch
        {
            try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { /* не критично */ }
            throw;
        }
    }

    public static async Task<bool> VerifyAsync(string path, UpdateInfo info, CancellationToken ct)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != info.Size) return false;
        if (info.Sha256 is null) return true;
        await using var fs = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).Equals(info.Sha256, StringComparison.OrdinalIgnoreCase);
    }
}
