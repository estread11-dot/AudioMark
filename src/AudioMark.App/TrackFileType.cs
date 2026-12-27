using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace AudioMark.App;

/// <summary>
/// Файлы .amtrack в Проводнике. Значок есть всегда. Двойной щелчок открывает файл в редакторе, если он есть на
/// компьютере, иначе — в плеере; вторая программа остаётся в меню правой кнопки. Редактор и плеер ведут каждый
/// свою запись («edit» и «open»), поэтому друг другу не мешают.
/// Пишется в раздел текущего пользователя, права администратора не нужны.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TrackFileType
{
    public const string ProgId = "AudioMark.Track";
    /// <summary>При смене рисунка меняется и имя файла: иначе Проводник показывал бы прежний значок из своего кеша.</summary>
    public const string IconFile = "amtrack-3.ico";
    private const string Shell = ProgId + @"\shell";

    /// <summary>Записи плеера. True — что-то изменилось.</summary>
    /// <param name="classes">HKCU\Software\Classes — сюда пишем (в проверках — временный раздел).</param>
    /// <param name="merged">Что видит Проводник (HKCR): запись установщика «для всех» не перебивается без нужды.</param>
    /// <param name="exe">Программа, которая открывает файл.</param>
    /// <param name="icon">Файл значка.</param>
    /// <param name="open">Открывать ли файлы в этой программе.</param>
    public static bool ApplyPlayer(RegistryKey classes, RegistryKey merged, string exe, string icon, bool open) =>
        SetIcon(classes, merged, icon) | SetVerb(classes, merged, "open", "Прослушать в AudioMark Плеере", exe, open, true);

    /// <summary>Записи редактора: он становится программой для двойного щелчка.</summary>
    /// <param name="own">false — не перехватывать файлы у другой, рабочей копии редактора (запуск из папки сборки).</param>
    public static bool ApplyEditor(RegistryKey classes, RegistryKey merged, string exe, string icon, bool open, bool own)
    {
        bool changed = SetIcon(classes, merged, icon) | SetVerb(classes, merged, "edit", "Изменить в AudioMark", exe, open, own);
        if (open && Value(merged, Shell) != "edit")
        {
            Set(classes, Shell, "edit");
            changed = true;
        }
        else if (!open && Value(classes, Shell) == "edit")
        {
            using (var key = classes.OpenSubKey(Shell, true)) key?.DeleteValue("", false);
            DropEmptyShell(classes);
            changed = true;
        }
        return changed;
    }

    private static bool SetIcon(RegistryKey classes, RegistryKey merged, string icon)
    {
        bool changed = false;
        if (Value(merged, ".amtrack") != ProgId)
        {
            Set(classes, ".amtrack", ProgId);
            changed = true;
        }
        // значок переписывается, если прежний файл пропал (удалили папку программы) или рисунок с тех пор обновился
        string? current = Value(merged, ProgId + @"\DefaultIcon")?.Trim('"');
        if ((current is null || !File.Exists(current) || !Path.GetFileName(current).Equals(Path.GetFileName(icon), StringComparison.OrdinalIgnoreCase)) && File.Exists(icon))
        {
            Set(classes, ProgId, "Отрезок AudioMark");
            Set(classes, ProgId + @"\DefaultIcon", icon);
            changed = true;
        }
        return changed;
    }

    private static bool SetVerb(RegistryKey classes, RegistryKey merged, string verb, string title, string exe, bool on, bool own)
    {
        string path = Shell + "\\" + verb, command = path + @"\command", wanted = $"\"{exe}\" \"%1\"";
        if (on)
        {
            string? current = Value(merged, command);
            if (current == wanted && Value(merged, path) == title) return false;
            if (!own && current is not null && current != wanted && File.Exists(current.Split('"') is { Length: > 1 } parts ? parts[1] : current)) return false;
            Set(classes, path, title);
            Set(classes, command, wanted);
            return true;
        }
        using (var key = classes.OpenSubKey(path)) if (key is null) return false;
        classes.DeleteSubKeyTree(path, false);
        DropEmptyShell(classes);
        return true;
    }

    private static void DropEmptyShell(RegistryKey classes)
    {
        using (var shell = classes.OpenSubKey(Shell)) if (shell is null || shell.SubKeyCount > 0 || shell.ValueCount > 0) return;
        classes.DeleteSubKey(Shell, false);
    }

    public static void ApplyPlayer(bool open) => ApplyReal((c, m, exe, icon) => ApplyPlayer(c, m, exe, icon, open));

    public static void ApplyEditor(bool open, bool own) => ApplyReal((c, m, exe, icon) => ApplyEditor(c, m, exe, icon, open, own));

    /// <summary>То же для настоящих разделов реестра; значки в Проводнике обновляются сразу.</summary>
    private static void ApplyReal(Func<RegistryKey, RegistryKey, string, string, bool> apply)
    {
        try
        {
            using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
            if (Environment.ProcessPath is { } exe && apply(classes, Registry.ClassesRoot, exe, Path.Combine(AppContext.BaseDirectory, IconFile)))
                SHChangeNotify(0x08000000 /* изменились связи файлов */, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { /* значок не критичен */ }
    }

    private static string? Value(RegistryKey root, string path)
    {
        using var key = root.OpenSubKey(path);
        return key?.GetValue(null) as string;
    }

    private static void Set(RegistryKey root, string path, string value)
    {
        using var key = root.CreateSubKey(path);
        key.SetValue(null, value);
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
