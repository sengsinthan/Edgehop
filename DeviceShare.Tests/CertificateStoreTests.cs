using DeviceShare.Security;

namespace DeviceShare.Tests;

public sealed class CertificateStoreTests : IDisposable
{
    private readonly TempDirectory _dir = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void FirstRun_CreatesCertificateWithPrivateKey()
    {
        using var store = CertificateStore.LoadOrCreate(_dir.Path, "TEST-PC");

        Assert.True(File.Exists(_dir.File("device.pfx")));
        Assert.True(File.Exists(_dir.File("device.key")));
        Assert.True(store.Certificate.HasPrivateKey);
        Assert.Equal("CN=TEST-PC", store.Certificate.Subject);
        Assert.True(store.Certificate.NotAfter > DateTime.Now.AddYears(9));
    }

    [Fact]
    public void Fingerprint_IsSha256Hex()
    {
        using var store = CertificateStore.LoadOrCreate(_dir.Path, "TEST-PC");

        Assert.Matches("^[0-9A-F]{64}$", store.Fingerprint);
        Assert.Matches("^[0-9A-F]{4}(-[0-9A-F]{4}){3}$", store.ShortFingerprint);
        Assert.StartsWith(store.ShortFingerprint.Replace("-", ""), store.Fingerprint);
    }

    [Fact]
    public void SecondRun_LoadsSameCertificate()
    {
        string first;
        using (var store = CertificateStore.LoadOrCreate(_dir.Path, "TEST-PC"))
            first = store.Fingerprint;

        using var reloaded = CertificateStore.LoadOrCreate(_dir.Path, "TEST-PC");

        Assert.Equal(first, reloaded.Fingerprint);
        Assert.True(reloaded.Certificate.HasPrivateKey);
    }

    [Fact]
    public void UnreadableKeyFile_CreatesNewIdentity()
    {
        string first;
        using (var store = CertificateStore.LoadOrCreate(_dir.Path, "TEST-PC"))
            first = store.Fingerprint;
        File.WriteAllBytes(_dir.File("device.key"), [1, 2, 3, 4]);

        using var replaced = CertificateStore.LoadOrCreate(_dir.Path, "TEST-PC");

        Assert.NotEqual(first, replaced.Fingerprint);
        Assert.True(replaced.Certificate.HasPrivateKey);
        Assert.True(File.Exists(_dir.File("device.pfx.bad")));
    }

    [Fact]
    public void SubjectWithSpecialCharacters_IsAccepted()
    {
        using var store = CertificateStore.LoadOrCreate(_dir.Path, "Bob's PC, \"Office\"");

        Assert.True(store.Certificate.HasPrivateKey);
    }
}
