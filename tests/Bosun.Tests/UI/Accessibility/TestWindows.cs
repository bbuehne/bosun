using System.Windows;
using Bosun.Configuration;
using Bosun.Health;
using Bosun.Import;
using Bosun.Status;
using Bosun.Tests.UI.Fakes;
using Bosun.Tests.UI.HostEditor.Fakes;
using Bosun.Tests.UI.Tray.Fakes;
using Bosun.UI;
using Bosun.UI.Banner;
using Bosun.UI.HostEditor;
using Bosun.UI.Tray;
using FakeHostConfigStore = Bosun.Tests.UI.HostEditor.Fakes.FakeHostConfigStore;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>
/// The application's windows, built with fakes (bs-4shq): no file, registry, process, drive or
/// <c>hosts.toml</c> is touched, and none is shown. Call from inside <see cref="StaWpf.Run"/>.
/// </summary>
internal static class TestWindows
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>One of each window, in the states that show the most controls.</summary>
    public static IEnumerable<Window> EveryWindow()
    {
        yield return MainWindowWithHostsAndBanner();
        yield return MainWindowWithNoHosts();
        yield return NewHostEditor(notice: "Imported from PuTTY. The key was not converted.");
        yield return NewImportWindow();
        yield return NewKeyPrompt();
    }

    // ---- host editor ----------------------------------------------------------------------------------

    public static (HostEditorController Controller, BosunConfig Config) EditorParts(params HostConfig[] hosts)
    {
        var config = new BosunConfig { Global = new GlobalConfig(), Hosts = hosts.ToDictionary(h => h.Key) };
        return (new HostEditorController(new FakeHostConfigWriter(), new FakeHostConfigStore(config)), config);
    }

    public static HostEditorWindow NewHostEditor(HostFormModel? model = null, string? notice = null)
    {
        var (controller, config) = EditorParts();
        return new HostEditorWindow(
            controller,
            new FakePicker(),
            HostEditorController.BuildDriveLetterOptions(config, new HashSet<string> { "C" }, editingHostKey: null),
            model ?? controller.CreateNewHostForm("nas"),
            notice);
    }

    public static HostEditorWindow ExistingHostEditor()
    {
        var host = ImportRig.Host("nas", "nas.example.test", "alice");
        var (controller, config) = EditorParts(host);
        return new HostEditorWindow(
            controller,
            new FakePicker(),
            HostEditorController.BuildDriveLetterOptions(config, new HashSet<string>(), editingHostKey: "nas"),
            HostEditorController.CreateEditForm(host));
    }

    public static HostKeyPromptWindow NewKeyPrompt()
    {
        var (controller, _) = EditorParts();
        return new HostKeyPromptWindow(controller);
    }

    // ---- import window --------------------------------------------------------------------------------

    public static ImportWindow NewImportWindow()
    {
        var window = new ImportWindow(new ImportRig().Controller, new FakeImportPicker(), new FakeDestinationPicker());
        window.EntriesListView.ItemsSource = new[]
        {
            new ImportEntry { Source = ImportSource.Putty, Name = "nas", Host = "nas.example.test", User = "alice", Port = "22", IsSelectable = true },
            new ImportEntry { Source = ImportSource.Putty, Name = "old", Host = "old.example.test", Note = "Uses a password; Bosun needs a key." },
        };
        return window;
    }

    // ---- main window ----------------------------------------------------------------------------------

    public static MainWindow MainWindowWithHostsAndBanner()
    {
        var window = NewMainWindow(
            [HostRowFactory.Mounted(), HostRowFactory.Parked(), HostRowFactory.Unreachable(), HostRowFactory.MountFailing()],
            TwoIssues());
        ((HealthBannerViewModel)window.HealthBanner.DataContext).IsExpanded = true;
        return window;
    }

    /// <summary>One host and one issue: a faulted or a degraded banner.</summary>
    public static MainWindow MainWindowWithBanner(bool faulted)
    {
        var issue = new HealthIssue(
            HealthIssueCodes.RcloneNotRunning,
            faulted ? HealthLevel.Faulted : HealthLevel.Degraded,
            "rclone is not running",
            "It never reported healthy.",
            T0);
        return NewMainWindow([HostRowFactory.Mounted()], new AppHealth { Level = issue.Severity, Issues = [issue] });
    }

    public static MainWindow MainWindowWithNoHosts()
    {
        var window = NewMainWindow([], AppHealth.Healthy);
        var (controller, config) = EditorParts();
        window.ConfigureHostEditor(
            controller,
            new FakeHostConfigStore(config),
            new FakePicker(),
            new FakeLetters(),
            new ImportRig().Controller,
            new FakeImportPicker(),
            new FakeDestinationPicker());
        window.ConfigureEmptyState(@"X:\fake\hosts.toml", new FakeHostConfigStore(config));
        return window;
    }

    private static MainWindow NewMainWindow(IReadOnlyList<HostStatusRow> rows, AppHealth health)
    {
        var window = new MainWindow();
        var snapshot = new StatusSnapshot
        {
            Rows = rows,
            Health = AggregateHealth.Degraded,
            RecentTransitions = [],
            CapturedAtUtc = T0,
        };
        window.Configure(
            new StatusModel(snapshot),
            new HostActionDispatcher(new FakeMountSupervisor(), new FakeExternalLauncher()),
            new FixedHealth(health));
        return window;
    }

    private static AppHealth TwoIssues() => new()
    {
        Level = HealthLevel.Faulted,
        Issues =
        [
            new HealthIssue(HealthIssueCodes.RcloneNotRunning, HealthLevel.Faulted, "rclone is not running", "It never reported healthy.", T0),
            new HealthIssue(HealthIssueCodes.WatchdogRestarted, HealthLevel.Degraded, "Bosun restarted itself", "It had stopped answering.", T0),
        ],
    };

    // ---- fakes ----------------------------------------------------------------------------------------

    private sealed class FakePicker : IIdentityFilePicker
    {
        public string? PickIdentityFile(string? initialDirectory) => null;
    }

    private sealed class StatusModel(StatusSnapshot snapshot) : IStatusReadModel
    {
        public StatusSnapshot Current { get; } = snapshot;

#pragma warning disable CS0067 // never raised: a snapshot that does not change
        public event EventHandler? Changed;
#pragma warning restore CS0067

        public void Start() { }

        public void Stop() { }

        public void Dispose() { }
    }

    private sealed class FixedHealth(AppHealth value) : IAppHealth
    {
        public AppHealth Current => value;

#pragma warning disable CS0067 // never raised
        public event EventHandler<AppHealthChangedEventArgs>? Changed;
#pragma warning restore CS0067
    }

    private sealed class FakeLetters : IDriveLetterInspector
    {
        public IReadOnlySet<string> InUseLetters() => new HashSet<string>();
    }

    private sealed class FakeImportPicker : IImportFilePicker
    {
        public string? PickFile(string title, string filter) => null;
    }

    private sealed class FakeDestinationPicker : IKeyDestinationPicker
    {
        public string? PickDestination(string? suggestedPath) => null;
    }
}
