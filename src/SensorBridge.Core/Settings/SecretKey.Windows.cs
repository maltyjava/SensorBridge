using System.Security.Cryptography;
using System.Text;

namespace SensorBridge.Core.Settings;

/// <summary>Secrets in settings.json are encrypted with Windows DPAPI for the current user.</summary>
internal static class SecretKey
{
    /// <summary>How secrets encrypted here start in settings.json.</summary>
    public const string Prefix = "dpapi:";

    /// <summary>Encrypted on Linux, with a key file Windows doesn't have, so here the secret has to be re-entered.</summary>
    public const string OtherSystemPrefix = "aes:";

    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("SensorBridge.v2");

    public static byte[] Protect(byte[] plain) => ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);

    public static byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser);
}
