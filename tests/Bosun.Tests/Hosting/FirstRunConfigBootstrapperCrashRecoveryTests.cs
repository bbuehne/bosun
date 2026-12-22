using Bosun.Hosting;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Hosting;

/// <summary>
/// bs-425x. <c>File.Replace</c> is two renames, so a crash between them leaves no <c>hosts.toml</c>, the
/// user's file as <c>hosts.toml.bak</c> and the new text in <c>.hosts.toml.tmp-*</c>. The bootstrapper must
/// not mistake that for a first run: writing the template would let the next save put the template in
/// <c>.bak</c> and lose the configuration. Every case runs in its own temp directory.
/// </summary>
public sealed class FirstRunConfigBootstrapperCrashRecoveryTests : IDisposable
{
    private const string Original = "# the user's file\n[global]\nrclone_rc_port = 5599\n";
    private const string NewText = "# the interrupted save's text\n";
    private const string TempName = ".hosts.toml.tmp-0123456789abcdef";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bosun-tests", "first-run-crash", Guid.NewGuid().ToString("N"));
    private readonly RecordingLog _log = new();

    private string Config => Path.Combine(_root, "hosts.toml");
    private string Backup => Config + ".bak";
    private string Temp => Path.Combine(_root, TempName);

    public FirstRunConfigBootstrapperCrashRecoveryTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        foreach (var file in Directory.GetFiles(_root))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    private string[] Names => Directory.GetFileSystemEntries(_root).Select(Path.GetFileName).Order().ToArray()!;

    private bool EnsureConfig() => new FirstRunConfigBootstrapper(_log).EnsureConfigExists(Config);

    [Fact]
    public void ACrashBetweenTheTwoRenames_RestoresTheBackup_AndWritesNoTemplate()
    {
        File.WriteAllText(Backup, Original);
        File.WriteAllText(Temp, NewText);

        var firstRun = EnsureConfig();

        Assert.False(firstRun);
        Assert.Equal(Original, File.ReadAllText(Config));
        Assert.Equal(["hosts.toml"], Names); // the backup was renamed, the stale temp file removed
        Assert.Contains(_log.Warnings, w => w.Contains(Backup, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ACrashSignature_WithAFailingRename_FailsNamingTheBackup_AndWritesNoTemplate()
    {
        File.WriteAllText(Backup, Original);
        File.WriteAllText(Temp, NewText);

        using (new FileStream(Backup, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var ex = Assert.ThrowsAny<IOException>(() => EnsureConfig());
            Assert.Contains(Backup, ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        Assert.False(File.Exists(Config), "no template may be written over a configuration that could not be restored");
        Assert.Equal(Original, File.ReadAllText(Backup));
        Assert.Equal(NewText, File.ReadAllText(Temp)); // nothing is cleaned up while the file is still missing
    }

    [Fact]
    public void ABackupWithoutALeftoverTempFile_IsADeliberateDelete_AndGetsTheTemplate()
    {
        File.WriteAllText(Backup, Original);

        var firstRun = EnsureConfig();

        Assert.True(firstRun);
        Assert.Contains("[global]", File.ReadAllText(Config), StringComparison.Ordinal);
        Assert.Equal(Original, File.ReadAllText(Backup));
    }

    [Fact]
    public void ALeftoverTempFileWithoutABackup_GetsTheTemplate_AndTheTempFileIsRemoved()
    {
        File.WriteAllText(Temp, NewText);

        var firstRun = EnsureConfig();

        Assert.True(firstRun);
        Assert.Equal(["hosts.toml"], Names);
    }

    [Fact]
    public void NothingAtAll_GetsTheTemplate()
    {
        Assert.True(EnsureConfig());
        Assert.Equal(["hosts.toml"], Names);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void WhenHostsTomlIsThere_ItIsNeverTouched_ABackupIsKept_AndLeftoverTempFilesAreRemoved(bool withBackup, bool withTemp)
    {
        File.WriteAllText(Config, Original);
        if (withBackup)
        {
            File.WriteAllText(Backup, "# older\n");
        }

        if (withTemp)
        {
            File.WriteAllText(Temp, NewText);
        }

        var firstRun = EnsureConfig();

        Assert.False(firstRun);
        Assert.Equal(Original, File.ReadAllText(Config));
        Assert.Equal(withBackup, File.Exists(Backup));
        Assert.False(File.Exists(Temp));
        Assert.Empty(_log.Warnings);
    }

    [Fact]
    public void AStaleTempFileFromAnOlderCrash_IsRemovedOnceHostsTomlIsInPlace_SoItCannotMeetALaterDeliberateDelete()
    {
        File.WriteAllText(Config, Original);
        File.WriteAllText(Backup, "# older\n");
        File.WriteAllText(Temp, NewText);
        EnsureConfig();

        File.Delete(Config); // the user deletes the file on purpose

        var firstRun = EnsureConfig();

        Assert.True(firstRun, "a stale temp file must not turn a deliberate delete into a restore");
        Assert.Contains("[global]", File.ReadAllText(Config), StringComparison.Ordinal);
    }

    private sealed class RecordingLog : ILogger<FirstRunConfigBootstrapper>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
