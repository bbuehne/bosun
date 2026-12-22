using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI.HostEditor;

/// <summary>
/// bs-2yxh: the scenario end to end through the real <see cref="HostConfigWriter"/> and
/// <see cref="HostConfigStore"/> (fake file watcher and clock; the file is under a per-test temp
/// directory, never a real hosts.toml). Add host, name it one thing, change the short name to an
/// existing host's key, save: the existing host must survive and the user must be told on the
/// short-name field.
/// </summary>
public sealed class HostEditorControllerDuplicateKeyTests : IDisposable
{
    private const string OneHostToml = """
        [global]
        rclone_rc_port                  = 5599
        probe_timeout_seconds           = 7
        failures_before_unmount         = 4
        backoff_seconds                 = [3, 9, 27]
        mounted_probe_interval_seconds  = 45
        suspend_unmount_timeout_seconds = 6
        start_with_windows              = false

        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode                 = "persistent"
          drive                = "N:"
          remote_path          = "/volume1/share"
          vfs_cache_mode       = "writes"
          network_mode         = true
          idle_unmount_seconds = 0

          [hosts.nas.session]
          autostart    = false
          reconnect    = true
          tmux         = false
          tab_color    = "#2D5F3F"
          color_scheme = "Campbell"

          [hosts.nas.probe]
          interval_seconds = 60
          deep_probe       = true
        """;

    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "host-editor-duplicate-key", Guid.NewGuid().ToString("N"));

    private readonly HostConfigStore _store;
    private readonly HostEditorController _controller;
    private readonly string _configPath;

    public HostEditorControllerDuplicateKeyTests()
    {
        Directory.CreateDirectory(_tempDirectory);
        _configPath = Path.Combine(_tempDirectory, "hosts.toml");
        File.WriteAllText(_configPath, OneHostToml);

        _store = HostConfigStore.Load(
            "hosts.toml",
            new FakeConfigFileReader { Content = OneHostToml },
            new FakeConfigFileWatcher(),
            new FakeTimeProvider(),
            AlwaysExists,
            new HostConfigStoreOptions());
        var writer = new HostConfigWriter(_configPath, _store, AlwaysExists, new RecordingDelayTimeProvider());
        _controller = new HostEditorController(writer, _store);
    }

    public void Dispose()
    {
        _store.Dispose();
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private HostFormModel NewHostForm(string key)
    {
        var form = _controller.CreateNewHostForm(key);
        form.Mode = MountMode.None; // the new-host defaults carry no drive letter or remote path
        form.Hostname = "nas2.example.internal";
        form.User = "someuser";
        form.IdentityFile = "~/.ssh/id_ed25519";
        return form;
    }

    [Fact]
    public async Task SaveAsync_NewHostWhoseShortNameWasChangedToAnExistingKey_IsRefusedOnTheKeyFieldAndTheFileIsUnchanged()
    {
        var before = File.ReadAllBytes(_configPath);
        var form = NewHostForm("nas2");
        form.Key = "nas";

        var result = await _controller.SaveAsync(form);

        Assert.False(result.Succeeded);
        var error = Assert.Single(result.FieldErrors);
        Assert.Equal(HostFormFieldId.Key, error.Field);
        Assert.Equal(before, File.ReadAllBytes(_configPath));
        Assert.Equal("nas.example.internal", _store.Current.Hosts["nas"].Hostname);
        Assert.Single(_store.Current.Hosts);
    }

    [Fact]
    public async Task SaveAsync_NewHostWithAFreeKey_IsAdded()
    {
        var result = await _controller.SaveAsync(NewHostForm("nas2"));

        Assert.True(result.Succeeded, result.GeneralError);
        Assert.Equal(2, _store.Current.Hosts.Count);
    }

    [Fact]
    public async Task SaveAsync_EditOfAnExistingHost_StillSavesUnderItsOwnKey()
    {
        var form = HostEditorController.CreateEditForm(_store.Current.Hosts["nas"]);
        form.Hostname = "nas-v2.example.internal";

        var result = await _controller.SaveAsync(form);

        Assert.True(result.Succeeded, result.GeneralError);
        Assert.Equal("nas-v2.example.internal", _store.Current.Hosts["nas"].Hostname);
        Assert.Single(_store.Current.Hosts);
    }
}
