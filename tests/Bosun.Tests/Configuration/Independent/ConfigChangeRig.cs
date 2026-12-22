using System.Text;
using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// bs-425x. A store and a writer over one real temp <c>hosts.toml</c>, with a fake watcher and fake time,
/// and a hook at every point where a save can be interrupted from outside: before and after each read of
/// the file, during validation, and in each wait between attempts to replace a file.
/// </summary>
internal sealed class ConfigChangeRig : IDisposable
{
    /// <summary>Long enough for the debounce and every read retry of one reload.</summary>
    public static readonly TimeSpan WholeReload = TimeSpan.FromSeconds(5);

    public static readonly string BaseText = "# written by hand\n[global]\nrclone_rc_port = 5599\n" + HostToml("nas", "N:");

    private Action? _duringValidation;

    private ConfigChangeRig(string directory, byte[] initial, bool realWatcher)
    {
        DirectoryPath = directory;
        ConfigPath = Path.Combine(directory, "hosts.toml");
        BackupPath = ConfigPath + ".bak";
        Directory.CreateDirectory(directory);
        File.WriteAllBytes(ConfigPath, initial);

        IConfigFileWatcher watcher = realWatcher ? new FileSystemConfigWatcher(ConfigPath) : Watcher;
        Store = HostConfigStore.Load(ConfigPath, Reader, watcher, Time, _ => true);
        Store.ConfigChanged += (_, e) => Changes.Add(e.Config);
        Store.ConfigReloadFailed += (_, e) => Failures.Add(e);
        Writer = new HostConfigWriter(ConfigPath, Store, IdentityFileExists, WriterTime);
    }

    public string DirectoryPath { get; }
    public string ConfigPath { get; }
    public string BackupPath { get; }
    public HostConfigStore Store { get; }
    public HostConfigWriter Writer { get; }
    public HookedReader Reader { get; } = new();
    public FakeConfigFileWatcher Watcher { get; } = new();
    public FakeTimeProvider Time { get; } = new();
    public RecordingDelayTimeProvider WriterTime { get; } = new();
    public List<BosunConfig> Changes { get; } = [];
    public List<ConfigReloadFailedEventArgs> Failures { get; } = [];

    public static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "bosun-tests", "config-change-independent", Guid.NewGuid().ToString("N"));

    public static ConfigChangeRig Start(string? text = null) => Start(new UTF8Encoding(false).GetBytes(text ?? BaseText));

    public static ConfigChangeRig Start(byte[] initial) => new(NewDirectory(), initial, realWatcher: false);

    /// <summary>The same rig on the production file watcher. The debounce still runs on fake time.</summary>
    public static ConfigChangeRig StartWithRealWatcher() =>
        new(NewDirectory(), new UTF8Encoding(false).GetBytes(BaseText), realWatcher: true);

    /// <summary>Runs once, in the writer's next validation of a candidate.</summary>
    public void OnceDuringValidation(Action action) => _duringValidation = action;

    private bool IdentityFileExists(string path)
    {
        Interlocked.Exchange(ref _duringValidation, null)?.Invoke();
        return true;
    }

    public void RaiseAndReload()
    {
        Watcher.RaiseChanged();
        Time.Advance(WholeReload);
    }

    public byte[]? ConfigBytes => File.Exists(ConfigPath) ? File.ReadAllBytes(ConfigPath) : null;

    public byte[]? BackupBytes => File.Exists(BackupPath) ? File.ReadAllBytes(BackupPath) : null;

    public BosunConfig ConfigOnDisk => ConfigParser.Parse(File.ReadAllText(ConfigPath), "on disk");

    /// <summary>Everything in the directory that is neither the config nor its one backup.</summary>
    public string[] Strays =>
        Directory.GetFileSystemEntries(DirectoryPath)
            .Where(p => p != ConfigPath && p != BackupPath)
            .Select(p => Path.GetFileName(p)!)
            .Order()
            .ToArray();

    public static HostConfig Host(string key, string drive, string? displayName = null) =>
        ConfigParser.Parse("[global]\n" + HostToml(key, drive, displayName), "host").Hosts[key];

    public static string HostToml(string key, string drive, string? displayName = null) =>
        $"""

        [hosts.{key}]
        display_name  = "{displayName ?? "Host " + key}"
        hostname      = "{key}.example.com"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_example"

        [hosts.{key}.mount]
        mode                 = "on-demand"
        drive                = "{drive}"
        remote_path          = "/srv/{key}"
        vfs_cache_mode       = "writes"
        network_mode         = true
        idle_unmount_seconds = 0

        [hosts.{key}.session]
        autostart    = false
        reconnect    = true
        tmux         = false
        tab_color    = "#2D5F3F"
        color_scheme = "Campbell"

        [hosts.{key}.probe]
        interval_seconds = 60
        deep_probe       = true

        """.ReplaceLineEndings("\n");

    public static void AssertSucceeded(HostConfigWriteResult result) =>
        Assert.True(result.Succeeded, $"Error='{result.Error}' Validation=[{string.Join("; ", result.ValidationErrors)}]");

    /// <summary>A refusal the user can act on: it failed, for a reason that is not "your host is invalid",
    /// and it names the file.</summary>
    public void AssertRefusedClearly(HostConfigWriteResult result)
    {
        Assert.False(result.Succeeded, "the save reported success");
        Assert.Empty(result.ValidationErrors);
        Assert.Contains(ConfigPath, result.Error, StringComparison.OrdinalIgnoreCase);
    }

    public void Dispose()
    {
        Store.Dispose();
        if (!Directory.Exists(DirectoryPath))
        {
            return;
        }

        foreach (var file in Directory.GetFiles(DirectoryPath))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(DirectoryPath, recursive: true);
    }

    /// <summary>The production reader, with one-shot hooks around each read, numbered from the last
    /// <see cref="ResetCount"/>.</summary>
    internal sealed class HookedReader : IConfigFileReader
    {
        private readonly FileConfigReader _inner = new();
        private int _count;
        private Action<int>? _before;
        private Action<int>? _after;

        public void ResetCount() => Volatile.Write(ref _count, 0);

        /// <summary>Runs <paramref name="action"/> once, just before read <paramref name="number"/>.</summary>
        public void BeforeRead(int number, Action action) => _before = Once(number, action);

        /// <summary>Runs <paramref name="action"/> once, after read <paramref name="number"/> got its text and
        /// before the caller sees it.</summary>
        public void AfterRead(int number, Action action) => _after = Once(number, action);

        public string ReadAllText(string path)
        {
            var number = Interlocked.Increment(ref _count);
            _before?.Invoke(number);
            var text = _inner.ReadAllText(path);
            _after?.Invoke(number);
            return text;
        }

        private static Action<int> Once(int number, Action action)
        {
            var armed = 1;
            return n =>
            {
                if (n == number && Interlocked.Exchange(ref armed, 0) == 1)
                {
                    action();
                }
            };
        }
    }
}
