using System.Text.RegularExpressions;
using Bosun.Configuration;
using Tomlyn;
using Tomlyn.Model;
using Tomlyn.Serialization;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-0vp. Tomlyn binds a file into the raw model and silently ignores any table or key the model does
/// not map; <see cref="HostConfigTomlWriter"/> then drops it on the next save. <see cref="UnknownConfigKeyFinder"/>
/// finds those, with a path and a 1-based line. Pure text in, list out: no files, no clock.
/// </summary>
public sealed class UnknownConfigKeyFinderTests
{
    // Line numbers below are asserted, so the fixtures are written line by line. Line 1 is the first
    // line of the raw string.
    private const string Host = """
        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 22
        user          = "someuser"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode        = "persistent"
          drive       = "N:"
          remote_path = "/volume1/share"

          [hosts.nas.probe]
          interval_seconds = 60
          deep_probe       = true
        """;

    private static IReadOnlyList<UnknownConfigKey> Find(string toml) => UnknownConfigKeyFinder.Find(toml);

    private static string[] Rendered(string toml) => Find(toml).Select(k => k.ToString()).ToArray();

    [Fact]
    public void AFileOfKnownKeys_HasNone()
    {
        Assert.Empty(Find(Host));
    }

    [Fact]
    public void AnEmptyFile_HasNone()
    {
        Assert.Empty(Find(string.Empty));
    }

    [Fact]
    public void AMisspeltKeyInAHostsMountTable_IsReportedWithItsFullPathAndLine()
    {
        var toml = Host.Replace("drive       = \"N:\"", "drve        = \"N:\"", StringComparison.Ordinal);

        var key = Assert.Single(Find(toml));

        Assert.Equal("hosts.nas.mount.drve", key.Path);
        Assert.Equal(10, key.Line);
        Assert.Equal("hosts.nas.mount.drve (line 10)", key.ToString());
    }

    [Fact]
    public void UnknownKeys_AreNotAConfigError_TheFileStillParsesAndValidates()
    {
        // The maintainer's decision (bs-0vp, option B): accepted and warned, not rejected. This is also the
        // reason a save has to be refused: the parser is happy, so nothing else would stop the rewrite.
        var toml = Host.Replace("drive       = \"N:\"", "drive       = \"N:\"\ndrve = \"X:\"", StringComparison.Ordinal)
            + "\n\n[extras]\na = 1\n";

        var config = ConfigParser.Parse(toml);

        Assert.Equal("N:", config.Hosts["nas"].Mount.Drive);
        Assert.Empty(ConfigValidator.Validate(config, _ => true).Errors);
        Assert.Equal(2, Find(toml).Count);
    }

    [Fact]
    public void AnUnknownKeyDirectlyOnAHost_IsReported()
    {
        var toml = Host.Replace("port          = 22", "port          = 22\nporrt = 23", StringComparison.Ordinal);

        Assert.Equal(["hosts.nas.porrt (line 5)"], Rendered(toml));
    }

    [Fact]
    public void AnUnknownTable_IsReportedOnceAsTheTable_NotOncePerKeyInside()
    {
        var toml = Host + "\n\n[extras]\nfirst = 1\nsecond = 2\nthird = 3\n";

        Assert.Equal(["extras (line 17)"], Rendered(toml));
    }

    [Fact]
    public void AnUnknownTableUnderAHost_AndItsSubTables_AreReportedOnceAsTheTable()
    {
        var toml = Host + "\n\n  [hosts.nas.extra]\n  a = 1\n\n    [hosts.nas.extra.deeper]\n    b = 2\n";

        Assert.Equal(["hosts.nas.extra (line 17)"], Rendered(toml));
    }

    [Fact]
    public void AnUnknownTableWrittenAsAnArrayOfTables_IsReportedOnce()
    {
        var toml = Host + "\n\n[[rules]]\nname = \"a\"\n\n[[rules]]\nname = \"b\"\n";

        Assert.Equal(["rules (line 17)"], Rendered(toml));
    }

    [Fact]
    public void AnUnknownKeyAtTheTopOfTheFile_IsReported()
    {
        var toml = "version = 2\n" + Host;

        Assert.Equal(["version (line 1)"], Rendered(toml));
    }

    [Fact]
    public void ADottedUnknownKeyInsideATable_IsReportedByWhereItFirstDiverges()
    {
        var toml = Host + "\ncolour.fg = \"red\"\n";

        // Appended to [hosts.nas.probe]: hosts.nas.probe.colour is the first segment the schema lacks.
        Assert.Equal(["hosts.nas.probe.colour (line 16)"], Rendered(toml));
    }

