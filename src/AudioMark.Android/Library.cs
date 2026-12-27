using Android.Content;
using Android.Provider;
using AudioMark.Core;
using AUri = Android.Net.Uri;

namespace AudioMark.Mobile;

/// <summary>Отрезок в библиотеке телефона: описание из общего ядра и адрес звука в хранилище Android.</summary>
public sealed class MobileTrack
{
    public required TrackItem Item { get; init; }
    /// <summary>Документ со звуком; для защищённого файла — сам файл .amtrack.</summary>
    public required AUri Source { get; init; }
    public bool Protected { get; init; }
    public string Key => Source.ToString() ?? "";
}

/// <summary>Оформление: те же темы и цвета, что в AudioMark для Windows.</summary>
public sealed record Palette(string Key, string Title, bool Light, int Bg, int Panel, int PanelAlt, int InputBg, int Border, int Text, int TextDim, int Accent, int AccentText)
{
    private static int C(string hex) => Android.Graphics.Color.ParseColor(hex);

    public static readonly Palette[] All =
    [
        new("Claude", "Крем и терракота (светлая)", true, C("#FAF9F5"), C("#F0EEE6"), C("#E8E5DA"), C("#FFFFFF"), C("#D9D5C8"), C("#1F1E1D"), C("#6B6860"), C("#D97757"), C("#FFFFFF")),
        new("Coffee", "Кофе и терракота (тёмная)", false, C("#211712"), C("#2C2019"), C("#392A21"), C("#1A120E"), C("#54402F"), C("#F5E8D5"), C("#BBA58D"), C("#D9653A"), C("#FFF6EA")),
        new("Spruce", "Ель и янтарь (тёмная)", false, C("#10201A"), C("#172B24"), C("#1F392F"), C("#0B1713"), C("#30574A"), C("#ECF3E4"), C("#9BB6A5"), C("#D99A1C"), C("#1A1304")),
        new("Midnight", "Полночь и лаванда (тёмная)", false, C("#14131F"), C("#1C1B2B"), C("#262439"), C("#0E0D17"), C("#3A3756"), C("#ECEAF8"), C("#A7A3C4"), C("#8E7CF0"), C("#14131F")),
        new("Paper", "Бумага и чернила (светлая)", true, C("#F6F7F9"), C("#ECEEF2"), C("#E2E5EB"), C("#FFFFFF"), C("#CDD2DB"), C("#1B2230"), C("#5E6878"), C("#2F6FDE"), C("#FFFFFF")),
    ];

    public static Palette Find(string? key) => All.FirstOrDefault(p => p.Key == key) ?? All[0];
}

/// <summary>Настройки плеера (хранятся в памяти приложения).</summary>
public static class Prefs
{
    private static ISharedPreferences P(Context c) => c.GetSharedPreferences("audiomark-player", FileCreationMode.Private)!;

    public static string Theme(Context c) => P(c).GetString("theme", "Claude") ?? "Claude";
    public static void SetTheme(Context c, string key) => P(c).Edit()!.PutString("theme", key)!.Apply();
    public static float Speed(Context c) => P(c).GetFloat("speed", 1f);
    public static void SetSpeed(Context c, float v) => P(c).Edit()!.PutFloat("speed", v)!.Apply();
    public static bool AutoNext(Context c) => P(c).GetBoolean("autoNext", false);
    public static void SetAutoNext(Context c, bool v) => P(c).Edit()!.PutBoolean("autoNext", v)!.Apply();

    public static bool UpdateCheck(Context c) => P(c).GetBoolean("updateCheck", true);
    public static void SetUpdateCheck(Context c, bool v) => P(c).Edit()!.PutBoolean("updateCheck", v)!.Apply();
    public static long UpdateCheckedAt(Context c) => P(c).GetLong("updateCheckedAt", 0);
    public static void SetUpdateCheckedAt(Context c, long v) => P(c).Edit()!.PutLong("updateCheckedAt", v)!.Apply();

    /// <summary>Введённые пароли к файлам .amtrack (в закрытой памяти приложения, в резервные копии не попадают).</summary>
    public static string[] TrackPasswords(Context c) => (P(c).GetString("trackPasswords", "") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);

