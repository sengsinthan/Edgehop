using System.Security.Cryptography;
using System.Text;
using Edgehop.Update;

namespace Edgehop.Tests;

/// <summary>Update check (Phase 7): versions, GitHub's release JSON, the repository override and the size cap.</summary>
public sealed class UpdateCheckerTests
{
    private const string Repo = "owner/repo";

    // ---- Versions ----

    [Theory]
    [InlineData("v1.2.3", "1.2.3")]
    [InlineData("v0.0.1", "0.0.1")]
    [InlineData("v10.20.30", "10.20.30")]
    [InlineData("1.2.3", null)]        // no "v"
    [InlineData("v1.2", null)]
    [InlineData("v1.2.3.4", null)]
    [InlineData("v1.2.3-beta", null)]  // pre-release tags are never offered
    [InlineData("v1.2.3\n", null)]
    [InlineData("v1.٢.3", null)]       // Arabic-Indic digit
    [InlineData("v1.2.9999999999", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void ParseTag_AcceptsOnlyVxyz(string? tag, string? expected)
    {
        Assert.Equal(expected, UpdateChecker.ParseTag(tag)?.ToString());
    }

    [Theory]
    [InlineData("1.1.0+8bfae118d353a76cffb21e0dd970e17e02c67f3c", "1.1.0")]
    [InlineData("1.1.0", "1.1.0")]
    [InlineData("1.1.0-dev+abc", null)]
    [InlineData("1.1", null)]
    [InlineData("1.0.0.0", null)]
    [InlineData(null, null)]
    public void ParseAppVersion_DropsTheCommitSuffix(string? informational, string? expected)
    {
        Assert.Equal(expected, UpdateChecker.ParseAppVersion(informational)?.ToString());
    }

    [Theory]
    [InlineData("1.2.0", "1.1.0", null, true)]
    [InlineData("1.10.0", "1.9.0", null, true)]    // numeric, not text, comparison
    [InlineData("1.1.0", "1.1.0", null, false)]    // same version
    [InlineData("1.0.9", "1.1.0", null, false)]    // never a downgrade
    [InlineData("1.2.0", "1.1.0", "1.2.0", false)] // skipped
    [InlineData("1.3.0", "1.1.0", "1.2.0", true)]  // a newer one than the skipped one
    public void ShouldOffer_NewerAndNotSkipped(string release, string current, string? skipped, bool expected)
    {
        var info = new ReleaseInfo(Version.Parse(release), new Uri("https://github.com/owner/repo/releases/tag/v" + release));

        Assert.Equal(expected, UpdateChecker.ShouldOffer(info, Version.Parse(current), skipped));
    }

    [Theory]
    [InlineData("1.0.0", "1.1.0", true)]
    [InlineData("1.1.0", "1.1.0", false)]
    [InlineData("1.2.0", "1.1.0", false)] // went back to an older version by hand
    [InlineData(null, "1.1.0", false)]    // first run, or an upgrade from before 1.2: nothing to say
    [InlineData("garbage", "1.1.0", false)]
    public void IsUpgrade_OnlyWhenTheLastVersionIsKnownAndOlder(string? last, string current, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsUpgrade(last, Version.Parse(current)));
    }

    // ---- GitHub's "latest release" JSON ----

    [Fact]
    public void ParseRelease_ReadsTheTag_AndBuildsThePageLinkItself()
    {
        var json = """
            {
              "tag_name": "v1.2.0",
              "name": "Edgehop 1.2.0",
              "html_url": "https://evil.example/phish",
              "draft": false,
              "prerelease": false,
              "assets": [ { "name": "Edgehop-Setup-1.2.0.exe", "size": 55605992 } ]
            }
            """;

        var release = UpdateChecker.ParseRelease(Encoding.UTF8.GetBytes(json), Repo);

        Assert.NotNull(release);
        Assert.Equal(new Version(1, 2, 0), release.Version);
        Assert.Equal("1.2.0", release.DisplayVersion);
        Assert.Equal("https://github.com/owner/repo/releases/tag/v1.2.0", release.Page.AbsoluteUri);
    }

    [Theory]
    [InlineData("""{ "tag_name": "v1.2.0", "draft": true }""")]
    [InlineData("""{ "tag_name": "v1.2.0", "prerelease": true }""")]
    [InlineData("""{ "tag_name": "1.2.0" }""")]
    [InlineData("""{ "tag_name": 120 }""")]
    [InlineData("""{ "tag_name": null }""")]
    [InlineData("""{ "name": "no tag" }""")]
    [InlineData("""{ "message": "Not Found", "documentation_url": "https://docs.github.com" }""")]
    [InlineData("""[ { "tag_name": "v1.2.0" } ]""")]
    [InlineData("\"v1.2.0\"")]
    [InlineData("{ \"tag_name\": \"v1.2.0\"")] // cut off
    [InlineData("<html>proxy login</html>")]
    [InlineData("")]
    public void ParseRelease_RejectsAnythingButAPublishedRelease(string json)
    {
        Assert.Null(UpdateChecker.ParseRelease(Encoding.UTF8.GetBytes(json), Repo));
    }

    // ---- Repository ----

    [Theory]
    [InlineData(null, UpdateChecker.DefaultRepository)]
    [InlineData("", UpdateChecker.DefaultRepository)]
    [InlineData("someone/Edgehop-fork", "someone/Edgehop-fork")]
    [InlineData("some-one/my.repo_2", "some-one/my.repo_2")]
    [InlineData("someone", UpdateChecker.DefaultRepository)]
    [InlineData("someone/repo/extra", UpdateChecker.DefaultRepository)]
    [InlineData("someone/..", UpdateChecker.DefaultRepository)]
    [InlineData("someone/.", UpdateChecker.DefaultRepository)]
    [InlineData("some one/repo", UpdateChecker.DefaultRepository)]
    [InlineData("someone/repo?x=1", UpdateChecker.DefaultRepository)]
    [InlineData("someone/repo\n", UpdateChecker.DefaultRepository)]
    public void ResolveRepository_UsesAValidOverrideOnly(string? value, string expected)
    {
        Assert.Equal(expected, UpdateChecker.ResolveRepository(value));
    }

    [Fact]
    public void LatestReleaseUri_IsGitHubsApi()
    {
        Assert.Equal("https://api.github.com/repos/owner/repo/releases/latest", UpdateChecker.LatestReleaseUri(Repo).AbsoluteUri);
    }

    // ---- Release files (Phase 8) ----

    private static ReleaseInfo Release(params ReleaseAsset[] assets) =>
        new(new Version(1, 2, 0), new Uri("https://github.com/owner/repo/releases/tag/v1.2.0")) { Assets = assets };

    private static readonly ReleaseAsset[] AllFiles =
    [
        new("Edgehop-Setup-1.2.0.exe", 55_605_992),
        new("Edgehop-1.2.0-win-x64.zip", 75_042_752),
        new("SHA256SUMS.txt", 182),
        new("SHA256SUMS.txt.sig", 64),
    ];

    [Fact]
    public void ParseRelease_ReadsAssetNamesAndSizes_SkippingMalformedOnes()
    {
        var json = """
            { "tag_name": "v1.2.0", "assets": [
                { "name": "Edgehop-Setup-1.2.0.exe", "size": 55605992, "browser_download_url": "https://evil.example/x.exe" },
                { "name": "no size" },
                { "name": 5, "size": 1 },
                "not an object",
                { "name": "SHA256SUMS.txt", "size": 182 } ] }
            """;

        var release = UpdateChecker.ParseRelease(Encoding.UTF8.GetBytes(json), Repo)!;

        Assert.Equal([new ReleaseAsset("Edgehop-Setup-1.2.0.exe", 55605992), new ReleaseAsset("SHA256SUMS.txt", 182)], release.Assets);
    }

    [Fact]
    public void FindInstallFiles_AllThere_BuildsGitHubDownloadUrls()
    {
        var files = UpdateChecker.FindInstallFiles(Release(AllFiles), Repo);

        Assert.NotNull(files);
        Assert.Equal("https://github.com/owner/repo/releases/download/v1.2.0/Edgehop-Setup-1.2.0.exe", files.Setup.Url.AbsoluteUri);
        Assert.Equal(55_605_992, files.Setup.Size);
        Assert.Equal("https://github.com/owner/repo/releases/download/v1.2.0/SHA256SUMS.txt", files.Checksums.Url.AbsoluteUri);
        Assert.Equal("https://github.com/owner/repo/releases/download/v1.2.0/SHA256SUMS.txt.sig", files.Signature.Url.AbsoluteUri);
    }

    private const string Setup = "Edgehop-Setup-1.2.0.exe";

    private static ReleaseAsset[] Without(string name) => AllFiles.Where(a => a.Name != name).ToArray();

    private static ReleaseAsset[] Replace(string name, ReleaseAsset replacement) => [.. Without(name), replacement];

    public static TheoryData<ReleaseAsset[]> IncompleteReleases() => new()
    {
        Without("SHA256SUMS.txt.sig"),                                       // unsigned (like 1.1.0)
        Without("SHA256SUMS.txt"),
        Without(Setup),
        Replace(Setup, new("Edgehop-Setup-1.1.0.exe", 1000)),                // another version's setup
        Replace(Setup, new(Setup, 0)),
        Replace(Setup, new(Setup, 201L * 1024 * 1024)),
        Replace("SHA256SUMS.txt.sig", new("SHA256SUMS.txt.sig", 72)),        // not a P1363 signature
        Replace("SHA256SUMS.txt", new("SHA256SUMS.txt", 65 * 1024)),
        Replace("Edgehop-1.2.0-win-x64.zip", new("SHA256SUMS.txt", 182)),    // listed twice
    };

    [Theory]
    [MemberData(nameof(IncompleteReleases))]
    public void FindInstallFiles_MissingOrImplausibleFile_IsNull(ReleaseAsset[] assets)
    {
        Assert.Null(UpdateChecker.FindInstallFiles(Release(assets), Repo));
    }

    // ---- SHA256SUMS.txt ----

    private const string HashA = "82fe2957a5342a7705788636a4bc01c51cfebddd104dc0486324be5873b5abbe";
    private const string HashB = "d1d5da3121c853ba23c2d8f90f5bae547cd57b3aada3fe81b7651842246b5df0";

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void ParseChecksums_ReadsSha256sumFormat(string newline)
    {
        var text = $"{HashA}  Edgehop-1.2.0-win-x64.zip{newline}{HashB.ToUpperInvariant()} *Edgehop-Setup-1.2.0.exe{newline}{newline}";

        var sums = UpdateChecker.ParseChecksums(Encoding.UTF8.GetBytes(text));

        Assert.NotNull(sums);
        Assert.Equal(2, sums.Count);
        Assert.Equal(HashA, sums["Edgehop-1.2.0-win-x64.zip"]);
        Assert.Equal(HashB, sums["Edgehop-Setup-1.2.0.exe"]); // lowercased
    }

    [Theory]
    [InlineData($"{HashA}  a.exe\n{HashB}  a.exe\n")]   // a name twice
    [InlineData($"{HashA} a.exe\n")]                     // one space
    [InlineData($"{HashA}  \n")]                         // no name
    [InlineData("abc  a.exe\n")]                         // short hash
    [InlineData($"{HashA}  ..\\a.exe\n")]                // a path
    [InlineData($"{HashA}  dir/a.exe\n")]
    [InlineData($"{HashA}  a.exe\nnot a checksum line\n")]
    public void ParseChecksums_RejectsMalformedLists(string text)
    {
        Assert.Null(UpdateChecker.ParseChecksums(Encoding.UTF8.GetBytes(text)));
    }

    [Fact]
    public void ParseChecksums_RejectsInvalidUtf8()
    {
        Assert.Null(UpdateChecker.ParseChecksums([.. Encoding.ASCII.GetBytes(HashA + "  a"), 0xFF, 0xFE, (byte)'\n']));
    }

    [Fact]
    public void HashMatches_ComparesWithTheListedHash()
    {
        var sums = new Dictionary<string, string> { ["a.exe"] = HashA };

        Assert.True(UpdateChecker.HashMatches(sums, "a.exe", Convert.FromHexString(HashA)));
        Assert.False(UpdateChecker.HashMatches(sums, "a.exe", Convert.FromHexString(HashB)));
        Assert.False(UpdateChecker.HashMatches(sums, "b.exe", Convert.FromHexString(HashA)));
    }

    // ---- Signature ----

    private static (string PublicKey, ECDsa Key) NewKey(ECCurve? curve = null)
    {
        var key = ECDsa.Create(curve ?? ECCurve.NamedCurves.nistP256);
        return (Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()), key);
    }

