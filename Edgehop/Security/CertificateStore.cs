using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Edgehop.Logging;

namespace Edgehop.Security;

/// <summary>
/// The device's TLS identity: a self-signed ECDSA P-256 certificate stored as a PFX whose random
/// password is protected with DPAPI (current user). Peers pin its SHA-256 fingerprint at pairing.
/// </summary>
public sealed class CertificateStore : IDisposable
{
    private const string PfxFileName = "device.pfx";
    private const string PasswordFileName = "device.key";
    // Keeps the app's former name: changing it makes every existing device.key unreadable, which means
    // a new certificate and pairing every computer again.
    private static readonly byte[] DpapiEntropy = "DeviceShare.device.pfx"u8.ToArray();

    private CertificateStore(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = GetFingerprint(certificate);
    }

    public X509Certificate2 Certificate { get; }

    /// <summary>SHA-256 of the certificate DER, uppercase hex (64 chars).</summary>
    public string Fingerprint { get; }

    /// <summary>First 16 hex chars in groups of 4, for display only.</summary>
    public string ShortFingerprint =>
        string.Join('-', Enumerable.Range(0, 4).Select(i => Fingerprint.Substring(i * 4, 4)));

    public static string GetFingerprint(X509Certificate certificate) =>
        Convert.ToHexString(certificate.GetCertHash(HashAlgorithmName.SHA256));

    /// <summary>
    /// Loads the device certificate, or creates one on first run. If the stored files can't be read
    /// (e.g. copied from another user, so DPAPI fails) they are moved aside and a new identity is
    /// created; previously paired peers then have to pair again.
    /// </summary>
    public static CertificateStore LoadOrCreate(string directory, string subjectName)
    {
        Directory.CreateDirectory(directory);
        var pfxPath = Path.Combine(directory, PfxFileName);
        var passwordPath = Path.Combine(directory, PasswordFileName);

        if (File.Exists(pfxPath) && File.Exists(passwordPath))
        {
            try
            {
                var store = new CertificateStore(Load(pfxPath, passwordPath));
                Log.Info($"Loaded device certificate {store.Fingerprint}");
                return store;
            }
            catch (CryptographicException ex)
            {
                Log.Warn("Device certificate could not be loaded; creating a new identity.", ex);
                File.Move(pfxPath, pfxPath + ".bad", overwrite: true);
                File.Move(passwordPath, passwordPath + ".bad", overwrite: true);
            }
        }

        Create(pfxPath, passwordPath, subjectName);
        var created = new CertificateStore(Load(pfxPath, passwordPath));
        Log.Info($"Created device certificate {created.Fingerprint}");
        return created;
    }

    public void Dispose() => Certificate.Dispose();

    private static void Create(string pfxPath, string passwordPath, string subjectName)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var subject = new X500DistinguishedNameBuilder();
        subject.AddCommonName(subjectName);

        var request = new CertificateRequest(subject.Build(), key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], // server + client auth
            false));

        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));

        var password = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var protectedPassword = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(password), DpapiEntropy, DataProtectionScope.CurrentUser);

        File.WriteAllBytes(pfxPath, certificate.Export(X509ContentType.Pkcs12, password));
        File.WriteAllBytes(passwordPath, protectedPassword);
    }

    /// <summary>
    /// Always load from the PFX, never use the in-memory cert from CreateSelfSigned: SChannel
    /// cannot use ephemeral keys. No PersistKeySet, so no key files accumulate in the user profile.
    /// </summary>
    private static X509Certificate2 Load(string pfxPath, string passwordPath)
    {
        var password = Encoding.UTF8.GetString(
            ProtectedData.Unprotect(File.ReadAllBytes(passwordPath), DpapiEntropy, DataProtectionScope.CurrentUser));

        var certificate = X509CertificateLoader.LoadPkcs12FromFile(pfxPath, password, X509KeyStorageFlags.UserKeySet);
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new CryptographicException("Device certificate has no private key.");
        }

        return certificate;
    }
}
