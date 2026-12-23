using System.IO.Compression;
using System.Text;
using Bosun.Diagnostics;
using Bosun.Health;
using Bosun.Hosting;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Supervisor;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Diagnostics.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;
using Bosun.Tests.UI.Tray.Fakes;

namespace Bosun.Tests.Diagnostics;

/// <summary>
/// bs-idzn: <c>summary.txt</c> says which personal details are still in the bundle, and this class holds
/// that text to what the collectors really write. One bundle is built from a machine in which every kind
/// of personal detail and every kind of secret has been planted somewhere it could be collected. Then:
/// every detail the notice says is kept is found in exactly the files it names; every secret is found in
/// none; and no file the bundle writes is missing from the notice. Fakes and a temp directory only.
/// </summary>
public sealed class DiagnosticsBundlePrivacyTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 10, 1, 15, 0, 0, TimeSpan.Zero);

    private const string RcUser = "planted-rcuser-7f3a";
    private const string RcPassword = "PlantedRcPw+/Zq9=Secret";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "bosun-idzn-privacy-" + Guid.NewGuid().ToString("N"));
    private readonly string _keyFile;
    private readonly string _bootstrapLog;
    private readonly string _envName = "BOSUN_PLANTED_ENV_" + Guid.NewGuid().ToString("N");

    // What the key file and the environment hold. Neither may ever reach the zip.
    private const string KeyFileContent = "planted-keyfile-content-4d2c";
    private const string EnvValue = "planted-environment-value-6e1b";

    public DiagnosticsBundlePrivacyTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        Directory.CreateDirectory(Path.Combine(_root, "planted-keys-97"));
        _keyFile = Path.Combine(_root, "planted-keys-97", "id_planted");
        File.WriteAllText(_keyFile, "-----BEGIN OPENSSH PRIVATE KEY-----\n" + KeyFileContent + "\n-----END OPENSSH PRIVATE KEY-----\n");
        _bootstrapLog = Path.Combine(_root, "temp", "Bosun", "bootstrap-failures.log");
        Directory.CreateDirectory(Path.GetDirectoryName(_bootstrapLog)!);
        Environment.SetEnvironmentVariable(_envName, EnvValue);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(_envName, null);
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ---- the plan: where each kind of personal detail is planted and where it must come out -------------

    private sealed record Plant(string Marker, params string[] Files);

    private static readonly Dictionary<string, Plant[]> KeptPlants = new()
    {
        ["host-key"] = [new("planted-hostkey-91", "config.redacted.toml", "hosts.json", "summary.txt", "rclone-mounts.json", "logs/")],
        ["host-address"] = [new("planted-hostaddr-93.example.net", "config.redacted.toml", "logs/")],
        ["user-names"] = [new("planted-sshuser-95", "config.redacted.toml", "logs/")],
        ["key-paths"] = [new("planted-keys-97", "config.redacted.toml", "logs/")],
        ["remote-folders"] = [new("planted-folder-77", "config.redacted.toml", "rclone-mounts.json", "summary.txt", "logs/")],
        ["drive-letters"] = [new("Q:", "drives.json", "summary.txt")],
        ["remote-sessions"] =
        [
            new("planted-tunnel-105.example.com", "config.redacted.toml"),
            new("planted-team-107.cloudflareaccess.com", "config.redacted.toml"),
            new("planted-audience-109", "config.redacted.toml"),
            new("planted-person-111@example.com", "config.redacted.toml"),
            new("planted-devarea-113", "config.redacted.toml"),
        ],
        ["comments"] = [new("planted-comment-115", "config.redacted.toml")],
        ["windows-user"] = [new("planted-winuser-117", "processes.json", "events.json", "logs/")],
        ["programs"] =
        [
            new("planted-cmdline-119", "processes.json"),
            new("2026-09-28T08:00:00", "processes.json", "summary.txt"),
        ],
        ["messages"] =
        [
            new("planted-mountfail-121", "hosts.json", "summary.txt"),
            new("planted-healthdetail-122", "health.json", "summary.txt"),
            new("planted-startuperr-123", "startup.json", "summary.txt"),
        ],
        ["logs"] = [new("planted-logline-124", "logs/")],
        ["events"] = [new("planted-eventtext-125", "events.json")],
        ["versions"] = [new("9.8.7-planted-version-127", "version.txt", "summary.txt")],
        ["bootstrap-failures"] = [new("planted-bootstrap-129", "bootstrap-failures.log")],
    };

    /// <summary>Every secret planted, per kind of thing the notice says is removed. None may be found anywhere.</summary>
    private static readonly Dictionary<string, string[]> RemovedPlants = new()
    {
        ["rc-credential"] = [RcPassword, RcUser],
        ["secret-settings"] =
        [
            "planted-s-password-1", "planted-s-tokenid-2", "planted-s-apitoken-3", "planted-s-commented-4",
            "planted-s-inline-5", "planted-s-credentials-6", "planted-s-multiline-7",
        ],
        ["private-keys"] = ["PLANTEDKEYBODY-8", "PLANTEDKEYBODY-9"],
        ["web-credentials"] =
        [
            "plantedbearer10aaaaaaaaaa", "planted-cfsecret-11", "planted-cfclient-12", "planted-cfcookie-13",
            "plantedurlpw-14", "planted-url-user-15", "plantedjwtsig16",
        ],
        ["named-values"] = ["planted-named-17", "planted-named-18", "planted-named-19"],
    };

    // ---- the machine ----------------------------------------------------------------------------------------

    private string Config() => $$""""
        # planted-comment-115 (a note the user typed)
        # old_secret = "planted-s-commented-4"
        [global]
        rclone_rc_port = 5572

        [remote_sessions]
        enabled = true
        development_area = "C:\\planted-devarea-113"
        tunnel_hostname = "planted-tunnel-105.example.com"
        access_team_domain = "planted-team-107.cloudflareaccess.com"
        access_audience = "planted-audience-109"
        allowed_email = "planted-person-111@example.com"
        service_token_client_id = "planted-s-tokenid-2"

        [hosts.planted-hostkey-91]
        display_name = "Planted"
        hostname = "planted-hostaddr-93.example.net"
        port = 22
        user = "planted-sshuser-95"
        identity_file = '{{_keyFile}}'
        password = "planted-s-password-1"
        api_token = "planted-s-apitoken-3"
        credentials = { user = "x", pw = "planted-s-credentials-6" }
        auth = { user = "x", pass = "planted-s-inline-5" }
        key_material = """
        planted-s-multiline-7
        """

          [hosts.planted-hostkey-91.mount]
          mode = "persistent"
          drive = "P:"
          remote_path = "/srv/planted-folder-77"
        """";

    private string LogText() => string.Join(
        '\n',
        "2026-10-01 14:00:00.000 +00:00 [INF] Mounted planted-hostkey-91 (planted-sshuser-95@planted-hostaddr-93.example.net, " +
            $"key {_keyFile}, remote /srv/planted-folder-77) for C:\\Users\\planted-winuser-117\\x planted-logline-124",
        $"2026-10-01 14:00:01.000 +00:00 [WRN] rc call failed using {RcPassword} for {RcUser}:{RcPassword}",
        "2026-10-01 14:00:02.000 +00:00 [WRN] Authorization: Bearer plantedbearer10aaaaaaaaaa",
        "2026-10-01 14:00:03.000 +00:00 [WRN] CF-Access-Client-Secret: planted-cfsecret-11 CF-Access-Client-Id: planted-cfclient-12",
        "2026-10-01 14:00:04.000 +00:00 [WRN] Cookie: CF_Authorization=planted-cfcookie-13; other=1",
        "2026-10-01 14:00:05.000 +00:00 [WRN] GET https://planted-url-user-15:plantedurlpw-14@planted-hostaddr-93.example.net/x",
        "2026-10-01 14:00:06.000 +00:00 [WRN] assertion eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ4In0.plantedjwtsig16 rejected",
        "2026-10-01 14:00:07.000 +00:00 [WRN] retry with password=planted-named-17 and {\"client_secret\":\"planted-named-18\"} api_key: planted-named-19",
        "-----BEGIN OPENSSH PRIVATE KEY-----",
        "PLANTEDKEYBODY-8",
        "-----END OPENSSH PRIVATE KEY-----",
        "2026-10-01 14:00:08.000 +00:00 [INF] done") + "\n";

    private async Task<Dictionary<string, string>> BuildFullBundleAsync()
    {
        File.WriteAllText(Path.Combine(_root, "hosts.toml"), Config());
        var logPath = Path.Combine(_root, "logs", "bosun-20261001.log");
        File.WriteAllText(logPath, LogText());
        File.SetLastWriteTimeUtc(logPath, Now.UtcDateTime.AddHours(-1));
        File.WriteAllText(_bootstrapLog, "2026-09-30 [ERR] could not start planted-bootstrap-129\n");

        var health = new FakeAppHealth(new AppHealth
        {
            Level = HealthLevel.Degraded,
            Issues =
            [
                new HealthIssue(
                    HealthIssueCodes.StartupConfigInvalid, HealthLevel.Degraded, "config is invalid",
                    $"planted-healthdetail-122 Bearer plantedbearer10aaaaaaaaaa password=planted-named-17 {RcPassword}", Now.AddMinutes(-5)),
            ],
        });

        var supervisor = new FakeMountSupervisor
        {
            Snapshot =
            [
                new HostMountSnapshot
                {
                    HostKey = "planted-hostkey-91",
                    State = MountState.Unreachable,
                    Drive = "P:",
                    AdministrativelyEnabled = true,
                    LastMountFailureReason = "planted-mountfail-121 client_secret=planted-named-18",
                },
            ],
        };

        var rclone = new FakeRcloneClient();
        rclone.SeedMount(new RcloneMountInfo { Fs = "bosun-planted-hostkey-91:/srv/planted-folder-77", MountPoint = "P:" });

        var lister = new FakeProcessLister();
        lister.Set("rclone", 1111);
        var inspector = new FakeProcessInspector();
        inspector.Set(
            new ProcessDescription
            {
                ProcessId = 1111,
                Name = "rclone.exe",
                ImagePath = @"C:\Users\planted-winuser-117\tools\rclone.exe",
                CommandLine = $"rclone.exe rcd --rc-addr 127.0.0.1:5572 --config planted-cmdline-119 --rc-user={RcUser} --rc-pass={RcPassword}",
                StartTime = new DateTimeOffset(2026, 9, 28, 8, 0, 0, TimeSpan.Zero),
                Owner = @"PLANTED-PC\planted-winuser-117",
            },
            1111);

        var drives = new FakeDriveLister();
        drives.Drives.Add(new LogicalDriveEntry(@"Q:\", "Fixed"));

        var events = new FakeWindowsEventSource();
        events.Events.Add(new WindowsEventEntry(
            Now.AddDays(-1), 1000, "Application Error", "Error",
            @"Faulting application name: Bosun.exe, path C:\Users\planted-winuser-117\Bosun.exe planted-eventtext-125 token: planted-named-19"));

        var environment = new FakeEnvironmentInfoSource
        {
            Info = new EnvironmentInfo("1.2.3.4", "9.8.7-planted-version-127", "Windows 11 test", ".NET 10 test", 4242),
        };

        var readiness = new StartupReadiness
        {
            ConfigState = ConfigReadinessState.Invalid,
            ConfigErrors =
            [
                "planted-startuperr-123 line 3",
                "pasted -----BEGIN RSA PRIVATE KEY-----\nPLANTEDKEYBODY-9\n-----END RSA PRIVATE KEY----- by mistake",
            ],
            TerminalFragmentWritten = true,
            WinFspInstalled = true,
            WinFspMessage = "WinFsp 2.0 is installed",
            RcloneHealthy = true,
            SupervisorRunning = true,
        };

        var builder = new DiagnosticsBundleBuilder(
            new DiagnosticsBundleOptions
            {
                OutputDirectory = Path.Combine(_root, "out"),
                LogDirectory = Path.Combine(_root, "logs"),
                ConfigPath = Path.Combine(_root, "hosts.toml"),
                RcPort = () => 5572,
                BootstrapFailuresLogPath = _bootstrapLog,
            },
            health,
            () => supervisor,
            () => rclone,
            new FakePortOwnerResolver(),
            inspector,
            lister,
            drives,
            events,
            environment,
            new RcloneRcCredential(RcUser, RcPassword),
            new FakeTimeProvider(Now),
            () => readiness);

        var result = await builder.BuildAsync();
        Assert.Empty(result.Problems);
        using var zip = ZipFile.OpenRead(result.Path);
        return zip.Entries.ToDictionary(
            e => e.FullName,
            e =>
            {
                using var reader = new StreamReader(e.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            });
    }

    private static IEnumerable<string> EntriesFor(Dictionary<string, string> bundle, string file) =>
        file.EndsWith('/') ? bundle.Keys.Where(k => k.StartsWith(file, StringComparison.Ordinal)) : bundle.Keys.Where(k => k == file);

    // ---- the checks -------------------------------------------------------------------------------------------

    [Fact]
    public void The_test_plan_covers_every_entry_of_the_notice_and_nothing_else()
    {
        Assert.Equal(
            DiagnosticsPrivacyNotice.Kept.Select(k => k.Id).Order(StringComparer.Ordinal),
            KeptPlants.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(
            DiagnosticsPrivacyNotice.Removed.Select(k => k.Id).Order(StringComparer.Ordinal),
            RemovedPlants.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Every_detail_the_notice_says_is_kept_is_in_exactly_the_files_it_names()
    {
        var bundle = await BuildFullBundleAsync();

        foreach (var kept in DiagnosticsPrivacyNotice.Kept)
        {
            var plants = KeptPlants[kept.Id];

            // The files the notice names are the files the plants show up in, no more and no fewer.
            Assert.Equal(
                kept.Files.Order(StringComparer.Ordinal),
                plants.SelectMany(p => p.Files).Distinct().Order(StringComparer.Ordinal));

            foreach (var plant in plants)
            {
                foreach (var file in plant.Files)
                {
                    var entries = EntriesFor(bundle, file).ToList();
                    Assert.True(entries.Count > 0, $"[{kept.Id}] the bundle has no {file}");
                    Assert.True(
                        entries.Any(e => bundle[e].Contains(plant.Marker, StringComparison.Ordinal)),
                        $"[{kept.Id}] '{plant.Marker}' is not in {file}, but the notice says it is");
                }

                var elsewhere = bundle
                    .Where(entry => !plant.Files.Any(f => EntriesFor(bundle, f).Contains(entry.Key)))
                    .Where(entry => entry.Value.Contains(plant.Marker, StringComparison.Ordinal))
                    .Select(entry => entry.Key)
                    .ToList();
                Assert.True(
                    elsewhere.Count == 0,
                    $"[{kept.Id}] '{plant.Marker}' is also in {string.Join(", ", elsewhere)}, which the notice does not name");
            }
        }
    }

    [Fact]
    public async Task Every_file_in_the_bundle_is_named_by_the_notice_and_every_file_it_names_exists()
    {
        var bundle = await BuildFullBundleAsync();
        var named = DiagnosticsPrivacyNotice.Kept.SelectMany(k => k.Files).Distinct().ToList();

        foreach (var entry in bundle.Keys)
        {
            Assert.True(
                named.Any(n => n.EndsWith('/') ? entry.StartsWith(n, StringComparison.Ordinal) : entry == n),
                $"{entry} is in the bundle but no entry of the privacy notice names it");
        }

        foreach (var file in named)
        {
            Assert.NotEmpty(EntriesFor(bundle, file));
        }
    }

    [Fact]
    public async Task No_secret_the_notice_says_is_removed_is_anywhere_in_the_bundle()
    {
        var bundle = await BuildFullBundleAsync();

        foreach (var (kind, secrets) in RemovedPlants)
        {
            foreach (var secret in secrets)
            {
                var found = bundle.Where(e => e.Value.Contains(secret, StringComparison.Ordinal)).Select(e => e.Key).ToList();
                Assert.True(found.Count == 0, $"[{kind}] '{secret}' is in {string.Join(", ", found)}");
            }
        }
    }

    [Fact]
    public async Task What_the_notice_says_is_never_collected_is_not()
    {
        var bundle = await BuildFullBundleAsync();

        foreach (var forbidden in new[] { KeyFileContent, EnvValue, "BEGIN OPENSSH PRIVATE KEY" })
        {
            var found = bundle.Where(e => e.Value.Contains(forbidden, StringComparison.Ordinal)).Select(e => e.Key).ToList();
            Assert.True(found.Count == 0, $"'{forbidden}' is in {string.Join(", ", found)}");
        }

        // The key file is named, never opened: its path is in the config copy and the file is untouched.
        Assert.Contains("planted-keys-97", bundle["config.redacted.toml"]);
    }

    [Fact]
    public async Task Summary_carries_the_whole_notice_word_for_word_so_the_redactor_does_not_garble_it()
    {
        var bundle = await BuildFullBundleAsync();

        Assert.Contains(DiagnosticsPrivacyNotice.Render(DiagnosticsBundleBuilder.BundlesToKeep), bundle["summary.txt"]);
    }

    [Fact]
    public async Task Summary_points_to_the_notice_from_the_top_and_says_how_many_bundles_are_kept()
    {
        var summary = (await BuildFullBundleAsync())["summary.txt"];

        var pointer = summary.IndexOf("read PRIVACY", StringComparison.Ordinal);
        Assert.InRange(pointer, 0, summary.IndexOf("HEALTH:", StringComparison.Ordinal));
        Assert.Contains($"Bosun keeps the {DiagnosticsBundleBuilder.BundlesToKeep} newest bundles", summary);
        Assert.Contains("STILL IN THE ZIP", summary);
        Assert.Contains("REMOVED (replaced by ***)", summary);
    }

    [Fact]
    public void The_notice_text_has_nothing_in_it_that_looks_like_a_secret_to_the_redactor()
    {
        var text = DiagnosticsPrivacyNotice.Render(DiagnosticsBundleBuilder.BundlesToKeep);

        Assert.Equal(text, new DiagnosticsRedactor(null).Redact(text));
    }
}
