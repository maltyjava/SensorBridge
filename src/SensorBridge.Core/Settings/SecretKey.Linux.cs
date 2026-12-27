using System.Security.Cryptography;

namespace SensorBridge.Core.Settings;

/// <summary>
/// The key secrets in settings.json are encrypted with, in its own file only this user can read. This keeps secrets
/// out of a copied or shared settings.json; unlike Windows DPAPI it doesn't protect against someone with the whole folder.
/// </summary>
internal static class SecretKey
{
    /// <summary>How secrets encrypted here start in settings.json.</summary>
    public const string Prefix = "aes:";

    /// <summary>Encrypted by Windows; only that Windows user can read it, so here the secret has to be re-entered.</summary>
    public const string OtherSystemPrefix = "dpapi:";

    private static readonly object Gate = new();
    private const int NonceSize = 12, TagSize = 16;
    private static string? _cachedPath;
    private static byte[]? _cachedKey;

    private static byte[] Load()
    {
        lock (Gate)
        {
            var path = Path.Combine(AppPaths.DataDirectory, "secret.key");
            if (_cachedPath == path && _cachedKey is { Length: 32 }) return _cachedKey;
            if (File.Exists(path) && File.ReadAllBytes(path) is { Length: 32 } existing)
            {
                _cachedPath = path;
                return _cachedKey = existing;
            }
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var key = RandomNumberGenerator.GetBytes(32);
            using var file = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Create, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            });
            file.Write(key);
            _cachedPath = path;
            return _cachedKey = key;
        }
    }

    public static byte[] Protect(byte[] plain)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(Load(), TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);
        return [.. nonce, .. tag, .. cipher];
    }

    public static byte[] Unprotect(byte[] data)
    {
        if (data.Length < NonceSize + TagSize) throw new CryptographicException("too short");
        var plain = new byte[data.Length - NonceSize - TagSize];
        using var aes = new AesGcm(Load(), TagSize);
        aes.Decrypt(data.AsSpan(0, NonceSize), data.AsSpan(NonceSize + TagSize), data.AsSpan(NonceSize, TagSize), plain);
        return plain;
    }
}
