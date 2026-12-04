using Bosun.Configuration;
using Microsoft.Extensions.Logging;

namespace Bosun.Health;

/// <summary>
/// Makes two problems with <c>hosts.toml</c> visible: a failed reload (bs-kj5) and settings Bosun does
/// not recognise (bs-0vp). <see cref="HostConfigStore"/> keeps
/// serving the last good config when a hand edit does not load and raises
/// <see cref="IHostConfigStore.ConfigReloadFailed"/>; until this existed nothing listened, so the user
/// saw no sign that Bosun was ignoring their edit.
/// </summary>
/// <remarks>
/// <para>
/// On a failure it logs the reason and every error, and reports <see cref="HealthIssueCodes.ConfigReloadFailed"/>
/// as <see cref="HealthLevel.Degraded"/> (mounting is unaffected; Bosun runs on the last good config).
/// A second failure replaces the issue's detail with the newer errors. The issue clears on the next
/// <see cref="IHostConfigStore.ConfigChanged"/>, which the store raises for every successful reload and
/// for Bosun's own writes -- a failed reload is only ever followed by a successful one when the file now
/// loads, so no new store member is needed to know "it recovered".
/// </para>
/// <para>
/// <b>Unknown keys (bs-0vp).</b> A file can load and still hold tables or keys the model does not map (a
/// misspelt key, a table from a newer Bosun). The host editor would delete them on its next save, so the
/// writer refuses while there are any. Every load -- the one at startup, which has no event, and every
/// <see cref="IHostConfigStore.ConfigChanged"/> after it -- reads <see cref="IHostConfigStore.UnknownKeys"/>.
/// A load with any logs one warning listing them all and reports
/// <see cref="HealthIssueCodes.ConfigUnknownKeys"/> as <see cref="HealthLevel.Degraded"/>; a load with none
/// clears it. A failed reload leaves it alone: the store is still serving the earlier file, whose unknown
/// keys have not changed.
/// </para>
/// <para>
/// <b>Lifetime.</b> Subscribes in the constructor, unsubscribes in <see cref="Dispose"/>. Owned by
/// <c>StartupOrchestrator</c>, which creates it as soon as the config store exists (a failed reload
/// matters whether or not the supervisor started) and disposes it in <c>StopAsync</c>. Both events fire
/// on whichever thread the store reloaded on; <see cref="IAppHealthReporter"/> is thread-safe.
/// </para>
/// </remarks>
public sealed class ConfigReloadHealthReporter : IDisposable
{
    private readonly IHostConfigStore _store;
    private readonly IAppHealthReporter _health;
    private readonly ILogger _logger;
    private int _disposed;

    public ConfigReloadHealthReporter(IHostConfigStore store, IAppHealthReporter health, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(health);
        ArgumentNullException.ThrowIfNull(logger);

        _store = store;
        _health = health;
        _logger = logger;

        _store.ConfigReloadFailed += OnReloadFailed;
        _store.ConfigChanged += OnConfigChanged;

        // The load that built the store raised no event. Report what it found.
        ReportUnknownKeys(_store.UnknownKeys);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _store.ConfigReloadFailed -= OnReloadFailed;
        _store.ConfigChanged -= OnConfigChanged;
    }

    private void OnReloadFailed(object? sender, ConfigReloadFailedEventArgs e)
    {
        var errors = e.Errors.Count == 0 ? "no detail was given" : string.Join("; ", e.Errors);

        _logger.LogWarning(
            "Reloading hosts.toml failed ({Reason}); Bosun keeps running on the last good configuration and the " +
            "host editor will not save over the file until it loads. {ErrorCount} error(s): {Errors}",
            e.Reason, e.Errors.Count, errors);

        _health.ReportIssue(
            HealthIssueCodes.ConfigReloadFailed,
            HealthLevel.Degraded,
            "hosts.toml has errors and was not reloaded",
            "Bosun is still using the last good configuration, so your latest edit to hosts.toml has not taken " +
            "effect, and the host editor will not save or delete until the file is fixed. " +
            $"Errors: {errors}");
    }

    private void OnConfigChanged(object? sender, ConfigChangedEventArgs e)
    {
        _logger.LogDebug("hosts.toml loaded cleanly; clearing the config reload failure, if one was showing");
        _health.ClearIssue(HealthIssueCodes.ConfigReloadFailed);

        ReportUnknownKeys(_store.UnknownKeys);
    }

    private void ReportUnknownKeys(IReadOnlyList<UnknownConfigKey> unknownKeys)
    {
        if (unknownKeys.Count == 0)
        {
            _health.ClearIssue(HealthIssueCodes.ConfigUnknownKeys);
            return;
        }

        var list = UnknownConfigKey.Describe(unknownKeys);

        _logger.LogWarning(
            "hosts.toml has {Count} setting(s) Bosun does not recognise: {Unknown}. Bosun loaded the file and " +
            "ignores them, but the host editor will not save or delete until they are fixed or removed, " +
            "because saving would delete them.",
            unknownKeys.Count, list);

        _health.ReportIssue(
            HealthIssueCodes.ConfigUnknownKeys,
            HealthLevel.Degraded,
            "hosts.toml has settings Bosun does not recognise",
            $"Bosun loaded hosts.toml and ignores these: {list}. They may be misspelt. The host editor will not " +
            "save or delete until they are fixed or removed in the file, because saving would delete them.");
    }
}
