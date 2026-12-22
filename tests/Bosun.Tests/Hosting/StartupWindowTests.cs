using Bosun.Configuration;
using Bosun.Health;
using Bosun.Hosting;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.Tests.Hosting.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;
using Bosun.Tests.Supervisor.Fakes;
using Bosun.Tests.Supervisor.Independent.Fakes;
using Bosun.Tests.SystemEventIntegration.Fakes;
using Bosun.Tests.Terminal.Fakes;
using Bosun.SystemEventIntegration;
using Bosun.Terminal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using FakeTimeProvider = Bosun.Tests.Configuration.Fakes.FakeTimeProvider;

namespace Bosun.Tests.Hosting;

/// <summary>
/// bs-k4yc: what happens when something changes WHILE <see cref="IMountSupervisor.StartAsync"/> is
/// running. That call probes every enabled host in turn (up to the probe timeout for each
/// unreachable one) and holds the supervisor's single command channel the whole time; the
/// orchestrator used to subscribe to rclone's status, to config reloads and to system events only
/// after it returned, so everything in between was lost.
///
/// Every test holds the supervisor's start open at a shallow probe that the test releases, so the
/// window is as long as the test needs and no wall-clock time passes in it. Nothing here sleeps:
/// the rclone retry timer, the suspend budget and the supervisor's clock are fakes, and the test
/// waits on signals (a probe being entered, a readiness change, an adapter timer being armed), never
/// on a delay. The only real-time values are the 15 s guards that turn a hang into a failure.
/// Fakes only: no rclone, no WinFsp, no drive letter, no real fragment path.
/// </summary>
public sealed class StartupWindowTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

    // Short guard for waits that only a missing subscription would fail, so the failing run is quick.
    private static readonly TimeSpan ShortGuard = TimeSpan.FromSeconds(5);

    private const string NasHostname = "nas.example.internal";
    private const string BackupHostname = "backup.example.internal";

    // ----------------------------------------------------------------------------------------
    // Acceptance 1: rclone's status
    // ----------------------------------------------------------------------------------------

    [Fact]
    public async Task RcloneBecomingHealthy_DuringTheStart_ProvisionsOnce_OpensTheGate_AndClearsTheBanner()
    {
        // The reported scenario: rclone's first start fails, its retry succeeds while hosts are
        // still being probed. Nobody used to hear Healthy: the gate stayed shut, no remote was ever
        // provisioned, and the banner kept showing the old fault.
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")), withHealth: true);
        h.Launcher.EnqueueLaunchFailure();
        var hold = h.Probe.Hold(NasHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);
        Assert.False(h.Orchestrator.Current.RcloneHealthy);
        Assert.Empty(h.Provisioner.EnsureRemoteCalls);
        Assert.Contains(h.Health.Current.Issues, i => i.Code == HealthIssueCodes.RcloneLaunchFailed);

        h.Launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        await h.RcloneTime.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(Guard);
        h.RcloneTime.Advance(TimeSpan.FromSeconds(5));
        await h.WaitForReadinessAsync(r => r.RcloneHealthy);

        // Still inside the window: the start is held, and everything that does not need the
        // supervisor's channel has already happened.
        Assert.False(start.IsCompleted);
        Assert.Equal(new[] { "nas" }, h.Provisioner.EnsureRemoteCalls);
        Assert.DoesNotContain(h.Health.Current.Issues, i => i.Code == HealthIssueCodes.RcloneLaunchFailed);
        Assert.Empty(h.RcloneClient.MountCalls);

        hold.Release();
        await start.WaitAsync(Guard);
        await h.QuiesceAsync();

        // The gate opened behind the start, and the host that had been waiting at Ready was mounted
        // by that, exactly once, with no user action. Provisioning did not run a second time.
        var snapshot = h.Snapshot("nas");
        Assert.Equal(MountState.Mounted, snapshot.State);
        Assert.Null(snapshot.MountUnavailableReason);
        Assert.Single(h.RcloneClient.MountCalls);
        Assert.Equal(new[] { "nas" }, h.Provisioner.EnsureRemoteCalls);
        Assert.True(h.Orchestrator.Current.RcloneHealthy);
        Assert.Null(h.Orchestrator.Current.RcloneFaultMessage);
    }

    [Fact]
    public async Task RcloneBecomingUnhealthy_DuringTheStart_LeavesTheGateClosed_AndShowsTheFault()
    {
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")), withHealth: true);
        var hold = h.Probe.Hold(NasHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);
        Assert.True(h.Orchestrator.Current.RcloneHealthy);
        Assert.Equal(new[] { "nas" }, h.Provisioner.EnsureRemoteCalls);

        // rclone's restart fails inside the window.
        h.Launcher.EnqueueLaunchFailure();
        Assert.False(await h.RcloneService.RestartAsync());

        // The readiness and the banner are right immediately; they do not wait for the start.
        Assert.False(h.Orchestrator.Current.RcloneHealthy);
        Assert.False(string.IsNullOrEmpty(h.Orchestrator.Current.RcloneFaultMessage));
        Assert.Contains(h.Health.Current.Issues, i => i.Code == HealthIssueCodes.RcloneLaunchFailed);

        hold.Release();
        await start.WaitAsync(Guard);
        await h.QuiesceAsync();

        // The close was queued behind the start, after the open the start was issued with, so it is
        // the last word. (A host that passes its probe while the start is still running can still
        // attempt a mount against the gate the start began with: see the ADR-012 amendment. Against
        // a real dead rcd that attempt fails at the pre-mount deep probe.)
        var snapshot = h.Snapshot("nas");
        Assert.Equal(MountingUnavailableCause.RcloneUnhealthy, snapshot.MountUnavailableCause);
        Assert.False(h.Orchestrator.Current.RcloneHealthy);
        Assert.Equal(new[] { "nas" }, h.Provisioner.EnsureRemoteCalls);
    }

    [Fact]
    public async Task RcloneRestartingHealthy_DuringTheStart_ReprovisionsOnce_AndEndsOpen()
    {
        // A bounce inside the window: a restarted rcd has lost every remote, so the remotes are
        // provisioned again (once, not once per event), and the gate ends open.
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")));
        var hold = h.Probe.Hold(NasHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);
        Assert.Equal(new[] { "nas" }, h.Provisioner.EnsureRemoteCalls);

        h.Launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        Assert.True(await h.RcloneService.RestartAsync());
        await h.Orchestrator.WhenRcloneReconciledAsync().WaitAsync(Guard);
        Assert.Equal(new[] { "nas", "nas" }, h.Provisioner.EnsureRemoteCalls);

        hold.Release();
        await start.WaitAsync(Guard);
        await h.QuiesceAsync();

        Assert.Null(h.Snapshot("nas").MountUnavailableReason);
        Assert.Equal(new[] { "nas", "nas" }, h.Provisioner.EnsureRemoteCalls);
        Assert.True(h.Orchestrator.Current.RcloneHealthy);
    }

    [Fact]
    public async Task RcloneGoingUnhealthy_WhileAHealthyEventIsStillBeingHandled_NeverOpensTheGate()
    {
        // "Whatever order handlers run in": the Healthy event is mid-provisioning when rclone fails
        // again. The slow Healthy handler must not open a gate the newer event has closed, and must
        // not publish a healthy readiness for an rcd that is already gone again.
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")));
        h.Launcher.EnqueueLaunchFailure();
        var hold = h.Probe.Hold(NasHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);

        var provisioning = h.Provisioner.HoldNext();
        h.Launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        await h.RcloneTime.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(Guard);
        h.RcloneTime.Advance(TimeSpan.FromSeconds(5));
        await provisioning.Entered.WaitAsync(Guard);

        // Now the second failure, while provisioning for the Healthy is still in progress.
        h.Launcher.EnqueueLaunchFailure();
        Assert.False(await h.RcloneService.RestartAsync());
        Assert.False(h.Orchestrator.Current.RcloneHealthy);

        provisioning.Release();
        await h.Orchestrator.WhenRcloneReconciledAsync().WaitAsync(Guard);
        Assert.False(h.Orchestrator.Current.RcloneHealthy);

        hold.Release();
        await start.WaitAsync(Guard);
        await h.QuiesceAsync();

        Assert.Equal(MountingUnavailableCause.RcloneUnhealthy, h.Snapshot("nas").MountUnavailableCause);
        Assert.Empty(h.RcloneClient.MountCalls);
        Assert.False(h.Orchestrator.Current.RcloneHealthy);
    }

    // ----------------------------------------------------------------------------------------
    // Acceptance 2: config changes
    // ----------------------------------------------------------------------------------------

    [Fact]
    public async Task ConfigChange_DuringTheStart_IsApplied()
    {
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")));
        var hold = h.Probe.Hold(NasHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);

        // The supervisor read the config when its start began; this edit comes after.
        h.ConfigStore.Publish(ConfigParser.Parse(ValidConfig(Persistent("nas", "P:"), Persistent("backup", "Q:")), "edit"));
        Assert.Contains("backup", h.Provisioner.EnsureRemoteCalls);

        hold.Release();
        await start.WaitAsync(Guard);
        await h.QuiesceAsync();

        var backup = h.Snapshot("backup");
        Assert.Equal(MountState.Mounted, backup.State);
        Assert.Equal(2, h.RcloneClient.MountCalls.Count);
    }

    [Fact]
    public async Task ConfigChange_QueuedAheadOfTheStart_DoesNotLoseTheEdit_NorAddTheHostTwice()
    {
        // The other ordering: the edit lands before the supervisor's start has read the config. The
        // supervisor ignores a reload that arrives before it has started, and its start reads the
        // newest config itself, so the edit is neither lost nor applied twice.
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")));
        var supervisor = h.MountSupervisor;
        var configRead = h.ConfigStore;

        // Not through the orchestrator: the supervisor's own contract, with its loop running.
        using var loopCts = new CancellationTokenSource();
        var loop = supervisor.RunAsync(loopCts.Token);
        var edited = ConfigParser.Parse(ValidConfig(Persistent("nas", "P:"), Persistent("backup", "Q:")), "edit");
        configRead.Publish(edited);
        var change = supervisor.ConfigChangedAsync(edited);
        await supervisor.StartAsync();
        await change;

        Assert.Equal(["backup", "nas"], supervisor.GetSnapshot().Select(s => s.HostKey).Order(StringComparer.Ordinal));

        await loopCts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => loop);
    }

    // ----------------------------------------------------------------------------------------
    // Acceptance 3: suspend, resume, shutdown, cancellation
    // ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Suspend_DuringTheStart_UnmountsWhatIsUp_AndMountsNothingBeforeTheResume()
    {
        // "nas" has a mount that survived a crash, so the start adopts it. "backup" is the host the
        // start is held on.
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:"), Persistent("backup", "Q:")), seedMountFor: "nas");
        var hold = h.Probe.Hold(BackupHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);
        Assert.Equal(MountState.Mounted, h.Snapshot("nas").State);

        var suspend = h.RaiseSuspendAsync();
        await h.AdapterTime.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(ShortGuard);

        hold.Release();
        await start.WaitAsync(Guard);
        await suspend.WaitAsync(Guard);

        // The suspend drained what the start had adopted, and the host that came up behind it was
        // not mounted: Invariant I8, held across a window the adapter used to know nothing about.
        Assert.Equal(new[] { "P:" }, h.RcloneClient.UnmountCalls);
        Assert.Empty(h.RcloneClient.MountCalls);
        Assert.Equal(MountState.Disabled, h.Snapshot("nas").State);
        // The suspend cut the probe the start was in (bs-v3ka), so the host was never answered and is left
        // Disabled for the resume, not Ready.
        Assert.Equal(MountState.Disabled, h.Snapshot("backup").State);

        // And nothing is lost: the resume brings both back.
        h.EventSource.RaiseResume();
        await h.QuiesceAsync();
        Assert.Equal(MountState.Mounted, h.Snapshot("nas").State);
        Assert.Equal(MountState.Mounted, h.Snapshot("backup").State);
        Assert.Equal(2, h.RcloneClient.MountCalls.Count);
    }

    [Fact]
    public async Task SuspendThenResume_BothDuringTheStart_UnmountsThenRemounts_InOrder()
    {
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:"), Persistent("backup", "Q:")), seedMountFor: "nas");
        var hold = h.Probe.Hold(BackupHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);

        var suspend = h.RaiseSuspendAsync();
        await h.AdapterTime.WhenActiveTimerCountAtLeastAsync(1).WaitAsync(ShortGuard);
        h.EventSource.RaiseResume();

        hold.Release();
        await start.WaitAsync(Guard);
        await suspend.WaitAsync(Guard);
        await h.QuiesceAsync();

        // Queued behind the start in the order they arrived: drain, then remount.
        Assert.Equal(new[] { "P:" }, h.RcloneClient.UnmountCalls);
        Assert.Equal(MountState.Mounted, h.Snapshot("nas").State);
        Assert.Equal(MountState.Mounted, h.Snapshot("backup").State);
        Assert.Equal(2, h.RcloneClient.MountCalls.Count);
    }

    [Fact]
    public async Task Shutdown_DuringTheStart_TearsEverythingDown_AndAttachesNothingAfterwards()
    {
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")));
        var hold = h.Probe.Hold(NasHostname);

        var start = h.BeginStart();
        await hold.Entered.WaitAsync(Guard);
        Assert.False(h.EventSource.Disposed);

        var stop = h.Orchestrator.StopAsync(CancellationToken.None);

        // Everything attached before the shutdown is torn down at once: it does not wait for the
        // start the supervisor is still running.
        Assert.True(h.EventSource.Disposed);

        hold.Release();
        await start.WaitAsync(Guard);
        await stop.WaitAsync(Guard);

        // Nothing was attached after it, and the handlers that were are gone.
        Assert.True(h.EventSource.Disposed);
        var provisioned = h.Provisioner.EnsureRemoteCalls.Count;
        h.ConfigStore.Publish(ConfigParser.Parse(ValidConfig(Persistent("nas", "P:"), Persistent("backup", "Q:")), "edit"));
        Assert.Equal(provisioned, h.Provisioner.EnsureRemoteCalls.Count);
        Assert.False(h.EventSource.HasSubscribers);
    }

    [Fact]
    public async Task Cancellation_DuringTheStart_RemovesEverythingTheStartAttached()
    {
        await using var h = new Harness(ValidConfig(Persistent("nas", "P:")));
        var hold = h.Probe.Hold(NasHostname);
        using var cancel = new CancellationTokenSource();

        var start = h.BeginStart(cancel.Token);
        await hold.Entered.WaitAsync(Guard);
        Assert.False(h.EventSource.Disposed);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Guard));

        // The system-event adapter and its source are gone, and so is rclone (bs-xpx3: a cancelled start is torn
        // down like a shutdown); a config reload or an rclone status change now reaches nothing.
        Assert.True(h.EventSource.Disposed);
        var provisioned = h.Provisioner.EnsureRemoteCalls.Count;
        h.ConfigStore.Publish(ConfigParser.Parse(ValidConfig(Persistent("nas", "P:"), Persistent("backup", "Q:")), "edit"));
        h.Launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        Assert.False(await h.RcloneService.RestartAsync());
        await h.Orchestrator.WhenRcloneReconciledAsync().WaitAsync(Guard);
        Assert.Equal(provisioned, h.Provisioner.EnsureRemoteCalls.Count);
    }

    // ----------------------------------------------------------------------------------------
    // Harness
    // ----------------------------------------------------------------------------------------

    private static string Persistent(string key, string drive) => $"""
        [hosts.{key}]
        display_name  = "{key}"
        hostname      = "{key}.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "C:/fake/identity"

          [hosts.{key}.mount]
          mode                 = "persistent"
          drive                = "{drive}"
          remote_path          = "/srv/share"
          vfs_cache_mode       = "writes"
          network_mode         = true
          idle_unmount_seconds = 0

          [hosts.{key}.session]
          autostart = false
          reconnect = false
          tmux      = false
          tab_color    = "#2D5F3F"
          color_scheme = "Campbell"

          [hosts.{key}.probe]
          interval_seconds = 60
          deep_probe       = true
        """;

    private static string ValidConfig(params string[] hostBlocks) =>
        "[global]\n\n" + string.Join("\n\n", hostBlocks);

    /// <summary>Holds one host's shallow probe open until the test releases it.</summary>
    private sealed class ProbeHold
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ShallowProbeOutcome> release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task;

        public void Signal() => entered.TrySetResult();

        public Task<ShallowProbeOutcome> Released => release.Task;

        public void Release(ShallowProbeOutcome outcome = ShallowProbeOutcome.Success) => release.TrySetResult(outcome);
    }

    private sealed class GatedProbe(FakeProbe inner) : IProbe
    {
        private readonly Dictionary<string, ProbeHold> holds = new(StringComparer.OrdinalIgnoreCase);

        public ProbeHold Hold(string hostname)
        {
            var hold = new ProbeHold();
            holds[hostname] = hold;
            return hold;
        }

        public void ReleaseAll()
        {
            foreach (var hold in holds.Values)
            {
                hold.Release();
            }
        }

        public async Task<ShallowProbeResult> ProbeShallowAsync(
            string hostname, int port, TimeSpan timeout, CancellationToken cancellationToken)
        {
            if (!holds.TryGetValue(hostname, out var hold))
            {
                return await inner.ProbeShallowAsync(hostname, port, timeout, cancellationToken).ConfigureAwait(false);
            }

            hold.Signal();
            var outcome = await hold.Released.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new ShallowProbeResult { Outcome = outcome, Elapsed = TimeSpan.Zero };
        }

        public Task<DeepProbeResult> ProbeDeepAsync(string hostKey, TimeSpan timeout, CancellationToken cancellationToken) =>
            inner.ProbeDeepAsync(hostKey, timeout, cancellationToken);

        public Task<DeepProbeResult> ProbeMountedAsync(string hostKey, TimeSpan timeout, CancellationToken cancellationToken) =>
            inner.ProbeMountedAsync(hostKey, timeout, cancellationToken);
    }

    /// <summary>Records every call, and can hold the next one open.</summary>
    private sealed class GatedProvisioner : IRcloneRemoteProvisioner
    {
        private readonly FakeRcloneRemoteProvisioner inner = new();
        private ProvisionHold? next;

        public List<string> EnsureRemoteCalls => inner.EnsureRemoteCalls;

        public ProvisionHold HoldNext() => next = new ProvisionHold();

        public async Task EnsureRemoteAsync(HostConfig host, CancellationToken cancellationToken)
        {
            await inner.EnsureRemoteAsync(host, cancellationToken).ConfigureAwait(false);
            var hold = Interlocked.Exchange(ref next, null);
            if (hold is not null)
            {
                hold.Signal();
                await hold.Released.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public Task EnsureAllRemotesAsync(BosunConfig config, CancellationToken cancellationToken) =>
            inner.EnsureAllRemotesAsync(config, cancellationToken);
    }

    private sealed class ProvisionHold
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => entered.Task;

        public Task Released => release.Task;

        public void Signal() => entered.TrySetResult();

        public void Release() => release.TrySetResult();
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly string root;
        private readonly FakeProbe fakeProbe = new();

        public FakeRcloneProcessLauncher Launcher { get; } = new();
        public FakeRcloneClient RcloneClient { get; } = new();
        public GatedProbe Probe { get; }
        public GatedProvisioner Provisioner { get; } = new();
        public FakeSystemEventSource EventSource { get; } = new();
        public FakeTimeProvider RcloneTime { get; } = new();
        public FakeTimeProvider SupervisorTime { get; } = new();
        public FakeTimeProvider AdapterTime { get; } = new();
        public FakeTimeProvider HealthTime { get; } = new();
        public ReloadableConfigStoreDouble ConfigStore { get; }
        public ServiceProvider Services { get; }
        public StartupOrchestrator Orchestrator { get; }

        public IAppHealth Health => Services.GetRequiredService<IAppHealth>();
        public MountSupervisor MountSupervisor => Services.GetRequiredService<MountSupervisor>();
        public RcloneProcessService RcloneService => Services.GetRequiredService<RcloneProcessService>();

        public Harness(string configText, bool withHealth = false, string? seedMountFor = null)
        {
            root = Path.Combine(Path.GetTempPath(), "bosun-tests", "startup-window", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            var configPath = Path.Combine(root, "hosts.toml");
            File.WriteAllText(configPath, configText);

            Probe = new GatedProbe(fakeProbe);
            ConfigStore = new ReloadableConfigStoreDouble(ConfigParser.Parse(configText, "initial"));

            if (seedMountFor is not null)
            {
                // A mount that survived a crash of the previous Bosun, serving its own remote: the
                // supervisor's start adopts it.
                var host = ConfigStore.Current.Hosts[seedMountFor];
                RcloneClient.SeedMount(new RcloneMountInfo
                {
                    Fs = RcloneRemoteNaming.MountFsFor(host),
                    MountPoint = host.Mount.Drive!,
                });
            }

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IHostConfigStore>(ConfigStore);
            services.AddSingleton<IRcloneClient>(RcloneClient);
            services.AddSingleton<IRcloneProcessLauncher>(Launcher);
            services.AddSingleton(sp => new RcloneProcessService(
                sp.GetRequiredService<IRcloneProcessLauncher>(),
                sp.GetRequiredService<IRcloneClient>(),
                new RcloneProcessServiceOptions
                {
                    RcloneRcPort = 5572,
                    RcloneConfigPath = Path.Combine(root, "rclone.conf"),
                    HealthCheckTimeout = TimeSpan.FromSeconds(10),
                    HealthCheckPollInterval = TimeSpan.FromMilliseconds(50),
                    RestartDelay = TimeSpan.FromSeconds(5),
                },
                RcloneTime,
                sp.GetRequiredService<ILogger<RcloneProcessService>>(),
                new RcloneRcCredential("bosun-test-user", "bosun-test-pass")));
            services.AddSingleton<IRcloneRemoteProvisioner>(Provisioner);
            services.AddSingleton<IProbe>(Probe);
            services.AddSingleton(sp => new MountSupervisor(
                sp.GetRequiredService<IHostConfigStore>(),
                sp.GetRequiredService<IRcloneClient>(),
                sp.GetRequiredService<IProbe>(),
                new FakeDriveTypeReader(),
                SupervisorTime,
                sp.GetRequiredService<ILogger<MountSupervisor>>()));
            services.AddSingleton<IMountSupervisor>(sp => sp.GetRequiredService<MountSupervisor>());
            services.AddSingleton<IFirstRunConfigBootstrapper, FirstRunConfigBootstrapper>();
            services.AddSingleton<IWinFspDetector>(new WinFspDetector(() => @"C:\WinFsp"));

            // Never a real path: FakeFragmentFileSystem keeps everything in memory.
            services.AddSingleton<IFragmentFileSystem>(new FakeFragmentFileSystem());
            services.AddSingleton(new FragmentWriterOptions { FragmentPath = Path.Combine(root, "fake-fragments", "bosun.json") });
            services.AddSingleton<IFragmentWriter, FragmentWriter>();
            services.AddSingleton(sp => new FragmentRewriteCoordinator(
                sp.GetRequiredService<IFragmentWriter>(),
                sp.GetRequiredService<IHostConfigStore>(),
                sp.GetRequiredService<ILogger<FragmentRewriteCoordinator>>()));

            // The system events: a fake source, and a fake clock for the adapter's suspend budget so
            // the test can see the adapter waiting without any real time passing.
            services.AddSingleton<ISystemEventSource>(EventSource);
            services.AddSingleton<TimeProvider>(AdapterTime);

            if (withHealth)
            {
                services.AddSingleton(new AppHealthService(HealthTime));
                services.AddSingleton<IAppHealth>(sp => sp.GetRequiredService<AppHealthService>());
                services.AddSingleton<IAppHealthReporter>(sp => sp.GetRequiredService<AppHealthService>());
            }

            Services = services.BuildServiceProvider();
            Orchestrator = new StartupOrchestrator(
                Services,
                new BosunHostOptions { LogDirectory = root, ConfigPath = configPath },
                Services.GetRequiredService<IFirstRunConfigBootstrapper>(),
                Services.GetRequiredService<IWinFspDetector>(),
                Services.GetRequiredService<ILogger<StartupOrchestrator>>());
        }

        public Task BeginStart(CancellationToken cancellationToken = default) => Orchestrator.StartAsync(cancellationToken);

        public HostMountSnapshot Snapshot(string hostKey) => MountSupervisor.GetSnapshot().Single(s => s.HostKey == hostKey);

        /// <summary>Raised on its own thread: the adapter blocks the raising thread until the drain
        /// confirms, which is what Windows' notification thread does.</summary>
        public Task RaiseSuspendAsync() => Task.Run(EventSource.RaiseSuspend);

        public async Task WaitForReadinessAsync(Func<StartupReadiness, bool> condition)
        {
            var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnChanged(object? sender, StartupReadinessChangedEventArgs e)
            {
                if (condition(e.Readiness))
                {
                    reached.TrySetResult();
                }
            }

            Orchestrator.ReadinessChanged += OnChanged;
            try
            {
                if (!condition(Orchestrator.Current))
                {
                    await reached.Task.WaitAsync(Guard);
                }
            }
            finally
            {
                Orchestrator.ReadinessChanged -= OnChanged;
            }
        }

        /// <summary>Everything the orchestrator has queued for the supervisor has run: its rclone
        /// reconcile has queued its commands, and a command of our own queued behind them has
        /// completed (the channel is FIFO).</summary>
        public async Task QuiesceAsync()
        {
            await Orchestrator.WhenRcloneReconciledAsync().WaitAsync(Guard);
            await MountSupervisor.RecordActivityAsync(MountSupervisor.GetSnapshot()[0].HostKey).WaitAsync(Guard);
        }

        public async ValueTask DisposeAsync()
        {
            // A start the test left held would keep the supervisor's channel busy, and the stop
            // below would wait behind it.
            Probe.ReleaseAll();
            try
            {
                await Orchestrator.StopAsync(CancellationToken.None).WaitAsync(Guard);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Harness teardown: StopAsync threw: {ex}");
            }

            await Services.DisposeAsync();
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
