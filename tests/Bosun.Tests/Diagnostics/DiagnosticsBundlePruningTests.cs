using System.Diagnostics;
using Bosun.Diagnostics;
using Bosun.Health;
using Bosun.Rclone;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Diagnostics.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;
using Bosun.Tests.UI.Tray.Fakes;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Diagnostics;

/// <summary>
/// bs-idzn: after a new bundle is written, old ones beyond a fixed number are deleted, and only ones that
/// Bosun itself wrote. Everything happens in a temp directory this test owns; the real
/// <c>%LOCALAPPDATA%\Bosun\diagnostics</c> is never named.
/// </summary>
public sealed class DiagnosticsBundlePruningTests : IDisposable
{
    // The new bundle is named from this clock, in local time, so it falls in October 2026 wherever the
    // test runs. Old files named January to September 2026 are older than it; 2030 names are newer.
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 15, 0, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bosun-idzn-prune-" + Guid.NewGuid().ToString("N"));
    private readonly string _output;
    private readonly string _logs;
    private readonly string _config;
    private readonly WarningLogger _logger = new();
    private readonly List<string> _junctions = [];
    private IDriveLister _drives = new FakeDriveLister();

    public DiagnosticsBundlePruningTests()
    {
        _output = Path.Combine(_root, "diagnostics");
        _logs = Path.Combine(_root, "logs");
        _config = Path.Combine(_root, "hosts.toml");
        Directory.CreateDirectory(_output);
        Directory.CreateDirectory(_logs);
        File.WriteAllText(_config, "[global]\nrclone_rc_port = 5572\n");
    }

    public void Dispose()
    {
        // A junction is removed on its own: deleting the folder that holds it recursively is what Bosun must never do.
        foreach (var junction in _junctions.Where(Directory.Exists))
        {
            Directory.Delete(junction, recursive: false);
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private DiagnosticsBundleBuilder CreateBuilder() => new(
        new DiagnosticsBundleOptions
        {
            OutputDirectory = _output,
            LogDirectory = _logs,
            ConfigPath = _config,
            RcPort = () => 5572,
        },
        new FakeAppHealth(AppHealth.Healthy),
        new FakeMountSupervisor(),
        new FakeRcloneClient(),
        new FakePortOwnerResolver(),
        new FakeProcessInspector(),
        new FakeProcessLister(),
        _drives,
        new FakeWindowsEventSource(),
        new FakeEnvironmentInfoSource(),
        credential: null,
        new FakeTimeProvider(Now),
        _logger);

    private string Touch(string name)
    {
        var path = Path.Combine(_output, name);
        File.WriteAllText(path, "old bundle");
        return path;
    }

    private static string Name(int month, int day, string suffix = "") =>
        $"bosun-diagnostics-2026{month:00}{day:00}-120000{suffix}.zip";

    private string[] Remaining() =>
        Directory.GetFileSystemEntries(_output).Select(Path.GetFileName).Order(StringComparer.Ordinal).ToArray()!;

    [Fact]
    public async Task Only_the_newest_bundles_are_kept_and_the_new_one_counts_as_one_of_them()
    {
        for (var day = 1; day <= 8; day++)
        {
            Touch(Name(1, day));
        }

        var result = await CreateBuilder().BuildAsync();

        Assert.Equal(DiagnosticsBundleBuilder.BundlesToKeep, Remaining().Length);
        Assert.Contains(Path.GetFileName(result.Path), Remaining());
        Assert.Equal([Name(1, 5), Name(1, 6), Name(1, 7), Name(1, 8), Path.GetFileName(result.Path)], Remaining());
    }

    [Fact]
    public async Task Nothing_is_deleted_while_there_are_no_more_than_the_limit()
    {
        for (var day = 1; day < DiagnosticsBundleBuilder.BundlesToKeep; day++)
        {
            Touch(Name(1, day));
        }

        await CreateBuilder().BuildAsync();

        Assert.Equal(DiagnosticsBundleBuilder.BundlesToKeep, Remaining().Length);
        Assert.Contains(Name(1, 1), Remaining());
    }

    [Fact]
    public async Task Age_comes_from_the_name_not_the_file_time_so_unzipping_or_copying_changes_nothing()
    {
        var oldest = Touch(Name(1, 1));
        for (var day = 2; day <= 8; day++)
        {
            Touch(Name(1, day));
        }

        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddDays(30));

        await CreateBuilder().BuildAsync();

        Assert.False(File.Exists(oldest));
        Assert.Contains(Name(1, 8), Remaining());
    }

    [Fact]
    public async Task A_second_bundle_in_the_same_second_sorts_after_the_first_and_ten_after_two()
    {
        // As text "-10" sorts before "-2", and "...120000.zip" after "...120000-2.zip".
        Touch(Name(1, 1));
        Touch(Name(1, 1, "-2"));
        Touch(Name(1, 1, "-3"));
        Touch(Name(1, 1, "-10"));
        Touch(Name(1, 2));
        Touch(Name(1, 3));

        var result = await CreateBuilder().BuildAsync();

        Assert.Equal(
            [Name(1, 1, "-10"), Name(1, 1, "-3"), Name(1, 2), Name(1, 3), Path.GetFileName(result.Path)],
            Remaining());
    }

    [Fact]
    public async Task The_new_bundle_is_never_deleted_even_when_its_name_sorts_oldest()
    {
        // A clock that went backwards: every existing name is newer than the bundle just written.
        for (var day = 1; day <= 6; day++)
        {
            Touch($"bosun-diagnostics-20300101-1200{day:00}.zip");
        }

        var result = await CreateBuilder().BuildAsync();

        Assert.True(File.Exists(result.Path));
        Assert.Equal(DiagnosticsBundleBuilder.BundlesToKeep, Remaining().Length);
        Assert.DoesNotContain("bosun-diagnostics-20300101-120001.zip", Remaining());
    }

    [Fact]
    public async Task Only_files_with_exactly_the_name_bosun_writes_are_touched()
    {
        for (var day = 1; day <= 8; day++)
        {
            Touch(Name(1, day));
        }

        var others = new[]
        {
            "bosun-diagnostics-20260101-120000.zip.tmp",
            "bosun-diagnostics-20260101-120000.zipx",
            "bosun-diagnostics-2026010-120000.zip",
            "bosun-diagnostics-20260101-120000-x.zip",
            "bosun-diagnostics-20260101-120000-2-3.zip",
            "bosun-diagnostics-20261301-120000.zip",
            "BOSUN-DIAGNOSTICS-20260215-120000.zip",
            "my-bosun-diagnostics-20260101-120000.zip",
            "bosun-diagnostics.zip",
            "notes.zip",
            "bosun-diagnostics-20260101-120000.txt",
        };
        foreach (var other in others)
        {
            Touch(other);
        }

        var nested = Path.Combine(_output, "archive");
        Directory.CreateDirectory(nested);
        File.WriteAllText(Path.Combine(nested, Name(1, 1)), "kept: nothing below the output directory is looked at");

        await CreateBuilder().BuildAsync();

        foreach (var other in others)
        {
            Assert.True(File.Exists(Path.Combine(_output, other)), $"{other} was deleted");
        }

        Assert.True(File.Exists(Path.Combine(nested, Name(1, 1))));
        for (var day = 1; day <= 8; day++)
        {
            Assert.Equal(day >= 5, File.Exists(Path.Combine(_output, Name(1, day))));
        }
    }

    [Fact]
    public async Task A_folder_or_a_junction_named_like_a_bundle_is_left_alone_with_everything_in_it_and_behind_it()
    {
        for (var day = 1; day <= 8; day++)
        {
            Touch(Name(1, day));
        }

        var folder = Path.Combine(_output, Name(2, 1));
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "inside.txt"), "inside");