    public static void AddTrackPassword(Context c, string password)
    {
        Core.TrackPasswords.Set(Core.TrackPasswords.All.Append(password));
        P(c).Edit()!.PutString("trackPasswords", string.Join('\n', Core.TrackPasswords.All))!.Apply();
    }

    public static void ForgetTrackPasswords(Context c)
    {
        Core.TrackPasswords.Set([]);
        P(c).Edit()!.Remove("trackPasswords")!.Apply();
    }

    public static string CloudCode(Context c) => P(c).GetString("cloudCode", "") ?? "";
    public static void SetCloudCode(Context c, string v) => P(c).Edit()!.PutString("cloudCode", v)!.Apply();
    public static string CloudAddress(Context c) => P(c).GetString("cloudAddress", "") ?? "";
    public static void SetCloudAddress(Context c, string v) => P(c).Edit()!.PutString("cloudAddress", v)!.Apply();
    public static bool CloudAuto(Context c) => P(c).GetBoolean("cloudAuto", true);
    public static void SetCloudAuto(Context c, bool v) => P(c).Edit()!.PutBoolean("cloudAuto", v)!.Apply();

    /// <summary>Продолжать с того же места, где остановились.</summary>
    /// <summary>Вид кнопок плеера (см. Looks).</summary>
    public static string Look(Context c) => P(c).GetString("look", "classic") ?? "classic";
    public static void SetLook(Context c, string key) => P(c).Edit()!.PutString("look", key)!.Apply();
    public static bool Resume(Context c) => P(c).GetBoolean("resume", true);
    public static void SetResume(Context c, bool v) => P(c).Edit()!.PutBoolean("resume", v)!.Apply();
    public static string LastTrack(Context c) => P(c).GetString("lastTrack", "") ?? "";
    public static void SetLastTrack(Context c, string key) => P(c).Edit()!.PutString("lastTrack", key)!.Apply();

    private static ISharedPreferences Places(Context c) => c.GetSharedPreferences("audiomark-places", FileCreationMode.Private)!;

    /// <summary>Место остановки в отрезке, мс; 0 — слушать сначала.</summary>
    public static int Position(Context c, string key) => Places(c).GetInt(key, 0);

    public static void SetPosition(Context c, string key, int ms)
    {
        var edit = Places(c).Edit()!;
        if (ms > 0) edit.PutInt(key, ms); else edit.Remove(key);
        edit.Apply();
    }

    public static List<AUri> Folders(Context c) =>
        (P(c).GetString("folders", "") ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => AUri.Parse(s)!).ToList();

    public static void SetFolders(Context c, IEnumerable<AUri> folders) =>
        P(c).Edit()!.PutString("folders", string.Join("\n", folders.Select(f => f.ToString()).Distinct()))!.Apply();
}

/// <summary>
/// Поиск отрезков в папках, которые пользователь сам выбрал в системном окне Android.
/// Находит защищённые файлы .amtrack и пары «звук + TXT» (с VTT/SRT — со временем слов).
/// </summary>
public static class Library
{
    private static readonly string[] AudioExt = [".m4a", ".mp3", ".flac", ".wav"];

    private sealed record Doc(string Name, AUri Uri, long Modified);