    [Fact]
    public void VerifySignature_AcceptsOnlyTheKeysSignatureOfTheseBytes()
    {
        var (publicKey, key) = NewKey();
        using var _ = key;
        var data = Encoding.UTF8.GetBytes($"{HashB}  Edgehop-Setup-1.2.0.exe\n");
        var signature = key.SignData(data, HashAlgorithmName.SHA256); // what update-signing.cs writes

        Assert.Equal(UpdateChecker.SignatureBytes, signature.Length);
        Assert.True(UpdateChecker.VerifySignature(data, signature, publicKey));

        var changedData = (byte[])data.Clone();
        changedData[0] ^= 1;
        Assert.False(UpdateChecker.VerifySignature(changedData, signature, publicKey));

        var changedSignature = (byte[])signature.Clone();
        changedSignature[10] ^= 1;
        Assert.False(UpdateChecker.VerifySignature(data, changedSignature, publicKey));

        var (otherPublicKey, other) = NewKey();
        using var __ = other;
        Assert.False(UpdateChecker.VerifySignature(data, signature, otherPublicKey));

        Assert.False(UpdateChecker.VerifySignature(data, [], publicKey));
        Assert.False(UpdateChecker.VerifySignature([], signature, publicKey));
        Assert.False(UpdateChecker.VerifySignature(data, signature, "not base64!"));
        Assert.False(UpdateChecker.VerifySignature(data, signature, Convert.ToBase64String([1, 2, 3])));
    }

