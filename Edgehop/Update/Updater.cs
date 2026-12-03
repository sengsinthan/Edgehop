using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using Edgehop.Config;
using Edgehop.Logging;

namespace Edgehop.Update;

/// <summary>
/// Asks GitHub for the latest release (dev-plan.md, Phase 7): 1 minute after start, then whenever
/// 24 hours have passed (an hourly timer compares wall-clock time, so nightly sleep doesn't delay it),
/// and on "Check now". Runs on the thread pool; <see cref="OfferChanged"/> is raised there too.
/// Never touches the hook thread and never installs anything.
/// </summary>
public sealed class Updater : IDisposable
{
    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan TimerPeriod = TimeSpan.FromHours(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(24);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);

    private readonly ConfigurationManager _configuration;
    private readonly HttpClient _http;
    private readonly Lock _sync = new();
    private Timer? _timer;
    private DateTime _lastCheckUtc = DateTime.MinValue;
    private ReleaseInfo? _latest; // newest release newer than this version, skipped or not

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

        // The default handler uses the system proxy. GitHub requires a User-Agent; it names only the app.
        _http = new HttpClient { Timeout = RequestTimeout };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("Edgehop", CurrentVersion?.ToString(3) ?? "0.0.0"));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    }

    /// <summary>This build's version, or null if it isn't x.y.z (then no checks run).</summary>
    public Version? CurrentVersion { get; }

    public string Repository { get; }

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
            using var response = await _http.GetAsync(UpdateChecker.LatestReleaseUri(Repository), HttpCompletionOption.ResponseHeadersRead)
                .ConfigureAwait(false);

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
}

/// <summary>An update check that failed, with a message for the user.</summary>
public sealed class UpdateCheckException(string message, Exception? inner = null) : Exception(message, inner);
