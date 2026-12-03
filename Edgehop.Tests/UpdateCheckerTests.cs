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
