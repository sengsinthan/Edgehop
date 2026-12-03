using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Edgehop.Update;

/// <summary>A published release newer than (or equal to) this one. <see cref="Page"/> is its GitHub release page.</summary>
public sealed record ReleaseInfo(Version Version, Uri Page)
{
    /// <summary>"1.2.0".</summary>
    public string DisplayVersion => Version.ToString(3);

    /// <summary>The release's files, as listed by GitHub (name and size only).</summary>
    public IReadOnlyList<ReleaseAsset> Assets { get; init; } = [];
}

/// <summary>A file attached to a release.</summary>
public sealed record ReleaseAsset(string Name, long Size);

/// <summary>A release file to download: its name, expected size and URL.</summary>
public sealed record UpdateFile(string Name, long Size, Uri Url);

/// <summary>What one-click install needs from a release: the setup, the checksum list and its signature.</summary>
public sealed record InstallFiles(UpdateFile Setup, UpdateFile Checksums, UpdateFile Signature);

/// <summary>
/// Pure logic of updating (dev-plan.md, Phases 7–8): versions, the GitHub "latest release" response,
/// the repository override, the size-capped read, and for installing: the release's files, the signed
/// checksum list, the installed-copy check and the setup's command line. No network or UI here.
/// </summary>
public static partial class UpdateChecker
{
    public const string DefaultRepository = "sengsinthan/Edgehop";

    /// <summary>Environment variable that points the check at another repository (owner/name), for testing.</summary>
    public const string RepositoryVariable = "EDGEHOP_UPDATE_REPO";

    public const int MaxResponseBytes = 1024 * 1024;

    public const string ChecksumsName = "SHA256SUMS.txt";
    public const string SignatureName = ChecksumsName + ".sig";
    public const long MaxSetupBytes = 200L * 1024 * 1024;
    public const int MaxChecksumsBytes = 64 * 1024;

    /// <summary>An ECDSA P-256 signature in IEEE P1363 format (r ‖ s) is exactly 64 bytes.</summary>
    public const int SignatureBytes = 64;

    public static string SetupName(Version version) => $"Edgehop-Setup-{version.ToString(3)}.exe";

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
                ? new ReleaseInfo(version, new Uri($"https://github.com/{repository}/releases/tag/{tag}")) { Assets = ParseAssets(root) }
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The setup, <c>SHA256SUMS.txt</c> and its signature, if the release has all three with plausible
    /// sizes; otherwise null (only the download page is offered). URLs are built from the repository,
    /// tag and the expected names, never taken from the response.
    /// </summary>
    public static InstallFiles? FindInstallFiles(ReleaseInfo release, string repository)
    {
        var setup = Find(SetupName(release.Version), 1, MaxSetupBytes);
        var checksums = Find(ChecksumsName, 1, MaxChecksumsBytes);
        var signature = Find(SignatureName, SignatureBytes, SignatureBytes);
        return setup is not null && checksums is not null && signature is not null ? new InstallFiles(setup, checksums, signature) : null;

        UpdateFile? Find(string name, long minSize, long maxSize)
        {
            var matches = release.Assets.Where(a => a.Name == name).ToList(); // exactly one; GitHub names are unique anyway
            return matches is [var asset] && asset.Size >= minSize && asset.Size <= maxSize
                ? new UpdateFile(name, asset.Size, new Uri($"https://github.com/{repository}/releases/download/v{release.DisplayVersion}/{name}"))
                : null;
        }
    }

    /// <summary>
    /// <c>SHA256SUMS.txt</c> (sha256sum format: hash, two spaces or space and "*", file name; LF or
    /// CRLF; blank lines ignored) → file name to lowercase hash. Null if any line is malformed or a
    /// name repeats.
    /// </summary>
    public static Dictionary<string, string>? ParseChecksums(ReadOnlySpan<byte> data)
    {
        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(data);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        var sums = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
                continue;

            var match = ChecksumLineRegex().Match(line);
            if (!match.Success || !sums.TryAdd(match.Groups[2].Value, match.Groups[1].Value.ToLowerInvariant()))
                return null;
        }

        return sums;
    }

    /// <summary>
    /// True if <paramref name="signature"/> is a valid ECDSA P-256 / SHA-256 signature (IEEE P1363)
    /// of <paramref name="data"/> by the key in <paramref name="publicKeyBase64"/> (SubjectPublicKeyInfo).
    /// </summary>
    public static bool VerifySignature(ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature, string publicKeyBase64)
    {
        if (signature.Length != SignatureBytes)
            return false;

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            return key.KeySize == 256 && key.VerifyData(data, signature, HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    /// <summary>True if <paramref name="sha256"/> is the hash listed for <paramref name="fileName"/>.</summary>
    public static bool HashMatches(IReadOnlyDictionary<string, string> sums, string fileName, ReadOnlySpan<byte> sha256) =>
        sums.TryGetValue(fileName, out var expected) && expected == Convert.ToHexStringLower(sha256);

    /// <summary>
    /// True if <paramref name="exePath"/> runs from the folder the installer recorded, so the setup
    /// would update this copy (not a copy unzipped elsewhere, or a development build).
    /// </summary>
    public static bool IsInstalledCopy(string? exePath, string? installLocation)
    {
        if (string.IsNullOrWhiteSpace(exePath) || string.IsNullOrWhiteSpace(installLocation))
            return false;

        try
        {
            var exeFolder = Path.GetDirectoryName(Path.GetFullPath(exePath));
            var installFolder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installLocation));
            return string.Equals(exeFolder, installFolder, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    /// <summary>The silent setup's command line: no questions, no reboot, a log next to the app's logs.</summary>
    public static string SetupArguments(string logPath) => $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART \"/LOG={logPath}\"";

    private static List<ReleaseAsset> ParseAssets(JsonElement root)
    {
        var assets = new List<ReleaseAsset>();
        if (!root.TryGetProperty("assets", out var array) || array.ValueKind != JsonValueKind.Array)
            return assets;

        foreach (var asset in array.EnumerateArray())
        {
            if (asset.ValueKind == JsonValueKind.Object
                && asset.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
                && asset.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes))
                assets.Add(new ReleaseAsset(name.GetString()!, bytes));
        }

        return assets;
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

    // "<64 hex>  <name>" (text mode) or "<64 hex> *<name>" (binary mode). The name has no path or control characters.
    [GeneratedRegex(@"^([0-9A-Fa-f]{64}) [ *]([^\\/:*?""<>|\x00-\x1F]+)\z", RegexOptions.CultureInvariant)]
    private static partial Regex ChecksumLineRegex();
}
