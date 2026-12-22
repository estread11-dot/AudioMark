using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace AudioMark.App;

/// <summary>
/// Файлы .amtrack в Проводнике: значок есть всегда, а открытие двойным щелчком — только если включено в настройках.
/// Пишется в раздел текущего пользователя, права администратора не нужны.
/// </summary>
[SupportedOSPlatform("windows")]
public static class TrackFileType
{
    public const string ProgId = "AudioMark.Track";

    /// <summary>Приводит записи Windows в соответствие с настройкой. True — что-то изменилось.</summary>
    /// <param name="classes">HKCU\Software\Classes — сюда пишем (в проверках — временный раздел).</param>
    /// <param name="merged">Что видит Проводник (HKCR): запись установщика «для всех» не перебивается без нужды.</param>
    /// <param name="exe">Программа, которая открывает файл.</param>
    /// <param name="icon">Файл значка.</param>
    /// <param name="open">Открывать ли файлы двойным щелчком.</param>
    public static bool Apply(RegistryKey classes, RegistryKey merged, string exe, string icon, bool open)
    {
        bool changed = false;
        if (Value(merged, ".amtrack") != ProgId)
        {
            Set(classes, ".amtrack", ProgId);
            changed = true;
        }
        // значок переписывается, только если прежний файл пропал (например, удалили папку программы)
        string? current = Value(merged, ProgId + @"\DefaultIcon");
        if (current is null || !File.Exists(current.Trim('"')))
        {
            if (!File.Exists(icon)) return changed;
            Set(classes, ProgId, "Отрезок AudioMark");
            Set(classes, ProgId + @"\DefaultIcon", icon);
            changed = true;
        }
        string wanted = $"\"{exe}\" \"%1\"";
        const string command = ProgId + @"\shell\open\command";
        if (open)
        {
            if (Value(merged, command) != wanted)
            {
                Set(classes, command, wanted);
                changed = true;
            }
        }
        else
        {
            using var shell = classes.OpenSubKey(ProgId + @"\shell");
            if (shell is not null)
            {
                classes.DeleteSubKeyTree(ProgId + @"\shell", false);
                changed = true;
            }
        }
        return changed;
    }

    /// <summary>То же для настоящих разделов реестра; значки в Проводнике обновляются сразу.</summary>
    public static void Apply(bool open)
    {
        try
        {
            using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
            if (Environment.ProcessPath is { } exe && Apply(classes, Registry.ClassesRoot, exe, Path.Combine(AppContext.BaseDirectory, "amtrack.ico"), open))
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
