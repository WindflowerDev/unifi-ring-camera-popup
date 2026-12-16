using System.Security.Cryptography;
using System.Text;

namespace CameraPopup;

// Tokens and keys, encrypted so only this Windows user on this PC can read them (DPAPI)
static class Secrets
{
    public const string HomeAssistantFile = "token.dat";
    public const string UniFiFile = "unifi-key.dat";

    public static string? Read(string file)
    {
        try
        {
            string p = Path.Combine(AppPaths.Data, file);
            if (!File.Exists(p)) return null;
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(p), null, DataProtectionScope.CurrentUser));
        }
        catch { return null; }
    }

    public static void Write(string file, string value)
    {
        string p = Path.Combine(AppPaths.Data, file);
        File.WriteAllBytes(p, ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Trim()), null, DataProtectionScope.CurrentUser));
    }

    public static void Delete(string file)
    {
        try { File.Delete(Path.Combine(AppPaths.Data, file)); } catch { }
    }

    public static bool Has(string file) => Read(file) != null;
}
