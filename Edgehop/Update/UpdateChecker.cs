using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Edgehop.Update;

/// <summary>A published release newer than (or equal to) this one. <see cref="Page"/> is its GitHub release page.</summary>
public sealed record ReleaseInfo(Version Version, Uri Page)
{
    /// <summary>"1.2.0".</summary>
    public string DisplayVersion => Version.ToString(3);
}

/// <summary>
/// Pure logic of the update check (dev-plan.md, Phases 7–8): versions, the GitHub "latest release"
/// response, the repository override and the size-capped read. No network or UI here.
/// </summary>
public static partial class UpdateChecker
{
    public const string DefaultRepository = "sengsinthan/Edgehop";

    /// <summary>Environment variable that points the check at another repository (owner/name), for testing.</summary>
    public const string RepositoryVariable = "EDGEHOP_UPDATE_REPO";

    public const int MaxResponseBytes = 1024 * 1024;

    public static Uri LatestReleaseUri(string repository) => new($"https://api.github.com/repos/{repository}/releases/latest");

    /// <summary>The repository to check: the override if it is a valid owner/name, otherwise the default.</summary>
    public static string ResolveRepository(string? overrideValue) =>
        overrideValue is not null && RepositoryRegex().IsMatch(overrideValue) ? overrideValue : DefaultRepository;

    /// <summary>"v1.2.3" → 1.2.3. Anything else (no "v", pre-release suffix, four parts) → null.</summary>
    public static Version? ParseTag(string? tag)
    {
        var match = tag is null ? null : TagRegex().Match(tag);
        return match is { Success: true } ? ParseParts(match) : null;
    }

    /// <summary>The app's informational version, e.g. "1.1.0+8bfae11…" → 1.1.0. Null if it isn't x.y.z.</summary>
    public static Version? ParseAppVersion(string? informationalVersion)
    {
        if (informationalVersion is null)
            return null;

        var plus = informationalVersion.IndexOf('+', StringComparison.Ordinal);
        var core = plus < 0 ? informationalVersion : informationalVersion[..plus];
        var match = VersionRegex().Match(core);
        return match.Success ? ParseParts(match) : null;
    }

    /// <summary>
    /// Reads GitHub's "latest release" JSON. Null if it isn't a usable, published release: malformed,
    /// a draft or pre-release, or a tag that isn't vX.Y.Z. The page link is built from the repository
    /// and tag, never taken from the response, so only an HTTPS GitHub page can be opened.
    /// </summary>
    public static ReleaseInfo? ParseRelease(ReadOnlySpan<byte> json, string repository)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || IsTrue(root, "draft") || IsTrue(root, "prerelease")
                || !root.TryGetProperty("tag_name", out var tagElement) || tagElement.ValueKind != JsonValueKind.String)
                return null;

            var tag = tagElement.GetString();
            return ParseTag(tag) is { } version
                ? new ReleaseInfo(version, new Uri($"https://github.com/{repository}/releases/tag/{tag}"))
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Offer a release if it is newer than this version and wasn't skipped.</summary>
    public static bool ShouldOffer(ReleaseInfo release, Version current, string? skippedVersion) =>
        release.Version > current && !string.Equals(release.DisplayVersion, skippedVersion, StringComparison.Ordinal);

    /// <summary>True if the version that ran last time is known and older: Edgehop was updated since.</summary>
    public static bool IsUpgrade(string? lastRunVersion, Version current) =>
        ParseAppVersion(lastRunVersion) is { } last && last < current;

    /// <summary>Reads the whole stream, or throws <see cref="InvalidDataException"/> if it is longer than <paramref name="maxBytes"/>.</summary>
    public static async Task<byte[]> ReadLimitedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > maxBytes)
                throw new InvalidDataException($"The response is larger than {maxBytes} bytes.");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static bool IsTrue(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static Version? ParseParts(Match match) =>
        int.TryParse(match.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
        && int.TryParse(match.Groups[2].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
        && int.TryParse(match.Groups[3].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var patch)
            ? new Version(major, minor, patch)
            : null;

    // [0-9], not \d (which matches any Unicode digit); \z, not $ (which also matches before a final newline).
    [GeneratedRegex(@"^v([0-9]{1,9})\.([0-9]{1,9})\.([0-9]{1,9})\z", RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"^([0-9]{1,9})\.([0-9]{1,9})\.([0-9]{1,9})\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    // GitHub: owner is letters, digits and hyphens; repository also allows dots and underscores, but isn't "." or "..".
    [GeneratedRegex(@"^[A-Za-z0-9-]{1,39}/(?!\.{1,2}\z)[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryRegex();
}