    [Fact]
    public void ADottedKnownPath_WrittenAsDottedKeys_IsNotUnknown()
    {
        var toml = """
            hosts.nas.display_name = "NAS"
            hosts.nas.hostname = "nas.example.internal"
            hosts.nas.port = 22
            hosts.nas.user = "someuser"
            hosts.nas.identity_file = "~/.ssh/id_ed25519"
            hosts.nas.mount.mode = "none"
            hosts.nas.probe.interval_seconds = 0
            hosts.nas.probe.deep_probe = false
            global.rclone_rc_port = 5572
            """;

        Assert.Empty(Find(toml));
    }

    [Fact]
    public void AnUnknownKeyInsideAnInlineTable_IsReported()
    {
        var toml = """
            [hosts.nas]
            display_name = "NAS"
            mount = { mode = "none", bogus = 1 }
            """;

        Assert.Equal(["hosts.nas.mount.bogus (line 3)"], Rendered(toml));
    }

    [Fact]
    public void AHostKeyTheUserChose_IsNeverUnknown_WhateverItIs()
    {
        var toml = Host.Replace("hosts.nas", "hosts.\"my host\"", StringComparison.Ordinal);

        Assert.Empty(Find(toml));
    }

    [Fact]
    public void ANonBareSegmentInAReportedPath_IsQuotedSoThePathCanBeRead()
    {
        var toml = Host.Replace("hosts.nas", "hosts.\"my host\"", StringComparison.Ordinal) + "\n\n[hosts.\"my host\".extra]\nx = 1\n";

        Assert.Equal(["hosts.\"my host\".extra (line 17)"], Rendered(toml));
    }

    [Fact]
    public void UnknownKeysInEveryFixedTable_AreAllReported_InFileOrder()
    {
        var toml = """
            [global]
            rclone_rc_port = 5572
            rclone_rc_prot = 1

            [claude_sessions]
            enabled = true
            enabeld = true

            [remote_sessions]
            enabled = false
            development_aera = "x"

            [hosts.nas]
            display_name  = "NAS"
            hostname      = "nas.example.internal"
            port          = 22
            user          = "someuser"
            identity_file = "~/.ssh/id_ed25519"
            usr = "typo"

              [hosts.nas.mount]
              mode = "none"
              moode = "none"

              [hosts.nas.session]
              tmux = false
              tmuxx = false

              [hosts.nas.probe]
              interval_seconds = 0
              deep_probe = false
              deep_prob = false
            """;

        Assert.Equal(
            [
                "global.rclone_rc_prot (line 3)",
                "claude_sessions.enabeld (line 7)",
                "remote_sessions.development_aera (line 11)",
                "hosts.nas.usr (line 19)",
                "hosts.nas.mount.moode (line 23)",
                "hosts.nas.session.tmuxx (line 27)",
                "hosts.nas.probe.deep_prob (line 32)",
            ],
            Rendered(toml));
    }

    [Fact]
    public void KeysAreCaseSensitive_ADifferentlyCasedKeyIsReported()
    {
        // TOML keys are case-sensitive. If this ever stops being so, a silently ignored key is possible.
        var toml = Host.Replace("display_name ", "Display_Name ", StringComparison.Ordinal);

        Assert.Equal(["hosts.nas.Display_Name (line 2)"], Rendered(toml));
        // ...and it really is ignored by the parser, which is the whole hazard: the file is a config error
        // for a different reason (display_name is required), not because of the unknown key.
        Assert.Throws<ConfigParseException>(() => ConfigParser.Parse(toml));
    }

    [Fact]
    public void TheSamePathTwice_IsReportedOnce_AtItsFirstLine()
    {
        var toml = Host + "\n\n[extras]\na = 1\n\n[extras.more]\nb = 1\n";

        Assert.Equal(["extras (line 17)"], Rendered(toml));
    }

