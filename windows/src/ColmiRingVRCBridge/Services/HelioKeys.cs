using System.IO;
using System.Security.Cryptography;

namespace ColmiRingVRCBridge.Services;

internal sealed class HelioKeyException(string message) : Exception(message);

internal static class HelioKeys
{
    private static string KeyFile(ulong address) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ColmiRingVRCBridge", "HelioKeys", $"{address:X12}.key");

    internal static bool Has(ulong address) => File.Exists(KeyFile(address));

    internal static byte[] Load(ulong address)
    {
        try
        {
            var key = ProtectedData.Unprotect(File.ReadAllBytes(KeyFile(address)), null, DataProtectionScope.CurrentUser);
            if (key.Length == 16) return key;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException) { }
        throw new HelioKeyException("Helio AuthKey を読み込めません。リングを選択して再入力してください。");
    }

    internal static void Save(ulong address, byte[] key)
    {
        var path = KeyFile(address);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
