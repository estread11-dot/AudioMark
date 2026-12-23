using System.Security.Cryptography;
using System.Text;

namespace AudioMark.App;

/// <summary>Хранение паролей в настройках: зашифрованы средствами Windows (DPAPI), прочесть их может только этот пользователь на этом компьютере.</summary>
public static class Secret
{
    public static string Protect(string text) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), null, DataProtectionScope.CurrentUser));

    /// <summary>Возвращает null, если настройки перенесены с другого компьютера или испорчены.</summary>
    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored), null, DataProtectionScope.CurrentUser)); }
        catch (Exception ex) when (ex is CryptographicException or FormatException) { return null; }
    }
}