    [Fact]
    public void TextThatIsNotToml_FailsClosed_RatherThanThrowingOrReportingNone()
    {
        // ConfigParser has already rejected this by the time the store asks, so the finder must not add a
        // second, different exception. It must not answer "none" either: that would let a save go ahead.
        var found = Assert.Single(Find("this is = [not toml"));
        Assert.Equal(0, found.Line);
        Assert.StartsWith("(could not check hosts.toml for unknown keys", found.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void Describe_ListsEveryKeyOnOneLine()
    {
        var text = UnknownConfigKey.Describe([new UnknownConfigKey("a.b", 3), new UnknownConfigKey("c", 9)]);

        Assert.Equal("a.b (line 3), c (line 9)", text);
    }

    // ----------------------------------------------------------------------------------------
    // The schema document, the model and the writer all agree (bs-0vp acceptance item 2)
    // ----------------------------------------------------------------------------------------

    /// <summary>
    /// Every fenced <c>toml</c> block in docs/CONFIG-SCHEMA.md, joined into one file. Together they use
    /// every table and key the document describes: [global], one fully populated host with its mount,
    /// session and probe tables, [claude_sessions] and [remote_sessions].
    /// </summary>
    private static string SchemaDocumentToml()
    {
        var markdown = File.ReadAllText(Path.Combine(RepoRoot(), "docs", "CONFIG-SCHEMA.md"));
        var blocks = Regex.Matches(markdown, "```toml\\r?\\n(?<body>.*?)```", RegexOptions.Singleline)
            .Select(m => m.Groups["body"].Value)
            .ToArray();
        Assert.NotEmpty(blocks);
        return string.Join("\n", blocks);
    }

    [Fact]
    public void EveryTableAndKeyInTheSchemaDocument_LoadsWithNoUnknownKeys()
    {
        var toml = SchemaDocumentToml();

        // Parses and binds (a doc example that does not load would be a doc bug in its own right)...
        var config = ConfigParser.Parse(toml, "CONFIG-SCHEMA.md");
        Assert.Single(config.Hosts);
        Assert.True(config.RemoteSessions.DevelopmentArea is not null);

        // ...and uses nothing the model does not map.
        Assert.Empty(Find(toml));
    }

    [Fact]
    public void TheSchemaDocumentAndTheModelNameTheSameKeys_InBothDirections()
    {
        // The finder only proves "document keys are a subset of the model". The other direction (a key the
        // model has that the document never mentions) is a documentation gap, and fails here too, so a
        // disagreement is reported rather than one side quietly winning.
        var fromDocument = LeafPaths(Tomlyn.TomlSerializer.Deserialize<TomlTable>(SchemaDocumentToml())!, hostKeyDepth: 1);
        var fromModel = ModelLeafPaths(typeof(BosunConfigRaw), prefix: "");

        Assert.Equal(fromModel.Order(StringComparer.Ordinal), fromDocument.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void WhatBosunsOwnWriterProduces_ReparsesToAnEqualConfig_WithNoUnknownKeys()
    {
        var original = ConfigParser.Parse(SchemaDocumentToml(), "CONFIG-SCHEMA.md");

        var written = HostConfigTomlWriter.Write(original);
        var reparsed = ConfigParser.Parse(written, "written");

        Assert.Empty(Find(written));
        HostConfigTomlWriterTests.AssertConfigsEquivalent(original, reparsed);
        // Every table the document describes is still there after the writer: nothing was dropped.
        Assert.Equal(original.RemoteSessions.Enabled, reparsed.RemoteSessions.Enabled);
        Assert.Equal(original.RemoteSessions.DevelopmentArea, reparsed.RemoteSessions.DevelopmentArea);
        Assert.Equal(original.RemoteSessions, reparsed.RemoteSessions);
        Assert.Equal(original.ClaudeSessions.Enabled, reparsed.ClaudeSessions.Enabled);
    }

    [Fact]
    public void TheCommittedExampleConfig_HasNoUnknownKeys()
    {
        var example = File.ReadAllText(Path.Combine(RepoRoot(), "config", "hosts.example.toml"));

        Assert.Empty(Find(example));
    }

    private static IEnumerable<string> LeafPaths(TomlTable table, int hostKeyDepth, string prefix = "", int depth = 0)
    {
        foreach (var (key, value) in table)
        {
            // The segment right under [hosts] is the user's host key; stand in `*` for it.
            var segment = prefix == "hosts" && depth == hostKeyDepth ? "*" : key;
            var path = prefix.Length == 0 ? segment : $"{prefix}.{segment}";

            if (value is TomlTable child)
            {
                foreach (var leaf in LeafPaths(child, hostKeyDepth, path, depth + 1))
                {
                    yield return leaf;
                }
            }
            else
            {
                yield return path;
            }
        }
    }

    private static IEnumerable<string> ModelLeafPaths(Type type, string prefix)
    {
        foreach (var property in type.GetProperties())
        {
            if (property.GetCustomAttributes(typeof(TomlPropertyNameAttribute), inherit: false)
                    .SingleOrDefault() is not TomlPropertyNameAttribute name)
            {
                continue;
            }

            var path = prefix.Length == 0 ? name.Name : $"{prefix}.{name.Name}";
            var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;

            if (propertyType.IsGenericType && propertyType.GetGenericTypeDefinition() == typeof(Dictionary<,>))
            {
                foreach (var leaf in ModelLeafPaths(propertyType.GetGenericArguments()[1], $"{path}.*"))
                {
                    yield return leaf;
                }
            }
            else if (propertyType.IsClass && propertyType != typeof(string)
                     && !propertyType.IsGenericType)
            {
                foreach (var leaf in ModelLeafPaths(propertyType, path))
                {
                    yield return leaf;
                }
            }
            else
            {
                yield return path;
            }
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Bosun.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName
            ?? throw new InvalidOperationException($"Could not find Bosun.sln above {AppContext.BaseDirectory}");
    }
}
