using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace iBridge.Protocol.Security;

public static class PairingCrypto
{
    public static X509Certificate2 CreateOrLoadDeviceIdentity(string pfxPath, string commonName = "iBridge-Windows")
    {
        var dir = Path.GetDirectoryName(pfxPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var keyMaterialPath = pfxPath + ".pwd.bin";

        if (File.Exists(pfxPath) && File.Exists(keyMaterialPath))
        {
            var password = UnprotectSecretString(File.ReadAllBytes(keyMaterialPath));
            return X509CertificateLoader.LoadPkcs12FromFile(
                pfxPath,
                password,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
        }

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(
            $"CN={commonName}, O=iBridge",
            ecdsa,
            HashAlgorithmName.SHA256);

        req.CertificateExtensions.Add(
            new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension(
                new OidCollection
                {
                    new Oid("1.3.6.1.5.5.7.3.1"), // Server Authentication
                    new Oid("1.3.6.1.5.5.7.3.2")  // Client Authentication
                },
                false));

        var now = DateTimeOffset.UtcNow;
        using var transient = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(5));
        var randomPwd = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var pfxBytes = transient.Export(X509ContentType.Pfx, randomPwd);

        File.WriteAllBytes(pfxPath, pfxBytes);
        File.WriteAllBytes(keyMaterialPath, ProtectSecretString(randomPwd));

        return X509CertificateLoader.LoadPkcs12(
            pfxBytes,
            randomPwd,
            X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }

    public static string ComputeSpkiSha256(X509Certificate2 certificate)
    {
        var spki = certificate.PublicKey.ExportSubjectPublicKeyInfo();
        var hash = SHA256.HashData(spki);
        return Convert.ToHexStringLower(hash);
    }

    public static string GenerateSixDigitPin()
    {
        var value = RandomNumberGenerator.GetInt32(0, 1_000_000);
        return value.ToString("D6");
    }

    public static byte[] DerivePairingKey(string pin, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce)
    {
        var pinBytes = Encoding.UTF8.GetBytes(pin);
        var ikm = new byte[pinBytes.Length + clientNonce.Length + serverNonce.Length];
        pinBytes.CopyTo(ikm, 0);
        clientNonce.CopyTo(ikm.AsSpan(pinBytes.Length));
        serverNonce.CopyTo(ikm.AsSpan(pinBytes.Length + clientNonce.Length));

        var info = Encoding.UTF8.GetBytes("ibridge-pair-v1");
        var salt = Encoding.UTF8.GetBytes("IBP1-HKDF-SALT");
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, 32, salt, info);
    }

    public static byte[] ComputePairingProof(
        ReadOnlySpan<byte> pairingKey,
        string roleLabel,
        string firstFingerprintHex,
        string secondFingerprintHex)
    {
        var data = Encoding.UTF8.GetBytes($"{roleLabel}|{firstFingerprintHex.ToLowerInvariant()}|{secondFingerprintHex.ToLowerInvariant()}");
        return HMACSHA256.HashData(pairingKey, data);
    }

    public static bool VerifyPairingProof(
        ReadOnlySpan<byte> pairingKey,
        string roleLabel,
        string firstFingerprintHex,
        string secondFingerprintHex,
        ReadOnlySpan<byte> candidateProof)
    {
        var expected = ComputePairingProof(pairingKey, roleLabel, firstFingerprintHex, secondFingerprintHex);
        return CryptographicOperations.FixedTimeEquals(expected, candidateProof);
    }

    public static byte[] ProtectSecretString(string secret)
    {
        var raw = Encoding.UTF8.GetBytes(secret);
        if (OperatingSystem.IsWindows())
        {
            return ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
        }
        return raw;
    }

    public static string UnprotectSecretString(byte[] protectedBytes)
    {
        if (OperatingSystem.IsWindows())
        {
            var plain = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        return Encoding.UTF8.GetString(protectedBytes);
    }
}