        var target = Path.Combine(_root, "junction-target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "behind.txt"), "behind");
        var junction = Path.Combine(_output, Name(2, 2));
        CreateJunction(junction, target);
        _junctions.Add(junction);

        await CreateBuilder().BuildAsync();

        Assert.True(File.Exists(Path.Combine(folder, "inside.txt")));
        Assert.True(Directory.Exists(junction));
        Assert.True(File.Exists(Path.Combine(target, "behind.txt")));
        Assert.True(File.Exists(Path.Combine(junction, "behind.txt")));
    }

    [Fact]
    public async Task A_file_that_cannot_be_deleted_is_logged_and_the_bundle_still_succeeds()
    {
        var locked = Touch(Name(1, 1));
        Touch(Name(1, 2));
        for (var day = 3; day <= 8; day++)
        {
            Touch(Name(1, day));
        }

        // Another program has it open without sharing delete, as a zip viewer would.
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read);

        var result = await CreateBuilder().BuildAsync();

        Assert.True(File.Exists(result.Path));
        Assert.Empty(result.Problems);
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(Path.Combine(_output, Name(1, 2))));
        Assert.Contains(_logger.Warnings, w => w.Contains(Name(1, 1), StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_bundle_that_fails_to_build_costs_no_old_bundle()
    {
        for (var day = 1; day <= 8; day++)
        {
            Touch(Name(1, day));
        }

        using var cancel = new CancellationTokenSource();
        _drives = new CancellingDriveLister(cancel);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateBuilder().BuildAsync(cancel.Token));

        Assert.Equal(8, Remaining().Length);
        Assert.Empty(Directory.GetFiles(_output, "*.tmp"));
    }

    [Fact]
    public async Task An_output_folder_with_nothing_else_in_it_gets_just_the_new_bundle()
    {
        var result = await CreateBuilder().BuildAsync();

        Assert.Equal([Path.GetFileName(result.Path)], Remaining());
    }

    private static void CreateJunction(string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        process.WaitForExit();
        Assert.True(process.ExitCode == 0 && Directory.Exists(link), "could not create the test junction");
    }

    private sealed class CancellingDriveLister(CancellationTokenSource cancel) : IDriveLister
    {
        public IReadOnlyList<LogicalDriveEntry> GetDrives()
        {
            cancel.Cancel();
            return [];
        }
    }

    private sealed class WarningLogger : ILogger<DiagnosticsBundleBuilder>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
