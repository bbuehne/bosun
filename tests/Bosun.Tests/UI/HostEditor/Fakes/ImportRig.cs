using Bosun.Configuration;
using Bosun.Import;
using Bosun.Tests.Import;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.UI.HostEditor.Fakes;

/// <summary>A scripted <see cref="IPpkImporter"/>: records what it was asked and writes nothing.</summary>
internal sealed class FakePpkImporter : IPpkImporter
{
    public List<string> Inspected { get; } = [];

    public List<(string Ppk, string Destination)> Imported { get; } = [];

    public PpkImportResult InspectResult { get; set; } =
        new() { Status = PpkImportStatus.Converted, Message = "ok", Algorithm = "ssh-ed25519" };

    public PpkImportResult? ImportResult { get; set; }

    /// <summary>Runs while the key is read (a test closes the window here).</summary>
    public Action? OnInspect { get; set; }

    public PpkImportResult Inspect(string ppkPath)
    {
        Inspected.Add(ppkPath);
        OnInspect?.Invoke();
        return InspectResult;
    }

    public Task<PpkImportResult> InspectAsync(string ppkPath, CancellationToken cancellationToken = default) =>
        Task.FromResult(Inspect(ppkPath));

    public PpkImportResult Import(string ppkPath, string destinationPath)
    {
        Imported.Add((ppkPath, destinationPath));
        return ImportResult ?? new PpkImportResult
        {
            Status = PpkImportStatus.Converted,
            Message = "written",
            Algorithm = "ssh-ed25519",
            DestinationPath = destinationPath,
        };
    }

    // Like the real converter (which runs on a worker with the token), a token that is already cancelled stops it
    // before it writes. That is what lets a test tell "the write ignores the window closing" from "it does not".
    public Task<PpkImportResult> ImportAsync(string ppkPath, string destinationPath, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Import(ppkPath, destinationPath));
    }
}

/// <summary>Scripted answers for <see cref="IImportPrompts"/>; records every question.</summary>
internal sealed class ScriptedPrompts : IImportPrompts
{
    public bool Accept { get; set; } = true;

    /// <summary>The paths the "save dialog" returns, in order; null entries are a cancel. When it runs
    /// out the dialog cancels.</summary>
    public Queue<string?> Destinations { get; } = new();

    public List<KeyConversionOffer> Offers { get; } = [];

    public List<string?> DestinationSuggestions { get; } = [];

    public List<string> Problems { get; } = [];

    public int WriteStarted { get; private set; }

    public int WriteFinished { get; private set; }

    /// <summary>Runs when the save dialog is shown, before it answers (a test cancels a token here).</summary>
    public Action? OnPickDestination { get; set; }

    public bool OfferKeyConversion(KeyConversionOffer offer)
    {
        Offers.Add(offer);
        return Accept;
    }

    public string? PickKeyDestination(string? suggestedPath)
    {
        DestinationSuggestions.Add(suggestedPath);
        OnPickDestination?.Invoke();
        return Destinations.Count > 0 ? Destinations.Dequeue() : null;
    }

    public void ShowProblem(string message) => Problems.Add(message);

    public void KeyWriteStarted() => WriteStarted++;

    public void KeyWriteFinished() => WriteFinished++;
}

internal sealed class FakeBitviseParser(Func<byte[], BitviseImportResult> parse) : IBitviseProfileParser
{
    public BitviseImportResult Parse(byte[] data) => parse(data);
}

/// <summary>
/// Everything the import flow touches, as fakes: files, registry, ssh, the key converter, the machine
/// facts and the configuration. Nothing here reaches the real disk, registry, user profile or a process.
/// </summary>
internal sealed class ImportRig
{
    public const string Home = @"X:\fake\home";
    public const string AppData = @"X:\fake\appdata";
    public const string FallbackFolder = @"X:\fake\home\AppData\Local\Bosun\keys";
    public const string RclonePath = @"X:\fake\rclone.conf";
    public const string WindowsUser = "winuser";