    [Fact]
    public void VerifySignature_RejectsKeysOfAnotherSize()
    {
        var (publicKey, key) = NewKey(ECCurve.NamedCurves.nistP384);
        using var _ = key;
        var data = "x"u8.ToArray();

        Assert.False(UpdateChecker.VerifySignature(data, key.SignData(data, HashAlgorithmName.SHA256)[..64], publicKey));
    }

    [Fact]
    public void UpdateKey_IsEitherUnsetOrAValidP256Key()
    {
        if (UpdateKey.PublicKey is not { } publicKey)
            return; // not created yet: one-click install stays off

        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        Assert.Equal(256, key.KeySize);
    }

    // ---- Installing ----

    [Theory]
    [InlineData(@"C:\Users\x\AppData\Local\Programs\Edgehop\Edgehop.exe", @"C:\Users\x\AppData\Local\Programs\Edgehop\", true)]
    [InlineData(@"C:\Users\x\AppData\Local\Programs\Edgehop\Edgehop.exe", @"c:\users\x\appdata\local\programs\edgehop", true)]
    [InlineData(@"C:\Users\x\Downloads\Edgehop-1.1.0-win-x64\Edgehop.exe", @"C:\Users\x\AppData\Local\Programs\Edgehop\", false)]
    [InlineData(@"C:\Users\x\AppData\Local\Programs\Edgehop\sub\Edgehop.exe", @"C:\Users\x\AppData\Local\Programs\Edgehop\", false)]
    [InlineData(@"C:\Users\x\AppData\Local\Programs\Edgehop\Edgehop.exe", null, false)] // not installed
    [InlineData(null, @"C:\Users\x\AppData\Local\Programs\Edgehop\", false)]
    public void IsInstalledCopy_OnlyForTheInstallFolder(string? exe, string? installLocation, bool expected)
    {
        Assert.Equal(expected, UpdateChecker.IsInstalledCopy(exe, installLocation));
    }

    [Fact]
    public void SetupArguments_SilentWithQuotedLog()
    {
        Assert.Equal("/VERYSILENT /SUPPRESSMSGBOXES /NORESTART \"/LOG=C:\\Users\\x y\\logs\\Edgehop-Setup-1.2.0.log\"",
            UpdateChecker.SetupArguments(@"C:\Users\x y\logs\Edgehop-Setup-1.2.0.log"));
    }

    // ---- Size cap ----

    [Fact]
    public async Task ReadLimited_ReadsUpToTheLimit()
    {
        var data = new byte[100_000];
        Random.Shared.NextBytes(data);

        var read = await UpdateChecker.ReadLimitedAsync(new MemoryStream(data), data.Length, CancellationToken.None);

        Assert.Equal(data, read);
    }

    [Fact]
    public async Task ReadLimited_ThrowsWhenLonger()
    {
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            UpdateChecker.ReadLimitedAsync(new MemoryStream(new byte[100_001]), 100_000, CancellationToken.None));
    }
}
