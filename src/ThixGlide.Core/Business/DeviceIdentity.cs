using System.Security.Cryptography;
using ThixGlide.Core.Infrastructure;
using ThixGlide.Core.Models;

namespace ThixGlide.Core.Business;

/// <summary>
/// The key of this installation (ECDSA P-256): made at the first start, its private part kept protected on this computer (DPAPI / Keychain,
/// <see cref="SecretService"/>) and never sent anywhere. The public part and its fingerprint (SHA-256, hex) go to the other computers and the
/// cloud: a computer proves with a signature in every handshake that it is the one that was paired.
/// </summary>
public static class DeviceIdentity
{
    private const string SecretKey = "identity.p256";

    private static readonly object Gate = new();
    private static ECDsa? _key;
    private static string? _publicKey;
    private static string? _loadedFor;

    /// <summary>The public key (SubjectPublicKeyInfo, Base64).</summary>
    public static string PublicKey
    {
        get
        {
            EnsureLoaded();
            return _publicKey!;
        }
    }

    /// <summary>
    /// Linux: the key is here, but in a closed keyring (a computer that signs in without a password). Its public part is known from the record of this computer, so the
    /// pairings stay as they are; nothing can be signed until the keyring is open: <see cref="GlideEngine.Start"/> waits for it.
    /// </summary>
    public static bool IsLocked
    {
        get
        {
            EnsureLoaded();
            lock (Gate)
            {
                return _key is null;
            }
        }
    }

    internal static string KeyringLocked => T("Schlüsselbund gesperrt – zum Entsperren die App neu starten", "Keyring locked – restart the app to unlock it");

    /// <summary>The fingerprint of <see cref="PublicKey"/> (SHA-256, lower-case hex).</summary>
    public static string Fingerprint => FingerprintOf(PublicKey);

    /// <summary>The fingerprint of a public key (SHA-256 of its bytes, lower-case hex); empty for a key that is no Base64.</summary>
    public static string FingerprintOf(string publicKey)
    {
        try
        {
            return Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(publicKey)));
        }
        catch (FormatException)
        {
            return "";
        }
    }

    /// <summary>A fingerprint as people compare it: the first 16 hex digits in groups of four ("3f2a-91c0-…").</summary>
    public static string ShortFingerprint(string fingerprint) => fingerprint.Length < 16
        ? fingerprint
        : string.Join("-", Enumerable.Range(0, 4).Select(index => fingerprint.Substring(index * 4, 4))).ToUpperInvariant();

    /// <summary>Signs <paramref name="data"/> with the private key (IEEE P1363: r || s).</summary>
    public static byte[] Sign(ReadOnlySpan<byte> data)
    {
        EnsureLoaded();
        lock (Gate)
        {
            return (_key ?? throw new BusinessException(KeyringLocked)).SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
    }

    /// <summary>Checks a signature of another computer against its public key.</summary>
    public static bool Verify(string publicKey, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return key.KeySize == 256 && key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException)
        {
            return false;
        }
    }

    /// <summary>Tests and a new data folder start without a key.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            _key?.Dispose();
            _key = null;
            _publicKey = null;
        }
    }

    private static void EnsureLoaded()
    {
        lock (Gate)
        {
            // the key belongs to a data folder (tests and a second instance with THIXGLIDE_DATA_DIR are other computers)
            if (_key is not null && _loadedFor == AppPaths.DataDirectory)
            {
                return;
            }

            _key?.Dispose();
            _key = null;

            // Linux: a key in a closed keyring is not lost. Nothing asks for the password here and no other key is made: the pairings would start again
            if (SecretService.Has(SecretKey) && TokenStore.IsLocked(SecretKey) && ComputerService.Get(SettingsService.ComputerId) is { PublicKey: { Length: > 0 } known })
            {
                _publicKey = known;
                return;
            }

            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            if (SecretService.Read(SecretKey) is { } stored)
            {
                try
                {
                    key.ImportPkcs8PrivateKey(Convert.FromBase64String(stored), out _);
                }
                catch (Exception exception) when (exception is FormatException or CryptographicException)
                {
                    Log.Warning($"The key of this computer could not be read ({exception.Message}); a new one is made – the pairings start again");
                    key.Dispose();
                    key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                    SecretService.Save(SecretKey, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
                }
            }
            else
            {
                SecretService.Save(SecretKey, Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
                Log.Info("A key for this computer was made");
            }

            _key = key;
            _loadedFor = AppPaths.DataDirectory;
            _publicKey = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        }
    }
}
