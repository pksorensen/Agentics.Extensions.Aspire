using System.Collections.Immutable;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.AI;

/// <summary>
/// Drives one <see cref="AIRegistrationResource"/> (contracts C§6): waits for the platform, then
/// retries the registration every 3 s and whenever the token-cache file changes, until the grant is
/// active and a key is ready. Then the app may start.
/// </summary>
internal sealed class RegistrationLoop(
    AIRegistrationResource registration,
    Func<CancellationToken, Task<string>> hostPlatformUrl,
    IResource? waitFor)
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(3);

    /// <summary>§8.7: a pending grant is polled no faster than every 15 s.</summary>
    internal static readonly TimeSpan PendingPollInterval = TimeSpan.FromSeconds(15);

    // §6.1: a redirect of discovery to another origin MUST NOT be followed; L2/L3 never rely on one.
    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(10) };

    private CancellationTokenSource? _notification;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private string? _lastMessage;
    private RegistrationStatus? _lastStatus;
    private ILogger _logger = Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    private Task? _loop;
    private CancellationToken _stopping;

    /// <summary>Overridable for tests.</summary>
    internal AIPlatformRegistrar Registrar { get; init; } = new(SharedHttp, new AIPlatformTokenCache());

    public void Start(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        _logger = logger;
        _stopping = ct;
        // Never block InitializeResource: the wait and the polling run in the background.
        _loop = Task.Run(() => RunAsync(services, ct), ct);
    }

    private async Task RunAsync(IServiceProvider services, CancellationToken ct)
    {
        var notifications = services.GetRequiredService<ResourceNotificationService>();
        try
        {
            if (waitFor is not null)
            {
                await PublishAsync(notifications, RegistrationStatus.WaitingForPlatform, "Waiting for the AI platform").ConfigureAwait(false);
                await notifications.WaitForResourceHealthyAsync(waitFor.Name, ct).ConfigureAwait(false);
            }
            var platformUrl = await hostPlatformUrl(ct).ConfigureAwait(false);
            using var watcher = WatchCache(platformUrl);
            while (!ct.IsCancellationRequested)
            {
                var outcome = await AttemptAsync(services, platformUrl, ct).ConfigureAwait(false);
                // Denied ends the loop: the app has failed with it, so only retry-login (attempt, then
                // start the app) can bring it back.
                if (outcome.Status is RegistrationStatus.Active or RegistrationStatus.Denied) return;
                // Wake on the poll interval, a change to the cache file, or the retry command.
                await _wake.WaitAsync(outcome.Status == RegistrationStatus.Pending ? PendingPollInterval : PollInterval, ct).ConfigureAwait(false);
                while (_wake.CurrentCount > 0) await _wake.WaitAsync(0, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            _logger.LogError(error, "AI registration {Name} stopped: {Message}", registration.Name, error.Message);
            await PublishAsync(notifications, RegistrationStatus.Failed, error.Message, terminal: true).ConfigureAwait(false);
        }
    }

    private async Task<RegistrationOutcome> AttemptAsync(IServiceProvider services, string platformUrl, CancellationToken ct)
    {
        var notifications = services.GetRequiredService<ResourceNotificationService>();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            RegistrationOutcome outcome;
            try
            {
                outcome = await Registrar.RegisterAsync(platformUrl, registration.Spec, ct).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                outcome = new(RegistrationStatus.Failed, error.Message);
            }
            if (outcome.Result is { } result) registration.Result = result;
            await PublishAsync(notifications, outcome.Status, outcome.Message, result: outcome.Result).ConfigureAwait(false);
            if (outcome.Status == RegistrationStatus.LoginRequired && _lastStatusChanged) Notify(services, outcome.Message);
            else if (outcome.Status != RegistrationStatus.LoginRequired) DismissNotification();
            return outcome;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool _lastStatusChanged;

    /// <summary>The dashboard / CLI command: repeat the registration, then (re)start the app.</summary>
    public async Task<ExecuteCommandResult> RetryAsync(IServiceProvider services, CancellationToken ct)
    {
        if (_loop is { IsCompleted: false })
        {
            _wake.Release();
            return CommandResults.Success();
        }
        string platformUrl;
        try { platformUrl = await hostPlatformUrl(ct).ConfigureAwait(false); }
        catch (Exception error) { return CommandResults.Failure(error.Message); }
        var outcome = await AttemptAsync(services, platformUrl, ct).ConfigureAwait(false);
        if (outcome.Status != RegistrationStatus.Active)
        {
            // Not denied any more but not ready either (say, signed out meanwhile): keep trying.
            if (outcome.Status != RegistrationStatus.Denied && _loop is { IsCompleted: true })
                _loop = Task.Run(() => RunAsync(services, _stopping), _stopping);
            return CommandResults.Failure(outcome.Message);
        }

        var commands = services.GetRequiredService<ResourceCommandService>();
        var restart = await commands.ExecuteCommandAsync(registration.App, KnownResourceCommands.RestartCommand, ct).ConfigureAwait(false);
        if (!restart.Success)
            await commands.ExecuteCommandAsync(registration.App, KnownResourceCommands.StartCommand, ct).ConfigureAwait(false);
        return CommandResults.Success();
    }

    /// <summary>
    /// Called from the app's environment callback, i.e. at every (re)start of the app: hands out the
    /// registration's key, minting a new one first if less than a third of its lifetime is left.
    /// </summary>
    public async Task<RegistrationResult> EnsureFreshAsync(Func<IServiceProvider> services, CancellationToken ct)
    {
        var result = registration.Result
            ?? throw new DistributedApplicationException(
                $"AI registration '{registration.Name}' is not ready ({_lastMessage ?? "not started"}).");
        var now = DateTimeOffset.UtcNow;
        if (result.ExpiresAt - now > (result.ExpiresAt - result.CreatedAt) / 3) return result;

        var outcome = await AttemptAsync(services(), result.PlatformId, ct).ConfigureAwait(false);
        return outcome.Status == RegistrationStatus.Active && outcome.Result is { } fresh
            ? fresh
            : throw new DistributedApplicationException($"AI registration '{registration.Name}': {outcome.Message}");
    }

    private FileSystemWatcher? WatchCache(string platformUrl)
    {
        try
        {
            var cache = Registrar.Cache;
            cache.EnsureDirectory();
            var file = Path.GetFileName(cache.PathFor(platformUrl));
            // Writers rename <key>.json.tmp over <key>.json, so watch the directory, not one handle.
            var watcher = new FileSystemWatcher(cache.PlatformsDirectory)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            void OnEvent(object? _, FileSystemEventArgs e)
            {
                if (string.Equals(e.Name, file, StringComparison.Ordinal)
                    || (e is RenamedEventArgs r && string.Equals(r.Name, file, StringComparison.Ordinal)))
                    _wake.Release();
            }
            watcher.Created += OnEvent;
            watcher.Changed += OnEvent;
            watcher.Renamed += OnEvent;
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception error)
        {
            _logger.LogDebug(error, "Cannot watch the token cache; polling only.");
            return null;
        }
    }

    private async Task PublishAsync(ResourceNotificationService notifications, RegistrationStatus status, string message,
        RegistrationResult? result = null, bool terminal = false)
    {
        _lastStatusChanged = status != _lastStatus;
        var changed = _lastStatusChanged || message != _lastMessage;
        _lastStatus = status;
        _lastMessage = message;
        if (changed)
        {
            if (status is RegistrationStatus.Active) _logger.LogInformation("{Message}{Reuse}", message, result?.KeyReused == true ? " (cached key reused)" : "");
            else if (status is RegistrationStatus.LoginRequired or RegistrationStatus.Denied or RegistrationStatus.Failed) _logger.LogWarning("{Message}", message);
            else _logger.LogInformation("{Message}", message);
        }

        var state = status switch
        {
            RegistrationStatus.Active => new ResourceStateSnapshot(KnownResourceStates.Running, KnownResourceStateStyles.Success),
            RegistrationStatus.LoginRequired => new ResourceStateSnapshot("Login required", KnownResourceStateStyles.Warn),
            RegistrationStatus.Denied => new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error),
            RegistrationStatus.Failed when terminal => new ResourceStateSnapshot(KnownResourceStates.FailedToStart, KnownResourceStateStyles.Error),
            // Not FailedToStart: the app keeps waiting and the loop keeps retrying.
            RegistrationStatus.Failed => new ResourceStateSnapshot("Error", KnownResourceStateStyles.Error),
            _ => new ResourceStateSnapshot(KnownResourceStates.Waiting, KnownResourceStateStyles.Info),
        };
        await notifications.PublishUpdateAsync(registration, s =>
        {
            var props = s.Properties.Where(p => p.Name is not ("ai.status" or "ai.key" or "ai.keyExpiresAt" or "ai.grant")).ToList();
            props.Add(new("ai.status", message));
            if (result is not null)
            {
                props.Add(new("ai.key", Mask(result.Key)));
                props.Add(new("ai.keyExpiresAt", AIPlatformTokenCache.Format(result.ExpiresAt)));
                props.Add(new("ai.grant", string.Join(", ", result.RoleModels.Select(kv => $"{kv.Key} → {kv.Value}"))));
            }
            var urls = result?.Portal is { } portal
                ? ImmutableArray.Create(new UrlSnapshot("Platform portal", portal, IsInternal: false))
                : s.Urls;
            return s with
            {
                State = state,
                Properties = [.. props],
                Urls = urls,
                StartTimeStamp = status == RegistrationStatus.Active ? DateTime.UtcNow : s.StartTimeStamp,
            };
        }).ConfigureAwait(false);
    }

    private void Notify(IServiceProvider services, string message)
    {
        var interactions = services.GetService<IInteractionService>();
        if (interactions is not { IsAvailable: true }) return;
        DismissNotification();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        _notification = cts;
        // Cancelling the token dismisses the banner, so it goes away once the sign-in has happened.
        _ = interactions.PromptNotificationAsync("AI platform: sign-in required", $"{registration.App.Name}: {message}",
                new NotificationInteractionOptions { Intent = MessageIntent.Warning }, cts.Token)
            .ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
    }

    private void DismissNotification()
    {
        var cts = Interlocked.Exchange(ref _notification, null);
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        cts.Dispose();
    }

    internal static string Mask(string key) => key.Length <= 12 ? "aip_…" : $"{key[..8]}…{key[^4..]}";
}