    public FakeImportFiles Files { get; } = new();

    public FakeRegistry Registry { get; } = new();

    public FakeSshDumper Dumper { get; set; } = new(_ => SshDumpResult.Failed("ssh was not expected to run"));

    public FakePpkImporter Ppk { get; } = new();

    public FakeBitviseParser BitviseParser { get; set; } =
        new(_ => BitviseImportResult.Ok("bitvise.example.test", "carol", 22, "Tunnelier 9.51"));

    public Dictionary<string, byte[]> BitviseFiles { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> BitviseReads { get; } = [];

    /// <summary>Paths <see cref="ImportEnvironment.PathExists"/> reports as existing (files and folders).</summary>
    public HashSet<string> Existing { get; } = new(StringComparer.OrdinalIgnoreCase);

    public HashSet<char> NetworkDrives { get; } = [];

    public List<string> FoldersEnsured { get; } = [];

    public string? EnsureFolderFailure { get; set; }

    public BosunConfig Config { get; set; } = new() { Global = new GlobalConfig(), Hosts = new Dictionary<string, HostConfig>() };

    public ImportHostsController Controller => _controller ??= Build();

    private ImportHostsController? _controller;

    private ImportHostsController Build() => new(
        new ImportServices
        {
            OpenSsh = new OpenSshConfigImporter(Files, Dumper, Home),
            FileZilla = new FileZillaSiteImporter(Files),
            Putty = new PuttyRegistryImporter(Registry),
            WinScp = new WinScpImporter(Registry, Files, _ => null),
            Rclone = new RcloneConfigImporter(Files),
            Bitvise = BitviseParser,
            Ppk = Ppk,
            ReadBitviseProfile = (path, _) =>
            {
                BitviseReads.Add(path);
                return Task.FromResult(BitviseFiles.TryGetValue(path, out var bytes)
                    ? new BitviseProfileReadResult { Bytes = bytes }
                    : new BitviseProfileReadResult { Error = "Could not read it." });
            },
        },
        new ImportEnvironment
        {
            UserProfileDirectory = Home,
            AppDataDirectory = AppData,
            KeyFallbackFolder = FallbackFolder,
            WindowsUserName = WindowsUser,
            RcloneConfigPath = () => RclonePath,
            PathExists = path => Existing.Contains(path),
            EnsureFolder = folder =>
            {
                FoldersEnsured.Add(folder);
                if (EnsureFolderFailure is null)
                {
                    Existing.Add(folder);
                }

                return EnsureFolderFailure;
            },
            IsNetworkDrive = letter => NetworkDrives.Contains(letter),
        },
        () => Config);

    public static HostConfig Host(
        string key, string hostname, string user, int port = 22, MountMode mode = MountMode.OnDemand, string? drive = "D:") => new()
    {
        Key = key,
        DisplayName = key.ToUpperInvariant(),
        Hostname = hostname,
        Port = port,
        User = user,
        IdentityFile = @"C:\keys\id",
        Mount = new MountConfig { Mode = mode, Drive = drive, RemotePath = "/", VfsCacheMode = "writes", NetworkMode = true, IdleUnmountSeconds = 0 },
        Session = new SessionConfig { Autostart = false, Reconnect = true, Tmux = false, TabColor = "#2D5F3F", ColorScheme = "Campbell" },
        Probe = new ProbeConfig { IntervalSeconds = 60, DeepProbe = true },
    };

    public ImportRig WithHosts(params HostConfig[] hosts)
    {
        Config = new BosunConfig { Global = new GlobalConfig(), Hosts = hosts.ToDictionary(h => h.Key) };
        return this;
    }

    /// <summary>A fake ssh -G output for one host.</summary>
    public static string Dump(string hostname = "nas.example.test", string user = "alice", int port = 22, string? identityFile = null) =>
        $"hostname {hostname}\nuser {user}\nport {port}\n" + (identityFile is null ? string.Empty : $"identityfile {identityFile}\n");
}
