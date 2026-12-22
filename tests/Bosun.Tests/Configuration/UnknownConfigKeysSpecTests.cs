using System.Text;
using System.Text.RegularExpressions;
using Bosun.Configuration;
using Bosun.Health;
using Bosun.Hosting;
using Bosun.Repair;
using Bosun.Tests.Configuration.Fakes;
using Microsoft.Extensions.Logging;

namespace Bosun.Tests.Configuration;

/// <summary>
/// Independent, spec-derived tests for bs-0vp (unknown tables and keys in <c>hosts.toml</c>), written
/// from the maintainer's decision (option B) and docs/CONFIG-SCHEMA.md "Unknown tables and keys", not
/// from the implementation or its own tests.
/// </summary>
/// <remarks>
/// <para>
/// Every expected line number is computed from the fixture text itself (<see cref="LineOf"/>), never
/// copied from what the implementation reports. Every expected path is the dotted path the spec
/// describes.
/// </para>
/// <para>
/// Nothing here touches a real <c>hosts.toml</c>, <c>%LOCALAPPDATA%</c>, rclone, a drive letter or the
/// Terminal fragment. The store reads through <see cref="FakeConfigFileReader"/> and is clocked by
/// <see cref="FakeTimeProvider"/>; the writer writes to a per-test temp directory. The one test that
/// reads a real file (the BOM case) reads its own temp file.
/// </para>
/// </remarks>
public sealed class UnknownConfigKeysSpecTests : IDisposable
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    private const string NasTop = """
        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"
        """;

    private const string NasMount = """
        [hosts.nas.mount]
        mode           = "persistent"
        drive          = "N:"
        remote_path    = "/volume1/share"
        vfs_cache_mode = "writes"
        network_mode   = true
        """;

    private const string NasProbe = """
        [hosts.nas.probe]
        interval_seconds = 60
        deep_probe       = true
        """;

    private const string NasSession = """
        [hosts.nas.session]
        autostart    = false
        reconnect    = true
        tmux         = true
        tmux_session = "main"
        tab_color    = "#2D5F3F"
        color_scheme = "Campbell"
        """;

    private const string Global = """
        [global]
        rclone_rc_port                      = 5572
        rclone_config_path                  = "%APPDATA%\\rclone\\rclone.conf"
        probe_timeout_seconds               = 5
        failures_before_unmount             = 3
        backoff_seconds                     = [5, 15, 30, 60, 300]
        mounted_probe_interval_seconds      = 60
        mounted_deep_probe_interval_seconds = 300
        suspend_unmount_timeout_seconds     = 3
        start_with_windows                  = true
        """;

    private const string ClaudeSessions = """
        [claude_sessions]
        enabled = false
        """;

    private const string RemoteSessions = """
        [remote_sessions]
        enabled                 = false
        development_area        = "%USERPROFILE%\\Development"
        listen_port             = 47821
        tunnel_hostname         = "bosun.example.com"
        access_team_domain      = "yourteam.cloudflareaccess.com"
        access_audience         = "aud-tag"
        allowed_email           = "you@example.com"
        service_token_client_id = "client-id.access"
        """;

    /// <summary>Joins TOML fragments with newlines. A line placed directly after a fragment lands in
    /// the table that fragment opened, which is how the tests below put a key into a chosen table.</summary>
    // Always LF, whatever line endings this source file was checked out with: the fragments are
    // multi-line literals, so on a CRLF checkout they carry "\r\n", and the CRLF test would double it.
    private static string Toml(params string[] parts) =>
        (string.Join("\n", parts) + "\n").Replace("\r\n", "\n", StringComparison.Ordinal);

    private static readonly string CleanNas = Toml(NasTop, NasMount, NasProbe);

    private static readonly string CleanEverything =
        Toml(Global, ClaudeSessions, RemoteSessions, NasTop, NasMount, NasSession, NasProbe);

    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "unknown-keys-spec", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    // ------------------------------------------------------------------------------------------------
    // helpers
    // ------------------------------------------------------------------------------------------------

    /// <summary>1-based number of the first line of <paramref name="text"/> containing
    /// <paramref name="marker"/>. Derived from the fixture, never from the code under test.</summary>
    private static int LineOf(string text, string marker)
    {
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var index = Array.FindIndex(lines, l => l.Contains(marker, StringComparison.Ordinal));
        Assert.True(index >= 0, $"fixture has no line containing '{marker}'");
        return index + 1;
    }

    private static HostConfigStore LoadStore(
        string toml,
        ILogger? logger = null,
        HostConfigStoreOptions? options = null,
        FakeConfigFileReader? reader = null,
        FakeConfigFileWatcher? watcher = null,
        FakeTimeProvider? time = null)
    {
        reader ??= new FakeConfigFileReader();
        reader.Content = toml;
        return HostConfigStore.Load(
            "hosts.toml",
            reader,
            watcher ?? new FakeConfigFileWatcher(),
            time ?? new FakeTimeProvider(),
            AlwaysExists,
            options,
            logger: logger);
    }

    private static IReadOnlyList<UnknownConfigKey> UnknownsOf(string toml)
    {
        using var store = LoadStore(toml);
        return store.UnknownKeys;
    }

    private static string Describe(IEnumerable<UnknownConfigKey> keys) =>
        "[" + string.Join(" | ", keys.Select(k => $"{k.Path} @{k.Line}")) + "]";

    private static void AssertSingleUnknown(IReadOnlyList<UnknownConfigKey> keys, string path, int line)
    {
        Assert.True(keys.Count == 1, $"expected exactly '{path}' (line {line}); got {Describe(keys)}");
        Assert.Equal(path, keys[0].Path);
        Assert.Equal(line, keys[0].Line);
    }

    private static void AssertNoUnknowns(IReadOnlyList<UnknownConfigKey> keys) =>
        Assert.True(keys.Count == 0, $"expected no unknown keys; got {Describe(keys)}");

    /// <summary>How a person sees one entry, per the spec: <c>hosts.nas.mount.drve (line 14)</c>.</summary>
    private static string Shown(string path, int line) => $"{path} (line {line})";

    // ================================================================================================
    // 1. Detection: no false positives
    // ================================================================================================

    [Fact]
    public void AFileUsingEveryDocumentedTableAndKey_HasNoUnknownKeys()
    {
        // Spec 6. Bug caught: a documented key missing from the finder's schema (it would be reported
        // as unknown on every load and block every save).
        AssertNoUnknowns(UnknownsOf(CleanEverything));
    }

    public static TheoryData<string> CleanVariantNames =>
    [
        "quoted-known-keys",
        "quoted-host-key-in-header",
        "whitespace-around-header-dots",
        "explicit-empty-hosts-header",
        "known-keys-written-as-dotted-keys",
        "known-tables-written-inline",
        "host-key-that-collides-with-schema-names",
        "comments-that-look-like-keys-and-tables",
    ];

    private static string CleanVariant(string name) => name switch
    {
        // TOML: a quoted key that is a valid bare key IS that key. A finder comparing raw tokens
        // ("\"display_name\"") against the schema would flag these.
        "quoted-known-keys" => Toml(
            """
            [hosts.nas]
            "display_name" = "NAS"
            'hostname'     = "nas.example.internal"
            port           = 22
            user           = "someuser"
            identity_file  = "~/.ssh/id_ed25519"
            """,
            NasMount,
            NasProbe),

        "quoted-host-key-in-header" => Toml(
            NasTop,
            NasMount.Replace("[hosts.nas.mount]", "[hosts.\"nas\".mount]", StringComparison.Ordinal),
            NasProbe.Replace("[hosts.nas.probe]", "['hosts'.nas.'probe']", StringComparison.Ordinal)),

        // TOML allows whitespace around the dots of a table header.
        "whitespace-around-header-dots" => Toml(
            NasTop,
            NasMount.Replace("[hosts.nas.mount]", "[ hosts . nas . mount ]", StringComparison.Ordinal),
            NasProbe),

        "explicit-empty-hosts-header" => Toml("[hosts]", "", NasTop, NasMount, NasProbe),

        "known-keys-written-as-dotted-keys" => Toml(
            NasTop,
            """
            mount.mode           = "persistent"
            mount.drive          = "N:"
            mount.remote_path    = "/volume1/share"
            mount.vfs_cache_mode = "writes"
            mount.network_mode   = true
            probe.interval_seconds = 60
            probe.deep_probe       = true
            """),

        "known-tables-written-inline" => Toml(
            NasTop,
            """
            mount = { mode = "persistent", drive = "N:", remote_path = "/volume1/share", vfs_cache_mode = "writes", network_mode = true }
            session = { tmux = true, tmux_session = "main" }
            probe = { interval_seconds = 60, deep_probe = true }
            """),

        // The segment under [hosts] is the user's host key, whatever it spells.
        "host-key-that-collides-with-schema-names" => Toml(
            NasTop.Replace("[hosts.nas]", "[hosts.mount]", StringComparison.Ordinal),
            NasMount.Replace("[hosts.nas.mount]", "[hosts.mount.mount]", StringComparison.Ordinal),
            NasProbe.Replace("[hosts.nas.probe]", "[hosts.mount.probe]", StringComparison.Ordinal)),

        "comments-that-look-like-keys-and-tables" => Toml(
            "# [plugins]",
            "# drve = \"N:\"",
            NasTop,
            "# [hosts.nas.tunnel]",
            NasMount.Replace("drive          = \"N:\"", "drive          = \"N:\" # drve = \"X:\"", StringComparison.Ordinal),
            NasProbe,
            "#deep_prob = true"),

        _ => throw new ArgumentOutOfRangeException(nameof(name), name, null),
    };

    [Theory]
    [MemberData(nameof(CleanVariantNames))]
    public void ValidTomlSpellingsOfKnownKeys_AreNotReported(string variant)
    {
        // Bug caught: the finder works on raw text or tokens rather than TOML semantics, and flags a
        // known key because of how it was spelt (quoted, dotted, inline, spaced) or flags a comment.
        AssertNoUnknowns(UnknownsOf(CleanVariant(variant)));
    }

    // ================================================================================================
    // 2. Detection: unknown keys in each known table, with path and line
    // ================================================================================================

    public static TheoryData<string, string> MisspeltKeyCases => new()
    {
        { "root", "verbose" },
        { "global", "global.failures_before_unmout" },
        { "host", "hosts.nas.hostnme" },
        { "mount", "hosts.nas.mount.drve" },
        { "session", "hosts.nas.session.tmux_sesion" },
        { "probe", "hosts.nas.probe.deep_prob" },
        { "claude_sessions", "claude_sessions.enabeld" },
        { "remote_sessions", "remote_sessions.development_areas" },
    };

    private static string FileWithMisspeltKeyIn(string table, out string marker)
    {
        switch (table)
        {
            case "root":
                marker = "verbose = true";
                return Toml(marker, Global, NasTop, NasMount, NasProbe);
            case "global":
                marker = "failures_before_unmout = 3";
                return Toml(Global, marker, NasTop, NasMount, NasProbe);
            case "host":
                marker = "hostnme = \"typo.example.internal\"";
                return Toml(NasTop, marker, NasMount, NasProbe);
            case "mount":
                marker = "drve = \"N:\"";
                return Toml(NasTop, NasMount, marker, NasProbe);
            case "session":
                marker = "tmux_sesion = \"main\"";
                return Toml(NasTop, NasMount, NasSession, marker, NasProbe);
            case "probe":
                marker = "deep_prob = false";
                return Toml(NasTop, NasMount, NasProbe, marker);
            case "claude_sessions":
                marker = "enabeld = true";
                return Toml(ClaudeSessions, marker, NasTop, NasMount, NasProbe);
            case "remote_sessions":
                marker = "development_areas = \"C:\\\\x\"";
                return Toml(RemoteSessions, marker, NasTop, NasMount, NasProbe);
            default:
                throw new ArgumentOutOfRangeException(nameof(table), table, null);
        }
    }

    [Theory]
    [MemberData(nameof(MisspeltKeyCases))]
    public void AMisspeltKey_InAnyKnownTable_IsReportedWithItsDottedPathAndLine(string table, string expectedPath)
    {
        // Spec 1. Bug caught: a table the finder does not descend into (a sub-table, or one of the
        // top-level tables added later), or a wrong path or off-by-one line.
        var toml = FileWithMisspeltKeyIn(table, out var marker);

        AssertSingleUnknown(UnknownsOf(toml), expectedPath, LineOf(toml, marker));
    }

    public static TheoryData<string, string> KnownNameAtWrongLevelCases => new()
    {
        { "probe key on the host", "hosts.nas.interval_seconds" },
        { "probe key in mount", "hosts.nas.mount.deep_probe" },
        { "mount key in probe", "hosts.nas.probe.drive" },
        { "claude_sessions key in global", "global.enabled" },
        { "host key at the root", "display_name" },
        { "remote_sessions key in claude_sessions", "claude_sessions.development_area" },
    };

    private static string FileWithKnownNameAtWrongLevel(string label, out string marker)
    {
        switch (label)
        {
            case "probe key on the host":
                marker = "interval_seconds = 30";
                return Toml(NasTop, marker, NasMount, NasProbe);
            case "probe key in mount":
                marker = "deep_probe = false";
                return Toml(NasTop, NasMount, marker, NasProbe);
            case "mount key in probe":
                marker = "drive = \"Q:\"";
                return Toml(NasTop, NasMount, NasProbe, marker);
            case "claude_sessions key in global":
                marker = "enabled = true";
                return Toml(Global, marker, NasTop, NasMount, NasProbe);
            case "host key at the root":
                marker = "display_name = \"Orphan\"";
                return Toml(marker, NasTop, NasMount, NasProbe);
            case "remote_sessions key in claude_sessions":
                marker = "development_area = \"C:\\\\dev\"";
                return Toml(ClaudeSessions, marker, NasTop, NasMount, NasProbe);
            default:
                throw new ArgumentOutOfRangeException(nameof(label), label, null);
        }
    }

    [Theory]
    [MemberData(nameof(KnownNameAtWrongLevelCases))]
    public void AKnownKeyName_InATableThatDoesNotHaveIt_IsReported(string label, string expectedPath)
    {
        // Bug caught: the finder checks names against one flat set of every key the model has,
        // instead of against the keys of the table the key is actually in.
        var toml = FileWithKnownNameAtWrongLevel(label, out var marker);

        AssertSingleUnknown(UnknownsOf(toml), expectedPath, LineOf(toml, marker));
    }

    [Fact]
    public void TheSameMisspeltKey_InTwoHosts_IsReportedForEach()
    {
        // Bug caught: entries deduplicated by key name rather than by path, so fixing one host
        // and saving would silently delete the other host's setting.
        var toml = Toml(
            NasTop, "colour = \"red\"", NasMount, NasProbe,
            """
            [hosts.jump]
            display_name  = "Jump"
            hostname      = "jump.example.com"
            port          = 22
            user          = "someuser"
            identity_file = "~/.ssh/id_ed25519"
            colour        = "blue"
            """,
            """
            [hosts.jump.mount]
            mode = "none"
            """,
            """
            [hosts.jump.probe]
            interval_seconds = 0
            deep_probe       = false
            """);

        var keys = UnknownsOf(toml);

        Assert.True(keys.Count == 2, Describe(keys));
        Assert.Contains(keys, k => k.Path == "hosts.nas.colour" && k.Line == LineOf(toml, "colour = \"red\""));
        Assert.Contains(keys, k => k.Path == "hosts.jump.colour" && k.Line == LineOf(toml, "colour        = \"blue\""));
    }

    [Fact]
    public void SeveralUnknownKeys_AreAllReported_InFileOrder()
    {
        // Spec 1 + IHostConfigStore.UnknownKeys ("in file order"). Bug caught: the finder stops at
        // the first unknown key, or lists them grouped by table rather than as the file reads.
        var toml = Toml("verbose = true", Global, "probe_timeot = 5", NasTop, NasMount, "drve = \"N:\"", NasProbe, "deep_prob = true");

        var keys = UnknownsOf(toml);

        Assert.Equal(
            new[] { "verbose", "global.probe_timeot", "hosts.nas.mount.drve", "hosts.nas.probe.deep_prob" },
            keys.Select(k => k.Path).ToArray());
        Assert.Equal(
            new[] { LineOf(toml, "verbose"), LineOf(toml, "probe_timeot"), LineOf(toml, "drve"), LineOf(toml, "deep_prob ") },
            keys.Select(k => k.Line).ToArray());
    }

    // ================================================================================================
    // 3. Detection: case sensitivity
    // ================================================================================================

    [Fact]
    public void KeysAreCaseSensitive_DisplayNameWithCapitals_IsUnknown()
    {
        // Spec 1 / CONFIG-SCHEMA.md: "Keys are case-sensitive: Display_Name is unknown". Bug caught: a
        // case-insensitive comparison in the finder.
        var toml = Toml(NasTop, "Display_Name = \"Other\"", NasMount, NasProbe);

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.Display_Name", LineOf(toml, "Display_Name"));
    }

    [Fact]
    public void ACapitalisedKnownTableName_IsAnUnknownTable_ReportedOnce()
    {
        // Bug caught: case-insensitive table matching, or an unknown table reported per key.
        var toml = Toml(NasTop, NasMount, NasProbe, "[Global]", "rclone_rc_port = 5572", "start_with_windows = true");

        AssertSingleUnknown(UnknownsOf(toml), "Global", LineOf(toml, "[Global]"));
    }

    // ================================================================================================
    // 4. Detection: unknown tables are reported once, as the table
    // ================================================================================================

    [Fact]
    public void AnUnknownTopLevelTable_IsReportedOnce_AsTheTable_NotPerKey()
    {
        // Spec 1: "An unknown table is reported once (as the table), not once per key inside it."
        var toml = Toml(NasTop, NasMount, NasProbe, "[plugins]", "a = 1", "b = \"two\"", "c = [3]");

        AssertSingleUnknown(UnknownsOf(toml), "plugins", LineOf(toml, "[plugins]"));
    }

    [Fact]
    public void AnUnknownSubTableOfAHost_IsReportedOnce_AsTheTable()
    {
        // Bug caught: the finder treats every [hosts.<x>.<y>] as known because <x> is a host name.
        var toml = Toml(NasTop, NasMount, NasProbe, "[hosts.nas.tunnel]", "local_port = 8080", "remote_port = 80");

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.tunnel", LineOf(toml, "[hosts.nas.tunnel]"));
    }

    [Fact]
    public void ATableNestedInsideAnUnknownTable_IsNotReportedSeparately()
    {
        // "Not once per key inside it" read as "nothing inside it": [newer.sub] is inside [newer].
        // Bug caught: every header under an unknown table becomes its own entry.
        var toml = Toml(NasTop, NasMount, NasProbe, "[newer]", "a = 1", "[newer.sub]", "b = 2");

        AssertSingleUnknown(UnknownsOf(toml), "newer", LineOf(toml, "[newer]"));
    }

    [Fact]
    public void AnUnknownKeyInAnUnknownTable_IsNotReportedOnItsOwn_EvenWhenTheTableIsOnlyImplied()
    {
        // [newer.feature] implicitly creates the unknown table "newer". Reported once; the keys inside
        // are not listed. Interpretation (flagged in the report): the entry names the outermost
        // unknown table, because that is the first segment the model does not map.
        var toml = Toml(NasTop, NasMount, NasProbe, "[newer.feature]", "a = 1", "b = 2");

        AssertSingleUnknown(UnknownsOf(toml), "newer", LineOf(toml, "[newer.feature]"));
    }

    // ================================================================================================
    // 5. Detection: dotted keys, inline tables, quoted keys, arrays of tables
    // ================================================================================================

    [Fact]
    public void ADottedKeyThatReachesIntoAKnownTable_IsReportedByItsFullPath()
    {
        // The orchestrator's example: mount.drve = ... under [hosts.x]. Bug caught: the finder only
        // looks at the first segment of a dotted key ("mount", which is known) and misses "drve".
        var toml = Toml(
            NasTop,
            """
            mount.mode        = "persistent"
            mount.drive       = "N:"
            mount.remote_path = "/volume1/share"
            mount.drve        = "M:"
            """,
            NasProbe);

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.mount.drve", LineOf(toml, "mount.drve"));
    }

    [Fact]
    public void ARootDottedKeyThatReachesIntoAKnownTopLevelTable_IsReported()
    {
        var toml = Toml("claude_sessions.enabled = false", "claude_sessions.enabeld = true", NasTop, NasMount, NasProbe);

        AssertSingleUnknown(UnknownsOf(toml), "claude_sessions.enabeld", LineOf(toml, "claude_sessions.enabeld"));
    }

    [Fact]
    public void DottedKeysIntoAnUnknownTable_AreReportedOnce_AsThatTable()
    {
        // Bug caught: extra.a and extra.b reported separately (the "once per key" the spec forbids).
        var toml = Toml(NasTop, "extra.a = 1", "extra.b = 2", NasMount, NasProbe);

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.extra", LineOf(toml, "extra.a"));
    }

    [Fact]
    public void AnUnknownKeyInsideAKnownInlineTable_IsReported()
    {
        // Bug caught: the finder does not descend into inline-table values.
        var toml = Toml(NasTop, "probe = { interval_seconds = 60, deep_probe = true, deep_prob = false }", NasMount);

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.probe.deep_prob", LineOf(toml, "deep_prob = false"));
    }

    [Fact]
    public void AnUnknownInlineTable_IsReportedOnce_NotPerKeyInsideIt()
    {
        var toml = Toml(NasTop, "extra = { a = 1, b = { c = 2 } }", NasMount, NasProbe);

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.extra", LineOf(toml, "extra = {"));
    }

    [Fact]
    public void AnUnknownKeyInAHostDefinedInlineUnderTheHostsHeader_IsReported()
    {
        // The host key ("nas") here is a key of an inline table under [hosts], not a header segment.
        // Bug caught: host-name handling that only works for [hosts.<name>] headers.
        var toml = Toml(
            "[hosts]",
            "nas = { display_name = \"NAS\", hostname = \"nas.example.internal\", port = 22, user = \"someuser\", " +
            "identity_file = \"~/.ssh/id_ed25519\", mount = { mode = \"none\" }, probe = { interval_seconds = 0, deep_probe = false }, " +
            "colour = \"red\" }");

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.colour", LineOf(toml, "colour"));
    }

    [Fact]
    public void AQuotedUnknownKey_IsReported()
    {
        // Bug caught: quoted keys are skipped by the finder.
        var toml = Toml(NasTop, NasMount, "\"drve\" = \"M:\"", NasProbe);

        var key = Assert.Single(UnknownsOf(toml));
        Assert.EndsWith("drve", key.Path.Trim('"'), StringComparison.Ordinal);
        Assert.StartsWith("hosts.nas.mount.", key.Path, StringComparison.Ordinal);
        Assert.Equal(LineOf(toml, "\"drve\""), key.Line);
    }

    [Fact]
    public void AHostKeyThatNeedsQuoting_IsNotReported_ButAnUnknownKeyInsideItIs()
    {
        // The path's rendering of a quoted segment is not specified by the decision, so this checks
        // the segments are there rather than an exact quoting style.
        var toml = Toml(
            """
            [hosts."my host"]
            display_name  = "My Host"
            hostname      = "my.example.internal"
            port          = 22
            user          = "someuser"
            identity_file = "~/.ssh/id_ed25519"
            extra         = 1
            """,
            """
            [hosts."my host".mount]
            mode = "none"
            """,
            """
            [hosts."my host".probe]
            interval_seconds = 0
            deep_probe       = false
            """);

        var key = Assert.Single(UnknownsOf(toml));
        Assert.StartsWith("hosts.", key.Path, StringComparison.Ordinal);
        Assert.Contains("my host", key.Path, StringComparison.Ordinal);
        Assert.EndsWith(".extra", key.Path, StringComparison.Ordinal);
        Assert.Equal(LineOf(toml, "extra"), key.Line);
    }

    [Fact]
    public void AnUnknownArrayOfTablesInAHost_IsReportedOnce()
    {
        // Spec 1 names array-of-tables. Two [[...]] entries of one unknown array are one unknown
        // table. Bug caught: [[...]] headers ignored (silently deleted by the next save), or one
        // entry per array element.
        var toml = Toml(
            NasTop, NasMount, NasProbe,
            "[[hosts.nas.tunnels]]", "local = 1",
            "[[hosts.nas.tunnels]]", "local = 2");

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.tunnels", LineOf(toml, "[[hosts.nas.tunnels]]"));
    }

    [Fact]
    public void AnUnknownTopLevelArrayOfTables_IsReportedOnce()
    {
        var toml = Toml(NasTop, NasMount, NasProbe, "[[plugins]]", "name = \"a\"", "[[plugins]]", "name = \"b\"");

        AssertSingleUnknown(UnknownsOf(toml), "plugins", LineOf(toml, "[[plugins]]"));
    }

    [Fact]
    public void AnUnknownKeyHoldingAnArrayOfInlineTables_IsReportedOnce()
    {
        var toml = Toml(NasTop, "forwards = [ { local = 1 }, { local = 2, extra = 3 } ]", NasMount, NasProbe);

        AssertSingleUnknown(UnknownsOf(toml), "hosts.nas.forwards", LineOf(toml, "forwards"));
    }

    [Fact]
    public void APlainKeyDirectlyUnderTheHostsTable_IsNeverSilentlyDropped()
    {
        // [hosts] holding a plain key: "oops" is in a host-name position but is not a table. Either
        // the load is rejected (a binding error) or the key is reported as hosts.oops. What must not
        // happen is a clean load with no unknown keys, because the next save would delete the line
        // with no warning -- the exact bug bs-0vp exists to stop. Which of the two is correct is a
        // spec gap (flagged in the report).
        var toml = Toml("[hosts]", "oops = 1", "", NasTop, NasMount, NasProbe);

        IReadOnlyList<UnknownConfigKey> keys;
        try
        {
            keys = UnknownsOf(toml);
        }
        catch (Exception ex) when (ex is InvalidConfigException or ConfigParseException)
        {
            return; // rejected outright: nothing can be silently lost
        }

        AssertSingleUnknown(keys, "hosts.oops", LineOf(toml, "oops"));
    }

    // ================================================================================================
    // 6. Detection: line numbers, comments, strings, CRLF, BOM
    // ================================================================================================

    [Fact]
    public void LineNumbers_CountTheLinesOfAMultiLineArray()
    {
        // Bug caught: lines counted per key/value pair or per syntax node rather than per text line.
        var toml = Toml(
            "[global]",
            "backoff_seconds = [",
            "  5,",
            "  15,",
            "  30,",
            "]",
            "rclone_rc_prot = 5572",
            NasTop, NasMount, NasProbe);

        AssertSingleUnknown(UnknownsOf(toml), "global.rclone_rc_prot", LineOf(toml, "rclone_rc_prot"));
    }

    [Fact]
    public void MultiLineStringsThatLookLikeToml_AreValues_AndLinesAfterThemAreCountedCorrectly()
    {
        // notes is an unknown key whose value is a multi-line string containing what looks like a
        // table header and a key. Only notes is unknown; its content is not. colour comes after both
        // strings and must have the right line.
        var toml = Toml(
            "[hosts.nas]",
            "notes = \"\"\"",
            "[hosts.nas.fake]",
            "drve = 1",
            "\"\"\"",
            "more = '''",
            "[plugins]",
            "x = 2",
            "'''",
            "display_name  = \"NAS\"",
            "hostname      = \"nas.example.internal\"",
            "port          = 22",
            "user          = \"someuser\"",
            "identity_file = \"~/.ssh/id_ed25519\"",
            "colour        = \"red\"",
            NasMount, NasProbe);

        var keys = UnknownsOf(toml);

        Assert.True(keys.Count == 3, Describe(keys));
        Assert.Equal(("hosts.nas.notes", LineOf(toml, "notes =")), (keys[0].Path, keys[0].Line));
        Assert.Equal(("hosts.nas.more", LineOf(toml, "more =")), (keys[1].Path, keys[1].Line));
        Assert.Equal(("hosts.nas.colour", LineOf(toml, "colour")), (keys[2].Path, keys[2].Line));
    }

    [Fact]
    public void ACrlfFile_GivesTheSamePathsAndLinesAsTheSameFileWithLf()
    {
        // hosts.toml is a Windows file; Notepad writes CRLF. Bug caught: lines counted by '\r' and
        // '\n' separately (doubling them), or paths carrying a stray '\r'.
        var lf = Toml(Global, "probe_timeot = 5", NasTop, NasMount, "drve = \"N:\"", NasProbe);
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);

        var keys = UnknownsOf(crlf);

        Assert.True(keys.Count == 2, Describe(keys));
        Assert.Equal(("global.probe_timeot", LineOf(lf, "probe_timeot")), (keys[0].Path, keys[0].Line));
        Assert.Equal(("hosts.nas.mount.drve", LineOf(lf, "drve")), (keys[1].Path, keys[1].Line));
    }

    [Fact]
    public void AFileSavedWithAUtf8Bom_LoadsAndReportsTheRightPathAndLine()
    {
        // Notepad can save UTF-8 with a BOM. Read through the production FileConfigReader from a temp
        // file, the way the store reads hosts.toml. Bug caught: the BOM becomes part of the first key
        // ("\uFEFFverbose"), or shifts line numbers, or stops the load.
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, "hosts.toml");
        var toml = Toml("verbose = true", NasTop, NasMount, NasProbe);
        File.WriteAllText(path, toml, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        Assert.Equal(0xEF, File.ReadAllBytes(path)[0]); // the fixture really has a BOM

        using var store = HostConfigStore.Load(path, new FileConfigReader(), new FakeConfigFileWatcher(), new FakeTimeProvider(), AlwaysExists);

        AssertSingleUnknown(store.UnknownKeys, "verbose", 1);
    }

    // ================================================================================================
    // 7. Accepted, not an error
    // ================================================================================================

    [Fact]
    public void AFileWithUnknownKeys_StillLoads_AndBosunRunsOnWhatItUnderstood()
    {
        // Spec 2. Bug caught: unknown keys turned into a load failure (startup.config-invalid).
        var toml = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe, "[plugins]", "x = 1");

        using var store = LoadStore(toml);

        var nas = Assert.Single(store.Current.Hosts).Value;
        Assert.Equal("nas.example.internal", nas.Hostname);
        Assert.Equal("N:", nas.Mount.Drive); // the misspelt drve did not leak into drive
        Assert.Equal(2, store.UnknownKeys.Count);
    }

    [Fact]
    public void AnOtherwiseValidFileWithUnknownKeys_PassesValidation()
    {
        // Spec 2: "a file that is otherwise valid validates". Bug caught: unknown keys surfaced as a
        // ConfigValidator error or a parse error.
        var toml = Toml(Global, "probe_timeot = 5", NasTop, NasMount, "drve = \"M:\"", NasProbe);

        var parsed = ConfigParser.Parse(toml, "hosts.toml");
        var result = ConfigValidator.Validate(parsed, AlwaysExists);

        Assert.True(result.IsValid, string.Join("; ", result.Errors.Select(e => e.Message)));
    }

    [Fact]
    public void UnknownKeys_DoNotHideARealValidationError()
    {
        // The other direction. Bug caught: the unknown-key path short-circuits validation.
        var toml = Toml(NasTop, NasMount.Replace("\"N:\"", "\"C:\"", StringComparison.Ordinal), "drve = \"M:\"", NasProbe);

        Assert.Throws<InvalidConfigException>(() => LoadStore(toml));
    }

    [Fact]
    public void AReloadThatIntroducesUnknownKeys_IsAdopted_NotTreatedAsAFailure()
    {
        // Spec 1 + 2 ("every load (startup and reload)"). Bug caught: detection only at startup, or a
        // reload with unknown keys raising ConfigReloadFailed and keeping the old config.
        var reader = new FakeConfigFileReader();
        var watcher = new FakeConfigFileWatcher();
        var time = new FakeTimeProvider();
        var options = new HostConfigStoreOptions();
        using var store = LoadStore(CleanNas, reader: reader, watcher: watcher, time: time, options: options);
        var changed = 0;
        var failed = 0;
        store.ConfigChanged += (_, _) => changed++;
        store.ConfigReloadFailed += (_, _) => failed++;

        var edited = Toml(NasTop.Replace("nas.example.internal", "nas2.example.internal", StringComparison.Ordinal), "hostnme = \"x\"", NasMount, NasProbe);
        reader.Content = edited;
        watcher.RaiseChanged();
        time.Advance(options.DebounceDelay);

        Assert.Equal(1, changed);
        Assert.Equal(0, failed);
        Assert.Equal("nas2.example.internal", store.Current.Hosts["nas"].Hostname);
        AssertSingleUnknown(store.UnknownKeys, "hosts.nas.hostnme", LineOf(edited, "hostnme"));
    }

    [Fact]
    public void AConfigChangedHandler_ReadsTheUnknownKeysOfTheLoadItWasToldAbout()
    {
        // IHostConfigStore.UnknownKeys: "replaced together with" Current. Bug caught: the list is
        // updated after ConfigChanged is raised, so a handler (the health reporter) sees the
        // previous load's list.
        var reader = new FakeConfigFileReader();
        var watcher = new FakeConfigFileWatcher();
        var time = new FakeTimeProvider();
        var options = new HostConfigStoreOptions();
        using var store = LoadStore(CleanNas, reader: reader, watcher: watcher, time: time, options: options);
        IReadOnlyList<UnknownConfigKey>? seen = null;
        store.ConfigChanged += (_, _) => seen = store.UnknownKeys;

        reader.Content = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        watcher.RaiseChanged();
        time.Advance(options.DebounceDelay);

        Assert.NotNull(seen);
        Assert.Equal("hosts.nas.mount.drve", Assert.Single(seen).Path);
    }

    [Fact]
    public void AReloadThatRemovesTheUnknownKeys_EmptiesTheList()
    {
        var reader = new FakeConfigFileReader();
        var watcher = new FakeConfigFileWatcher();
        var time = new FakeTimeProvider();
        var options = new HostConfigStoreOptions();
        using var store = LoadStore(Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe), reader: reader, watcher: watcher, time: time, options: options);
        Assert.Single(store.UnknownKeys);

        reader.Content = CleanNas;
        watcher.RaiseChanged();
        time.Advance(options.DebounceDelay);

        AssertNoUnknowns(store.UnknownKeys);
    }

    [Fact]
    public void AFailedReload_KeepsTheUnknownKeysOfTheFileStillBeingServed()
    {
        // Current still describes the earlier file after a failed reload, so its unknown keys still
        // apply. Bug caught: a failed reload clears the list (and so the health issue), or replaces it
        // with the broken file's keys.
        var reader = new FakeConfigFileReader();
        var watcher = new FakeConfigFileWatcher();
        var time = new FakeTimeProvider();
        var options = new HostConfigStoreOptions();
        var original = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        using var store = LoadStore(original, reader: reader, watcher: watcher, time: time, options: options);

        reader.Content = "this is = [not toml";
        watcher.RaiseChanged();
        time.Advance(options.DebounceDelay);

        AssertSingleUnknown(store.UnknownKeys, "hosts.nas.mount.drve", LineOf(original, "drve"));
    }

    // ================================================================================================
    // 8. One warning per load
    // ================================================================================================

    private sealed class ReporterRig : IDisposable
    {
        public required FakeConfigFileReader Reader { get; init; }
        public required FakeConfigFileWatcher Watcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required HostConfigStoreOptions Options { get; init; }
        public required HostConfigStore Store { get; init; }
        public required AppHealthService Health { get; init; }
        public required ListLogger Log { get; init; }
        public required ConfigReloadHealthReporter Reporter { get; init; }

        public static ReporterRig Start(string toml, HostConfigStoreOptions? options = null)
        {
            var reader = new FakeConfigFileReader();
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            options ??= new HostConfigStoreOptions();
            var log = new ListLogger();
            var store = LoadStore(toml, log, options, reader, watcher, time);
            var health = new AppHealthService(new FakeTimeProvider());
            var reporter = new ConfigReloadHealthReporter(store, health, log);
            return new ReporterRig
            {
                Reader = reader, Watcher = watcher, Time = time, Options = options,
                Store = store, Health = health, Log = log, Reporter = reporter,
            };
        }

        public void Edit(string toml)
        {
            Reader.Content = toml;
            Watcher.RaiseChanged();
            Time.Advance(Options.DebounceDelay);
        }

        public int Warnings => Log.Entries.Count(e => e.Level == LogLevel.Warning);

        public HealthIssue? UnknownKeysIssue =>
            Health.Current.Issues.SingleOrDefault(i => i.Code == HealthIssueCodes.ConfigUnknownKeys);

        public void Dispose()
        {
            Reporter.Dispose();
            Store.Dispose();
            Health.Dispose();
        }
    }

    [Fact]
    public void TheStartupLoad_WithUnknownKeys_LogsExactlyOneWarning_NamingEveryOne()
    {
        // Spec 3. Bug caught: no warning for the startup load (it raises no ConfigChanged), one
        // warning per key, or a warning that omits some.
        var toml = Toml(Global, "probe_timeot = 5", NasTop, NasMount, "drve = \"M:\"", NasProbe);

        using var rig = ReporterRig.Start(toml);

        var warning = Assert.Single(rig.Log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains(Shown("global.probe_timeot", LineOf(toml, "probe_timeot")), warning.Message, StringComparison.Ordinal);
        Assert.Contains(Shown("hosts.nas.mount.drve", LineOf(toml, "drve")), warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryReloadWithUnknownKeys_LogsOneMoreWarning_EvenWhenTheListIsUnchanged()
    {
        // Spec 3: "Each load with unknown keys logs one warning". Bug caught: warning only when the
        // list changes, or more than one per load.
        var toml = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        using var rig = ReporterRig.Start(toml);
        Assert.Equal(1, rig.Warnings);

        rig.Edit(toml.Replace("nas.example.internal", "nas2.example.internal", StringComparison.Ordinal));
        Assert.Equal(2, rig.Warnings);

        rig.Edit(toml.Replace("nas.example.internal", "nas3.example.internal", StringComparison.Ordinal));
        Assert.Equal(3, rig.Warnings);
    }

    [Fact]
    public void LoadsWithoutUnknownKeys_LogNoWarning()
    {
        using var rig = ReporterRig.Start(CleanEverything);

        rig.Edit(CleanEverything.Replace("nas.example.internal", "nas2.example.internal", StringComparison.Ordinal));

        Assert.Equal(0, rig.Warnings);
    }

    // ================================================================================================
    // 9. The config.unknown-keys health issue
    // ================================================================================================

    [Fact]
    public void TheHealthIssue_IsShownAtStartup_Degraded_NamingEveryKey()
    {
        // Spec 4. Bug caught: wrong code, wrong level (Faulted would turn the tray red for a typo),
        // nothing reported for the startup load, or a detail that does not name the keys.
        var toml = Toml(NasTop, "hostnme = \"x\"", NasMount, NasProbe, "[plugins]", "a = 1");

        using var rig = ReporterRig.Start(toml);

        var issue = Assert.IsType<HealthIssue>(rig.UnknownKeysIssue);
        Assert.Equal("config.unknown-keys", issue.Code);
        Assert.Equal(HealthLevel.Degraded, issue.Severity);
        Assert.Contains(Shown("hosts.nas.hostnme", LineOf(toml, "hostnme")), issue.Detail, StringComparison.Ordinal);
        Assert.Contains(Shown("plugins", LineOf(toml, "[plugins]")), issue.Detail, StringComparison.Ordinal);
        Assert.Equal(HealthLevel.Degraded, rig.Health.Current.Level);
    }

    [Fact]
    public void TheHealthIssue_ClearsOnTheNextLoadWithNone()
    {
        using var rig = ReporterRig.Start(Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe));
        Assert.NotNull(rig.UnknownKeysIssue);

        rig.Edit(CleanNas);

        Assert.Null(rig.UnknownKeysIssue);
        Assert.True(rig.Health.Current.IsOk);
    }

    [Fact]
    public void TheHealthIssue_AppearsWhenAReloadIntroducesUnknownKeys()
    {
        using var rig = ReporterRig.Start(CleanNas);
        Assert.Null(rig.UnknownKeysIssue);

        var edited = Toml(NasTop, NasMount, NasProbe, "deep_prob = true");
        rig.Edit(edited);

        var issue = Assert.IsType<HealthIssue>(rig.UnknownKeysIssue);
        Assert.Contains(Shown("hosts.nas.probe.deep_prob", LineOf(edited, "deep_prob ")), issue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void TheHealthIssueDetail_FollowsTheLatestLoad_NotTheFirst()
    {
        // Bug caught: the issue is reported once and never updated, so after fixing one typo and
        // making another the banner still names the fixed one.
        var first = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        using var rig = ReporterRig.Start(first);

        var second = Toml(NasTop, NasMount, NasSession, "tmux_sesion = \"x\"", NasProbe);
        rig.Edit(second);

        var issue = Assert.IsType<HealthIssue>(rig.UnknownKeysIssue);
        Assert.Contains(Shown("hosts.nas.session.tmux_sesion", LineOf(second, "tmux_sesion")), issue.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("drve", issue.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedReload_DoesNotClearTheUnknownKeysIssue()
    {
        // The store still serves the earlier file, whose unknown keys still block saves. Bug caught:
        // the banner says all is well (apart from the reload error) while saves stay refused.
        using var rig = ReporterRig.Start(Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe));

        rig.Edit("this is = [not toml");

        Assert.NotNull(rig.UnknownKeysIssue);
        Assert.Contains(rig.Health.Current.Issues, i => i.Code == HealthIssueCodes.ConfigReloadFailed);
    }

    [Fact]
    public void ACleanStartup_ShowsNoIssue()
    {
        using var rig = ReporterRig.Start(CleanEverything);

        Assert.Null(rig.UnknownKeysIssue);
        Assert.True(rig.Health.Current.IsOk);
    }

    [Fact]
    public void TheRepairPlan_OffersNoButtonsForTheUnknownKeysIssue()
    {
        // Spec 4. Bug caught: the banner offering "Restart Bosun" / "Restart rclone", which cannot fix
        // a typo in a file.
        Assert.Equal("config.unknown-keys", HealthIssueCodes.ConfigUnknownKeys);
        Assert.Empty(RepairActionPlan.ForIssue(HealthIssueCodes.ConfigUnknownKeys));
    }

    [Fact]
    public void TheRepairPlan_OffersNoButtons_WhenTheUnknownKeysIssueIsTheTopIssueOfARealHealthSnapshot()
    {
        // The same, end to end: the banner's top issue for a file with a typo is this one, and it has
        // no buttons.
        using var rig = ReporterRig.Start(Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe));

        var top = rig.Health.Current.TopIssue;
        Assert.NotNull(top);
        Assert.Equal(HealthIssueCodes.ConfigUnknownKeys, top.Code);
        Assert.Empty(RepairActionPlan.ForIssue(top.Code));
    }

    // ================================================================================================
    // 10. The host editor's writer refuses while there are unknown keys
    // ================================================================================================

    private sealed class WriterRig : IDisposable
    {
        public required string ConfigPath { get; init; }
        public required string Directory { get; init; }
        public required FakeConfigFileReader Reader { get; init; }
        public required FakeConfigFileWatcher Watcher { get; init; }
        public required FakeTimeProvider Time { get; init; }
        public required HostConfigStoreOptions Options { get; init; }
        public required HostConfigStore Store { get; init; }
        public required HostConfigWriter Writer { get; init; }
        public int ConfigChangedCount { get; set; }

        public static WriterRig Start(string tempDirectory, string toml, HostConfigStoreOptions? options = null)
        {
            System.IO.Directory.CreateDirectory(tempDirectory);
            var configPath = Path.Combine(tempDirectory, "hosts.toml");
            File.WriteAllText(configPath, toml);

            var reader = new FakeConfigFileReader();
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            options ??= new HostConfigStoreOptions();
            var store = LoadStore(toml, null, options, reader, watcher, time);
            var writer = new HostConfigWriter(configPath, store, AlwaysExists, new RecordingDelayTimeProvider());
            var rig = new WriterRig
            {
                ConfigPath = configPath, Directory = tempDirectory, Reader = reader, Watcher = watcher,
                Time = time, Options = options, Store = store, Writer = writer,
            };
            store.ConfigChanged += (_, _) => rig.ConfigChangedCount++;
            return rig;
        }

        /// <summary>A hand edit: the file on disk and the store's view of it both change.</summary>
        public void HandEdit(string toml)
        {
            File.WriteAllText(ConfigPath, toml);
            Reader.Content = toml;
            Watcher.RaiseChanged();
            Time.Advance(Options.DebounceDelay);
        }

        public void AssertNothingWritten(string expectedContent)
        {
            Assert.Equal(expectedContent, File.ReadAllText(ConfigPath));
            // No temp file, nothing else. The one thing that may be there is the hosts.toml.bak an EARLIER
            // successful save made (bs-425x); that a refusal makes none is covered in HostConfigWriterTests,
            // where the directory is listed before and after.
            Assert.Equal(
                new[] { ConfigPath },
                System.IO.Directory.GetFiles(Directory).Where(f => f != ConfigPath + ".bak").ToArray());
        }

        public void Dispose() => Store.Dispose();
    }

    private static HostConfig NewHost(string key = "added") => new()
    {
        Key = key,
        DisplayName = "Added",
        Hostname = "added.example.internal",
        Port = 22,
        User = "someuser",
        IdentityFile = "~/.ssh/id_ed25519",
        Mount = new MountConfig
        {
            Mode = MountMode.OnDemand,
            Drive = "P:",
            RemotePath = "/srv/data",
            VfsCacheMode = "writes",
            NetworkMode = true,
            IdleUnmountSeconds = 0,
        },
        Session = new SessionConfig { Autostart = false, Reconnect = true, Tmux = false },
        Probe = new ProbeConfig { IntervalSeconds = 0, DeepProbe = true },
    };

    private const string RefusalTail =
        ". Saving from here would delete them. Fix or remove them in the file, then save again.";

    [Fact]
    public async Task Save_WhileTheLoadedFileHasAnUnknownKey_IsRefusedWithTheSpecifiedMessage_AndWritesNothing()
    {
        // Spec 5, exact text. Bug caught: the save goes ahead and deletes the user's setting, or the
        // message does not name it, or a backup/temp file is left behind.
        var toml = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        using var rig = WriterRig.Start(_tempDirectory, toml);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Equal(
            $"Nothing was saved. '{rig.ConfigPath}' has settings Bosun does not recognise: " +
            $"{Shown("hosts.nas.mount.drve", LineOf(toml, "drve"))}{RefusalTail}",
            result.Error);
        rig.AssertNothingWritten(toml);
        Assert.False(rig.Store.Current.Hosts.ContainsKey("added"));
        Assert.Equal(0, rig.ConfigChangedCount);
    }

    [Fact]
    public async Task Delete_WhileTheLoadedFileHasUnknownKeys_IsRefused_NamingEveryOne_AndWritesNothing()
    {
        var toml = Toml("verbose = true", NasTop, NasMount, NasProbe, "[plugins]", "a = 1");
        using var rig = WriterRig.Start(_tempDirectory, toml);

        var result = await rig.Writer.DeleteHostAsync("nas");

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.StartsWith($"Nothing was saved. '{rig.ConfigPath}' has settings Bosun does not recognise: ", result.Error, StringComparison.Ordinal);
        Assert.EndsWith(RefusalTail, result.Error, StringComparison.Ordinal);
        Assert.Contains(Shown("verbose", 1), result.Error, StringComparison.Ordinal);
        Assert.Contains(Shown("plugins", LineOf(toml, "[plugins]")), result.Error, StringComparison.Ordinal);
        rig.AssertNothingWritten(toml);
        Assert.True(rig.Store.Current.Hosts.ContainsKey("nas"));
    }

    [Fact]
    public async Task OnceAHandEditRemovesTheUnknownKeys_SavesWorkAgain()
    {
        // Spec 5 + CONFIG-SCHEMA.md: "the next reload clears the warning and saves work again". Bug
        // caught: the refusal is latched and never released.
        var toml = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        using var rig = WriterRig.Start(_tempDirectory, toml);
        Assert.False((await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add)).Succeeded);

        rig.HandEdit(CleanNas);
        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);

        Assert.True(result.Succeeded, result.Error);
        Assert.True(rig.Store.Current.Hosts.ContainsKey("added"));
    }

    [Fact]
    public async Task ASaveRacingAReloadThatAddsAnUnknownKey_SeesTheSettledStateAndIsRefused()
    {
        // Spec 5: "A save racing a reload must see the settled state." The edit has been noticed but
        // its reload is still inside the debounce window when Save is pressed. Bug caught: the writer
        // answers from the pre-edit (clean) state and overwrites the edit, deleting the new key.
        using var rig = WriterRig.Start(_tempDirectory, CleanNas);
        var edited = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        File.WriteAllText(rig.ConfigPath, edited);
        rig.Reader.Content = edited;
        rig.Watcher.RaiseChanged();

        var save = rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);
        rig.Time.Advance(rig.Options.DebounceDelay);
        var result = await save.WaitAsync(FakeTimeDriver.HangGuard);

        Assert.False(result.Succeeded);
        Assert.Contains("does not recognise", result.Error, StringComparison.Ordinal);
        Assert.Contains(Shown("hosts.nas.mount.drve", LineOf(edited, "drve")), result.Error, StringComparison.Ordinal);
        rig.AssertNothingWritten(edited);
    }

    [Fact]
    public async Task ASaveRacingAReloadThatRemovesTheUnknownKeys_SeesTheSettledStateAndSucceeds()
    {
        // The mirror: the stale state says "refuse", the settled one says "fine". Bug caught: the
        // writer refuses from the stale list after the user has already fixed the file.
        using var rig = WriterRig.Start(_tempDirectory, Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe));
        File.WriteAllText(rig.ConfigPath, CleanNas);
        rig.Reader.Content = CleanNas;
        rig.Watcher.RaiseChanged();

        var save = rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);
        rig.Time.Advance(rig.Options.DebounceDelay);
        var result = await save.WaitAsync(FakeTimeDriver.HangGuard);

        Assert.True(result.Succeeded, result.Error);
    }

    [Fact]
    public async Task AFailedReload_TakesPrecedenceOverUnknownKeys_InTheRefusal()
    {
        // Spec 5: "A failed reload (bs-kj5 refusal) takes precedence." The unknown keys belong to the
        // earlier file, not to what is on disk now. Bug caught: the message sends the user looking
        // for a typo that may no longer exist while the real problem is a file that does not load.
        var toml = Toml(NasTop, NasMount, "drve = \"M:\"", NasProbe);
        using var rig = WriterRig.Start(_tempDirectory, toml);
        const string broken = "this is = [not toml";
        rig.HandEdit(broken);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Error);
        Assert.StartsWith($"Nothing was saved. '{rig.ConfigPath}' has errors from its last edit", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("does not recognise", result.Error, StringComparison.Ordinal);
        rig.AssertNothingWritten(broken);
    }

    [Fact]
    public async Task WhatBosunWrites_LoadsWithNoUnknownKeys_AndTheStoreStaysClean()
    {
        // Spec 6: "Bosun's own writes produce no unknown keys". Bug caught: the TOML writer emits a
        // key or table the finder does not know (the user's next save would then be refused forever).
        using var rig = WriterRig.Start(_tempDirectory, CleanEverything);

        var result = await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add);
        Assert.True(result.Succeeded, result.Error);
        AssertNoUnknowns(rig.Store.UnknownKeys);

        var written = File.ReadAllText(rig.ConfigPath);
        AssertNoUnknowns(UnknownsOf(written));

        // The watcher's echo of Bosun's own write must not change that either.
        rig.Reader.Content = written;
        rig.Watcher.RaiseChanged();
        rig.Time.Advance(rig.Options.DebounceDelay);
        AssertNoUnknowns(rig.Store.UnknownKeys);
        Assert.True((await rig.Writer.SaveHostAsync(NewHost("another") with { Mount = NewHost().Mount with { Drive = "Q:" }, DisplayName = "Another" }, HostSaveMode.Add)).Succeeded);
    }

    [Fact]
    public async Task AfterASave_AHandEditThatAddsAnUnknownKey_IsStillDetected_AndBlocksTheNextSave()
    {
        // A self-write arms the store to skip its own echo. Bug caught: that arming (or the
        // self-write's emptying of the list) swallows a genuine hand edit made right after, so a
        // second save deletes the new key.
        using var rig = WriterRig.Start(_tempDirectory, CleanNas);
        Assert.True((await rig.Writer.SaveHostAsync(NewHost(), HostSaveMode.Add)).Succeeded);

        var edited = "verbose = true\n" + File.ReadAllText(rig.ConfigPath);
        rig.HandEdit(edited);
        AssertSingleUnknown(rig.Store.UnknownKeys, "verbose", 1);

        var result = await rig.Writer.SaveHostAsync(NewHost("another") with { Mount = NewHost().Mount with { Drive = "Q:" }, DisplayName = "Another" }, HostSaveMode.Add);
        Assert.False(result.Succeeded);
        Assert.Contains(Shown("verbose", 1), result.Error, StringComparison.Ordinal);
        rig.AssertNothingWritten(edited);
    }

    // ================================================================================================
    // 11. Documented schema, first-run template and example round-trip with no unknown keys
    // ================================================================================================

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Bosun.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not find Bosun.sln above the test binaries");
    }

    /// <summary>Every ```toml block of docs/CONFIG-SCHEMA.md, concatenated: the document's own
    /// description of every table and key.</summary>
    private static string DocumentedSchemaToml()
    {
        var markdown = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "CONFIG-SCHEMA.md"));
        var blocks = Regex.Matches(markdown, "```toml\\r?\\n(.*?)```", RegexOptions.Singleline)
            .Select(m => m.Groups[1].Value)
            .ToList();
        Assert.True(blocks.Count >= 4, "expected the [global], per-host, [claude_sessions] and [remote_sessions] examples");
        return string.Join("\n", blocks);
    }

    [Fact]
    public void TheSchemaDocumentsExamples_LoadWithNoUnknownKeys()
    {
        // Spec 6. Bug caught: a key documented in CONFIG-SCHEMA.md that the model (and so the finder)
        // does not map, e.g. a schema addition made in the doc only.
        var toml = DocumentedSchemaToml();
        Assert.Contains("mounted_deep_probe_interval_seconds", toml, StringComparison.Ordinal);
        Assert.Contains("[remote_sessions]", toml, StringComparison.Ordinal);

        AssertNoUnknowns(UnknownsOf(toml));
    }

    [Fact]
    public void TheSchemaDocumentsExamples_WithEveryOptionalFeatureOn_RoundTripThroughBosunsWriter_WithNoUnknownKeys()
    {
        // Spec 6: "a round-trip over every table/key documented ... loads with none". The features are
        // switched on so the writer has a reason to emit every table it knows. Bug caught: the writer
        // emits a key (or spelling) the finder does not know.
        var toml = Regex.Replace(DocumentedSchemaToml(), @"enabled(\s*)=(\s*)false", "enabled$1=$2true");
        using var original = LoadStore(toml);
        AssertNoUnknowns(original.UnknownKeys);

        var rewritten = HostConfigTomlWriter.Write(original.Current);
        Assert.Contains("claude_sessions", rewritten, StringComparison.Ordinal);
        Assert.Contains("remote_sessions", rewritten, StringComparison.Ordinal);

        using var reloaded = LoadStore(rewritten);
        AssertNoUnknowns(reloaded.UnknownKeys);
        Assert.Equal(original.Current.Hosts.Keys.Order(), reloaded.Current.Hosts.Keys.Order());
    }

    [Fact]
    public void TheFirstRunTemplate_LoadsWithNoUnknownKeys()
    {
        // Spec 6. Bug caught: the template Bosun writes on first run trips its own warning, so a brand
        // new user sees a Degraded banner and cannot use the host editor.
        AssertNoUnknowns(UnknownsOf(FirstRunConfigTemplate.Content));
    }

    [Fact]
    public void TheFirstRunTemplate_WithItsCommentedExamplesUncommented_HasNoUnknownKeys()
    {
        // The template tells the user to uncomment its example blocks. Bug caught: the example in the
        // template drifts from the schema (a renamed key), so following the template's own
        // instructions produces an unknown-key warning.
        var uncommented = string.Join(
            "\n",
            FirstRunConfigTemplate.Content.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').Select(Uncomment));
        Assert.Contains("[hosts.example-nas]", uncommented.Split('\n').Select(l => l.Trim()));

        AssertNoUnknowns(UnknownsOf(uncommented));

        static string Uncomment(string line)
        {
            var body = line.TrimStart();
            if (!body.StartsWith('#'))
            {
                return line;
            }

            var candidate = body.TrimStart('#').Trim();
            return Regex.IsMatch(candidate, @"^(\[[^\]]+\]|[a-z_]+\s*=)") ? candidate : line;
        }
    }

    [Fact]
    public void TheCommittedExampleConfig_LoadsWithNoUnknownKeys()
    {
        // config/hosts.example.toml is what a user copies to start. Bug caught: the example drifts
        // from the schema and every user who copies it starts with a Degraded banner.
        var example = File.ReadAllText(Path.Combine(RepoRoot(), "config", "hosts.example.toml"));

        AssertNoUnknowns(UnknownsOf(example));
    }

    // ================================================================================================
    // 12. Fail closed when the check itself throws
    // ================================================================================================

    private static HostConfigStoreOptions FinderThatThrowsWhile(Func<bool> shouldThrow) => new()
    {
        UnknownKeyFinder = (text, source) => shouldThrow()
            ? throw new InvalidOperationException("simulated finder fault")
            : UnknownConfigKeyFinder.Find(text, source),
    };

    [Fact]
    public async Task IfTheCheckThrowsAtStartup_TheLoadSucceeds_AnErrorIsLogged_TheIssueShows_AndSavesAreRefused()
    {
        // Spec 7. Bug caught: a finder fault stops Bosun starting; or it fails OPEN (empty list), so
        // a save deletes keys the check never saw; or it is swallowed without a log.
        using var rig = ReporterRig.Start(CleanNas, FinderThatThrowsWhile(() => true));

        Assert.Single(rig.Store.Current.Hosts);
        Assert.Single(rig.Store.UnknownKeys);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Error);
        Assert.NotNull(rig.UnknownKeysIssue);

        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, "hosts.toml");
        File.WriteAllText(path, CleanNas);
        var writer = new HostConfigWriter(path, rig.Store, AlwaysExists, new RecordingDelayTimeProvider());
        var result = await writer.SaveHostAsync(NewHost(), HostSaveMode.Add);

        Assert.False(result.Succeeded);
        Assert.Equal(CleanNas, File.ReadAllText(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_tempDirectory));
    }

    [Fact]
    public void IfTheCheckThrowsOnAReload_NothingEscapesTheTimerCallback_AndTheReloadIsStillAdopted()
    {
        // Spec 7: "Nothing may throw out of a reload timer callback." FakeTimeProvider runs the
        // callback inside Advance, so an escaping exception would surface here (in production it
        // would end the process). Bug caught: the reload path calls the finder unguarded.
        var throwNow = false;
        using var rig = ReporterRig.Start(CleanNas, FinderThatThrowsWhile(() => throwNow));
        Assert.Empty(rig.Store.UnknownKeys);

        throwNow = true;
        var edited = CleanNas.Replace("nas.example.internal", "nas2.example.internal", StringComparison.Ordinal);
        var thrown = Record.Exception(() => rig.Edit(edited));

        Assert.Null(thrown);
        Assert.Equal("nas2.example.internal", rig.Store.Current.Hosts["nas"].Hostname);
        Assert.Single(rig.Store.UnknownKeys);
        Assert.Contains(rig.Log.Entries, e => e.Level == LogLevel.Error);
        Assert.NotNull(rig.UnknownKeysIssue);
    }

    [Fact]
    public void AfterTheCheckRecovers_ACleanLoadClearsTheCouldNotCheckEntry()
    {
        // Bug caught: the fail-closed entry is sticky, so one transient fault blocks saves until
        // Bosun restarts.
        var throwNow = true;
        using var rig = ReporterRig.Start(CleanNas, FinderThatThrowsWhile(() => throwNow));
        Assert.Single(rig.Store.UnknownKeys);

        throwNow = false;
        rig.Edit(CleanNas.Replace("nas.example.internal", "nas2.example.internal", StringComparison.Ordinal));

        AssertNoUnknowns(rig.Store.UnknownKeys);
        Assert.Null(rig.UnknownKeysIssue);
    }

    // ------------------------------------------------------------------------------------------------

    private sealed class ListLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