    public static List<MobileTrack> Scan(Context ctx, out int skipped)
    {
        skipped = 0;
        var cr = ctx.ContentResolver!;
        var docs = new List<Doc>();
        foreach (var tree in Prefs.Folders(ctx))
        {
            try { Walk(cr, tree, DocumentsContract.GetTreeDocumentId(tree)!, docs, 0); }
            catch (Exception) { /* папка удалена или доступ отозван — пропускается */ }
        }
        // собственная папка приложения на общем накопителе (Android/data/…/files): туда можно копировать с компьютера по USB
        try { if (ctx.GetExternalFilesDir(null) is { } own) WalkFiles(own, docs, 0); }
        catch (Exception) { /* накопитель недоступен */ }
        var result = new List<MobileTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in docs.Where(d => d.Name.EndsWith(TrackPackage.Extension, StringComparison.OrdinalIgnoreCase)))
        {
            string stem = Path.GetFileNameWithoutExtension(d.Name);
            try
            {
                using var s = cr.OpenInputStream(d.Uri)!;
                var item = TrackLibrary.FromTrackJson(TrackPackage.ReadMeta(s), stem);
                if (item is null) { skipped++; continue; }
                item.AudioPath = d.Name;
                item.Modified = DateTimeOffset.FromUnixTimeMilliseconds(d.Modified).LocalDateTime;
                result.Add(new MobileTrack { Item = item, Source = d.Uri, Protected = true });
                seen.Add(stem);
            }
            catch (TrackLockedException)
            {
                result.Add(new MobileTrack { Item = TrackLibrary.LockedItem(d.Name, DateTimeOffset.FromUnixTimeMilliseconds(d.Modified).LocalDateTime), Source = d.Uri, Protected = true });
                seen.Add(stem);
            }
            catch (Exception) { skipped++; }
        }
        var texts = docs.Where(d => Path.GetExtension(d.Name).ToLowerInvariant() is ".txt" or ".vtt" or ".srt")
            .GroupBy(d => Path.GetFileNameWithoutExtension(d.Name), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        foreach (var d in docs.Where(d => AudioExt.Contains(Path.GetExtension(d.Name).ToLowerInvariant())))
        {
            string stem = Path.GetFileNameWithoutExtension(d.Name);
            if (seen.Contains(stem) || !texts.TryGetValue(stem, out var mates)) continue;
            var txt = mates.FirstOrDefault(m => m.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase));
            if (txt is null) continue; // звук без текстового файла AudioMark отрезком не считается
            try
            {
                var item = TrackLibrary.ParseTxt(ReadText(cr, txt.Uri), stem);
                item.AudioPath = d.Name;
                item.Modified = DateTimeOffset.FromUnixTimeMilliseconds(d.Modified).LocalDateTime;
                var sub = mates.FirstOrDefault(m => m.Name.EndsWith(".vtt", StringComparison.OrdinalIgnoreCase)) ?? mates.FirstOrDefault(m => m.Name.EndsWith(".srt", StringComparison.OrdinalIgnoreCase));
                if (sub is not null)
                    item.Cues = SubtitleParser.Parse(ReadText(cr, sub.Uri)).Select(c => new TrackCue(c.Start, c.End, c.Text, c.Words?.Select(w => new TrackWord(w.Time, w.Text)).ToList())).ToList();
                result.Add(new MobileTrack { Item = item, Source = d.Uri });
                seen.Add(stem);
            }
            catch (Exception) { skipped++; }
        }
        return ReleaseCalendar.Sorted(result, t => t.Item); // порядок списка — он же порядок «Играть подряд»
    }

    private static string ReadText(ContentResolver cr, AUri uri)
    {
        using var s = cr.OpenInputStream(uri)!;
        using var r = new StreamReader(s, System.Text.Encoding.UTF8, true);
        return r.ReadToEnd();
    }

    private static void WalkFiles(Java.IO.File dir, List<Doc> acc, int depth)
    {
        if (depth > 6) return;
        foreach (var f in dir.ListFiles() ?? [])
        {
            if (f.IsDirectory) WalkFiles(f, acc, depth + 1);
            else acc.Add(new Doc(f.Name, AUri.FromFile(f)!, f.LastModified()));
        }
    }

    private static void Walk(ContentResolver cr, AUri tree, string docId, List<Doc> acc, int depth)
    {
        if (depth > 6) return;
        var children = DocumentsContract.BuildChildDocumentsUriUsingTree(tree, docId)!;
        var folders = new List<string>();
        using (var c = cr.Query(children,
                   [DocumentsContract.Document.ColumnDocumentId, DocumentsContract.Document.ColumnDisplayName, DocumentsContract.Document.ColumnMimeType, DocumentsContract.Document.ColumnLastModified],
                   null, null, null))
        {
            while (c is not null && c.MoveToNext())
            {
                string id = c.GetString(0) ?? "", name = c.GetString(1) ?? "", mime = c.GetString(2) ?? "";
                if (mime == DocumentsContract.Document.MimeTypeDir) folders.Add(id);
                else acc.Add(new Doc(name, DocumentsContract.BuildDocumentUriUsingTree(tree, id)!, c.IsNull(3) ? 0 : c.GetLong(3)));
            }
        }
        foreach (var f in folders) Walk(cr, tree, f, acc, depth + 1);
    }
}
