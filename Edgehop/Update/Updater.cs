using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using Edgehop.Config;
using Edgehop.Logging;
using Microsoft.Win32;

namespace Edgehop.Update;

/// <summary>
/// Asks GitHub for the latest release (dev-plan.md, Phase 7): 1 minute after start, then whenever
/// 24 hours have passed (an hourly timer compares wall-clock time, so nightly sleep doesn't delay it),
/// and on "Check now". On request, downloads and verifies the setup (Phase 8); the app then exits and
/// starts it (<c>App.InstallUpdate</c>). Runs on the thread pool; <see cref="OfferChanged"/> is raised
/// there too. Never touches the hook thread and never installs without the user asking.
/// </summary>
public sealed class Updater : IDisposable
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TimerPeriod = TimeSpan.FromHours(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DownloadStallTimeout = TimeSpan.FromSeconds(30); // no bytes for this long: give up

    // The installer's AppId (installer\Edgehop.iss) with Inno Setup's suffix. Per-user install: under HKCU.
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{E1489B90-0DB5-4E96-ADF3-25BFAE412C81}_is1";

    private readonly ConfigurationManager _configuration;
    private readonly HttpClient _http;
    private readonly Lock _sync = new();
    private Timer? _timer;
    private DateTime _lastCheckUtc = DateTime.MinValue;
    private ReleaseInfo? _latest; // newest release newer than this version, skipped or not
    private (Version Version, string Path, string Sha256)? _verified; // a downloaded, verified setup

    public Updater(ConfigurationManager configuration)
    {
        _configuration = configuration;
        CurrentVersion = UpdateChecker.ParseAppVersion(
            typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

        var repositoryOverride = Environment.GetEnvironmentVariable(UpdateChecker.RepositoryVariable);
        Repository = UpdateChecker.ResolveRepository(repositoryOverride);
        if (!string.IsNullOrEmpty(repositoryOverride))
        {
            if (Repository == repositoryOverride)
                Log.Info($"Update checks use {Repository} ({UpdateChecker.RepositoryVariable}).");
            else
                Log.Warn($"Ignoring {UpdateChecker.RepositoryVariable}=\"{repositoryOverride}\": not owner/name.");
        }

        // The default handler uses the system proxy and follows GitHub's download redirects. GitHub
        // requires a User-Agent; it names only the app.
        _http = new HttpClient { Timeout = RequestTimeout };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Edgehop", CurrentVersion?.ToString(3) ?? "0.0.0"));
    }

    /// <summary>This build's version, or null if it isn't x.y.z (then no checks run).</summary>
    public Version? CurrentVersion { get; }

    public string Repository { get; }

    /// <summary>Where downloaded setups go: %LocalAppData%\Edgehop\updates.</summary>
    public static string DownloadDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Edgehop", "updates");

    /// <summary>The release to offer: newer than this version and not skipped. Null if none.</summary>
    public ReleaseInfo? Offered
    {
        get
        {
            lock (_sync)
            {
                return _latest is not null && CurrentVersion is not null
                    && UpdateChecker.ShouldOffer(_latest, CurrentVersion, _configuration.Config.SkippedUpdateVersion)
                    ? _latest
                    : null;
            }
        }
    }

    /// <summary>Raised on the thread pool (or the caller's thread) when <see cref="Offered"/> may have changed.</summary>
    public event Action? OfferChanged;

    public void Start()
    {
        if (CurrentVersion is null)
        {
            Log.Warn("Update checks are off: this build has no x.y.z version.");
            return;
        }

        _ = Task.Run(() => ClearDownloads(quiet: true)); // a setup from the last update; may still be running, then next time
        _timer = new Timer(_ => _ = CheckIfDueAsync(), null, FirstCheckDelay, TimerPeriod);
    }

    /// <summary>
    /// The "Check now" button: checks even with automatic checks off, and un-skips the version it
    /// finds. Returns the newer release, or null if this is the latest. Throws <see cref="UpdateCheckException"/>.
    /// </summary>
    public async Task<ReleaseInfo?> CheckNowAsync()
    {
        var release = await CheckAsync().ConfigureAwait(false);
        if (release is not null && _configuration.Config.SkippedUpdateVersion == release.DisplayVersion)
            _configuration.Update(c => c.SkippedUpdateVersion = null);
        OfferChanged?.Invoke();
        return release;
    }

    /// <summary>"Skip this version": not offered again until a newer one.</summary>
    public void Skip(ReleaseInfo release)
    {
        _configuration.Update(c => c.SkippedUpdateVersion = release.DisplayVersion);
        Log.Info($"Update {release.DisplayVersion} skipped.");
        OfferChanged?.Invoke();
    }

    /// <summary>The Settings switch. Off forgets the release found so far (hiding the offer); on checks right away.</summary>
    public void SetEnabled(bool enabled)
    {
        _configuration.Update(c => c.CheckForUpdates = enabled);
        Log.Info($"Automatic update checks {(enabled ? "on" : "off")}.");
        if (enabled)
        {
            _ = CheckIfDueAsync(force: true);
            return;
        }

        lock (_sync)
            _latest = null;
        OfferChanged?.Invoke();
    }

    /// <summary>
    /// Why <paramref name="release"/> can't be installed from here, or null if it can. Then only the
    /// download page is offered.
    /// </summary>
    public string? WhyNotInstallable(ReleaseInfo release)
    {
        if (UpdateKey.PublicKey is null)
            return "This build can't check update signatures.";
        if (!UpdateChecker.IsInstalledCopy(Environment.ProcessPath, ReadInstallLocation()))
            return "This copy of Edgehop wasn't installed with its setup, so it can't update itself.";
        if (UpdateChecker.FindInstallFiles(release, Repository) is null)
            return "This release has no signed setup.";
        return null;
    }

    /// <summary>
    /// Downloads <paramref name="release"/>'s setup and checks it: the signature of SHA256SUMS.txt
    /// against <see cref="UpdateKey"/> first (before the large download), then the setup's hash.
    /// Returns the verified setup's path. Throws <see cref="UpdateCheckException"/> (or
    /// <see cref="OperationCanceledException"/> on cancel); a file that fails is deleted.
    /// </summary>
    public async Task<string> DownloadAsync(ReleaseInfo release, IProgress<double> progress, CancellationToken cancellationToken)
    {
        if (WhyNotInstallable(release) is { } reason)
            throw new UpdateCheckException(reason);
        var files = UpdateChecker.FindInstallFiles(release, Repository)!;

        if (await ReuseVerifiedAsync(release.Version, cancellationToken).ConfigureAwait(false) is { } ready)
        {
            progress.Report(1);
            return ready;
        }

        var checksums = await DownloadSmallAsync(files.Checksums, cancellationToken).ConfigureAwait(false);
        var signature = await DownloadSmallAsync(files.Signature, cancellationToken).ConfigureAwait(false);
        if (!UpdateChecker.VerifySignature(checksums, signature, UpdateKey.PublicKey!))
        {
            Log.Warn($"Update {release.DisplayVersion}: {UpdateChecker.ChecksumsName} has no valid signature.");
            throw new UpdateCheckException("The update couldn't be verified (bad signature). Nothing was installed.");
        }

        var sums = UpdateChecker.ParseChecksums(checksums);
        if (sums is null || !sums.ContainsKey(files.Setup.Name))
            throw new UpdateCheckException("The update couldn't be verified (no checksum for the setup). Nothing was installed.");

        ClearDownloads(quiet: false);
        var path = Path.Combine(DownloadDirectory, files.Setup.Name);
        var partial = path + ".partial";
        try
        {
            var sha256 = await DownloadToFileAsync(files.Setup, partial, progress, cancellationToken).ConfigureAwait(false);
            if (!UpdateChecker.HashMatches(sums, files.Setup.Name, sha256))
            {
                Log.Warn($"Update {release.DisplayVersion}: the setup's SHA-256 doesn't match {UpdateChecker.ChecksumsName}.");
                throw new UpdateCheckException("The update couldn't be verified (the download is damaged or was changed). Nothing was installed.");
            }

            File.Move(partial, path, overwrite: true);
            lock (_sync)
                _verified = (release.Version, path, Convert.ToHexStringLower(sha256));
            Log.Info($"Update {release.DisplayVersion} downloaded and verified: {path}");
            return path;
        }
        finally
        {
            TryDelete(partial);
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        _http.Dispose();
    }

    private async Task CheckIfDueAsync(bool force = false)
    {
        if (!_configuration.Config.CheckForUpdates || (!force && DateTime.UtcNow - _lastCheckUtc < CheckInterval))
            return;

        try
        {
            await CheckAsync().ConfigureAwait(false);
            OfferChanged?.Invoke();
        }
        catch (UpdateCheckException ex)
        {
            Log.Info($"Update check failed: {ex.Message}"); // unattended: quiet, retried in an hour
        }
        catch (Exception ex)
        {
            Log.Warn("Update check failed unexpectedly.", ex); // never let a timer callback end the app
        }
    }

    /// <summary>One request to GitHub. Records the newer release, if any, and returns it.</summary>
    private async Task<ReleaseInfo?> CheckAsync()
    {
        if (CurrentVersion is null)
            throw new UpdateCheckException("This build has no version number.");

        byte[] body;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, UpdateChecker.LatestReleaseUri(Repository));
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                Record(null); // no published release yet
                return null;
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                throw new UpdateCheckException("GitHub is limiting requests from this network. Try again later.");
            if (!response.IsSuccessStatusCode)
                throw new UpdateCheckException($"GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            if (response.Content.Headers.ContentLength > UpdateChecker.MaxResponseBytes)
                throw new UpdateCheckException("GitHub's answer is unexpectedly large.");

            using var cancel = new CancellationTokenSource(RequestTimeout);
            await using var stream = await response.Content.ReadAsStreamAsync(cancel.Token).ConfigureAwait(false);
            body = await UpdateChecker.ReadLimitedAsync(stream, UpdateChecker.MaxResponseBytes, cancel.Token).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateCheckException("Couldn't reach GitHub. Check the internet connection.", ex);
        }
        catch (TaskCanceledException ex)
        {
            throw new UpdateCheckException("GitHub didn't answer in time.", ex);
        }
        catch (InvalidDataException ex)
        {
            throw new UpdateCheckException("GitHub's answer is unexpectedly large.", ex);
        }

        var release = UpdateChecker.ParseRelease(body, Repository);
        if (release is null)
            Log.Info("Update check: the latest release isn't a published vX.Y.Z release.");

        var newer = release is not null && release.Version > CurrentVersion ? release : null;
        Record(newer);
        Log.Info(newer is null
            ? $"Update check: {CurrentVersion.ToString(3)} is the latest."
            : $"Update check: {newer.DisplayVersion} is available (this is {CurrentVersion.ToString(3)}).");
        return newer;
    }

    private void Record(ReleaseInfo? newer)
    {
        lock (_sync)
        {
            _latest = newer;
            _lastCheckUtc = DateTime.UtcNow;
        }
    }

    /// <summary>The setup verified earlier for this version, if it is still there unchanged (the user said "not now" before).</summary>
    private async Task<string?> ReuseVerifiedAsync(Version version, CancellationToken cancellationToken)
    {
        (Version Version, string Path, string Sha256)? verified;
        lock (_sync)
            verified = _verified;
        if (verified is not { } v || v.Version != version || !File.Exists(v.Path))
            return null;

        await using var file = File.OpenRead(v.Path);
        var hash = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash) == v.Sha256 ? v.Path : null;
    }

    private async Task<byte[]> DownloadSmallAsync(UpdateFile file, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream();
        await DownloadAsync(file, stream, null, cancellationToken).ConfigureAwait(false);
        return stream.ToArray();
    }

    /// <summary>Downloads to <paramref name="path"/> and returns the SHA-256 of what was written.</summary>
    private async Task<byte[]> DownloadToFileAsync(UpdateFile file, string path, IProgress<double> progress, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            await DownloadAsync(file, output, (hash, progress), cancellationToken).ConfigureAwait(false);
        return hash.GetHashAndReset();
    }

    /// <summary>
    /// Copies the file into <paramref name="output"/>: exactly <see cref="UpdateFile.Size"/> bytes or
    /// it fails, giving up when no data arrives for <see cref="DownloadStallTimeout"/>.
    /// </summary>
    private async Task DownloadAsync(UpdateFile file, Stream output, (IncrementalHash Hash, IProgress<double> Progress)? track,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new UpdateCheckException($"Downloading {file.Name} failed: GitHub answered {(int)response.StatusCode} {response.ReasonPhrase}.");
            if (response.Content.Headers.ContentLength is { } length && length != file.Size)
                throw new UpdateCheckException($"Downloading {file.Name} failed: unexpected size.");

            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            await using var input = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
            var buffer = new byte[81920];
            long total = 0;
            while (true)
            {
                stall.CancelAfter(DownloadStallTimeout);
                var read = await input.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                if (read == 0)
                    break;

                total += read;
                if (total > file.Size)
                    throw new UpdateCheckException($"Downloading {file.Name} failed: it is larger than GitHub said.");

                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                if (track is { } t)
                {
                    t.Hash.AppendData(buffer, 0, read);
                    t.Progress.Report((double)total / file.Size);
                }
            }

            if (total != file.Size)
                throw new UpdateCheckException($"Downloading {file.Name} failed: the connection ended early.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw; // the user cancelled
        }
        catch (OperationCanceledException ex)
        {
            throw new UpdateCheckException($"Downloading {file.Name} failed: GitHub stopped sending data.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateCheckException($"Downloading {file.Name} failed. Check the internet connection.", ex);
        }
        catch (IOException ex) // a dropped connection while reading, or a full disk while writing
        {
            throw new UpdateCheckException($"Downloading {file.Name} failed: {ex.Message}", ex);
        }
    }

    /// <summary>Where the installer put Edgehop for this user, or null if it isn't installed.</summary>
    private static string? ReadInstallLocation()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
            return key?.GetValue("InstallLocation") as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private void ClearDownloads(bool quiet)
    {
        lock (_sync)
            _verified = null;
        if (!Directory.Exists(DownloadDirectory))
            return;

        foreach (var file in Directory.EnumerateFiles(DownloadDirectory))
        {
            if (!TryDelete(file) && !quiet)
                Log.Info($"Couldn't delete the old download {file}.");
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>An update check or download that failed, with a message for the user.</summary>
public sealed class UpdateCheckException(string message, Exception? inner = null) : Exception(message, inner);
