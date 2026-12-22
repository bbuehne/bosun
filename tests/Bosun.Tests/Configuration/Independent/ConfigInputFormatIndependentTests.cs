using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;
using Bosun.UI.HostEditor;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// Independent test-author pass for bs-98hb, written from docs/CONFIG-SCHEMA.md and the issue, before
/// reading <see cref="ConfigValidator"/>: the <c>session.tab_color</c> format, the maximum of the two
/// mounted-probe cadences, and an <c>identity_file</c> that is not absolute or contains <c>$</c>.
/// </summary>
/// <remarks>
/// Most cases start from TOML text, because absent, blank and zero only differ there. The
/// identity-file check is always a recording fake, so no test looks at a real key. The save tests write
/// to a temp directory of their own.
/// </remarks>
public sealed class ConfigInputFormatIndependentTests : IDisposable
{
    private const string TabColorRule = "invalid-tab-color";
    private const string ShallowTooLarge = "mounted-probe-interval-too-large";
    private const string ShallowTooSmall = "invalid-mounted-probe-interval";
    private const string DeepTooLarge = "mounted-deep-probe-interval-too-large";
    private const string DeepTooSmall = "invalid-mounted-deep-probe-interval";
    private const string NotAbsolute = "identity-file-not-absolute";
    private const string OnMountedDrive = "identity-file-on-mounted-drive";
    private const string NetworkPath = "identity-file-network-path";
    private const string BadCharacters = "invalid-identity-file-characters";

    /// <summary>On C:, which no host can mount.</summary>
    private const string GoodKey = @"C:\keys\id_ed25519";

    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "bosun-tests", "config-input-format", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    // ===================================================================================
    // Fixtures
    // ===================================================================================

    /// <summary>Records every path the validator asks about, and says each one exists.</summary>
    private sealed class ExistenceProbe
    {
        public List<string> Calls { get; } = [];

        public bool Exists(string path)
        {
            Calls.Add(path);
            return true;
        }
    }

    private static string GlobalToml(string lines = "") => "[global]\nrclone_rc_port = 5599\n" + lines + "\n";

    private static string HostToml(
        string key, string mode = "none", string? drive = null, string identityFile = GoodKey, string session = "") =>
        $"""
        [hosts.{key}]
        display_name  = "Host {key}"
        hostname      = "{key}.example.internal"
        port          = 22
        user          = "deploy-user"
        identity_file = '{identityFile}'
          [hosts.{key}.mount]
          mode = "{mode}"
          {(drive is null ? string.Empty : $"drive = \"{drive}\"\n  remote_path = \"/srv/{key}\"")}
          [hosts.{key}.session]
          {session}
          [hosts.{key}.probe]
          interval_seconds = 0
          deep_probe       = false

        """;

    private static string TabColorLine(string value) => $"tab_color = '{value}'";

    private static ConfigValidationResult Validate(string toml, ExistenceProbe? probe = null) =>
        ConfigValidator.Validate(ConfigParser.Parse(toml), (probe ?? new ExistenceProbe()).Exists);

    private static string Describe(ConfigValidationResult result) =>
        result.IsValid ? "(no errors)" : string.Join(" | ", result.Errors.Select(e => $"{e.Rule}: {e.Message}"));

    private static void AssertClean(ConfigValidationResult result) => Assert.True(result.IsValid, Describe(result));

    private static void AssertRules(ConfigValidationResult result, params string[] expected) =>
        Assert.True(
            expected.Order(StringComparer.Ordinal).SequenceEqual(result.Errors.Select(e => e.Rule).Order(StringComparer.Ordinal)),
            $"expected [{string.Join(", ", expected)}]; got {Describe(result)}");

    [Fact]
    public void Baseline_IsValid()
    {
        // Every "exactly these rules" assertion below depends on this.
        AssertClean(Validate(
            GlobalToml() + HostToml("files", "persistent", "Q:") + HostToml("ondemand", "on-demand", "Y:") + HostToml("jump")));
    }

    // ===================================================================================
    // session.tab_color
    // ===================================================================================

    [Theory]
    [InlineData("#012345")]
    [InlineData("#6789ab")]
    [InlineData("#cdefAB")]
    [InlineData("#CDEF00")]
    [InlineData("#aB9")]
    public void TabColor_EveryHexDigitInEitherCase_IsAccepted(string value)
    {
        // Bug class: a character class that stops short (a-e, 0-8) or refuses mixed case.
        AssertClean(Validate(HostToml("nas", session: TabColorLine(value))));
    }

    [Theory]
    [InlineData('/')] // before '0'
    [InlineData(':')] // after '9'
    [InlineData('@')] // before 'A'
    [InlineData('G')] // after 'F'
    [InlineData('`')] // before 'a'
    [InlineData('g')] // after 'f'
    [InlineData('-')]
    [InlineData('+')]
    [InlineData(' ')]
    [InlineData('#')]
    [InlineData('\uFF11')] // fullwidth 1
    [InlineData('\u0661')] // Arabic-indic 1
    [InlineData('\uFF21')] // fullwidth A
    public void TabColor_ANonHexCharacterAnywhere_IsRejected(char bad)
    {
        // Bug classes: an off-by-one character range, \d or char.IsDigit letting other scripts' digits
        // through, a number parse accepting a sign or inner spaces, and a check that only looks at one end.
        for (var position = 1; position <= 6; position++)
        {
            var value = "#123456".Remove(position, 1).Insert(position, bad.ToString());
            AssertRules(Validate(HostToml("nas", session: TabColorLine(value))), TabColorRule);
        }

        AssertRules(Validate(HostToml("nas", session: TabColorLine($"#12{bad}"))), TabColorRule);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(12)]
    public void TabColor_WithADigitCountOtherThanThreeOrSix_IsRejected(int digits)
    {
        // Bug classes: {3,6} read as a range, (three)+ accepting 9 or 12, and an alpha channel accepted.
        AssertRules(Validate(HostToml("nas", session: TabColorLine("#" + new string('a', digits)))), TabColorRule);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t")]
    public void TabColor_BlankInTheFile_IsTheSameAsAbsent(string value)
    {
        // Spec: "A blank value is the same as absent." Bug class: a blank that loaded before the format
        // rule existed now refused, or kept as text and passed on to Terminal.
        var config = ConfigParser.Parse(HostToml("nas", session: TabColorLine(value)));

        Assert.Null(config.Hosts["nas"].Session.TabColor);
        AssertClean(ConfigValidator.Validate(config, _ => true));
    }

    [Fact]
    public void TabColor_EveryColourTheFormOffers_IsAccepted()
    {
        // Bug class: a palette entry the save then refuses.
        Assert.NotEmpty(TabColorPalette.Choices);
        Assert.All(TabColorPalette.Choices, c => AssertClean(Validate(HostToml("nas", session: TabColorLine(c.Hex)))));
    }

    [Theory]
    [InlineData("none", null)]
    [InlineData("on-demand", "Y:")]
    [InlineData("persistent", "Q:")]
    public void TabColor_IsCheckedWhateverTheMountMode(string mode, string? drive)
    {
        // A shell-only host still gets a Terminal profile. Bug class: the rule placed inside the
        // "this host mounts" branch.
        AssertRules(Validate(HostToml("nas", mode, drive, session: TabColorLine("red"))), TabColorRule);
    }

    // ===================================================================================
    // global.mounted_probe_interval_seconds, global.mounted_deep_probe_interval_seconds
    // ===================================================================================

    [Theory]
    [InlineData(1, 1)]
    [InlineData(299, 899)]
    [InlineData(300, 900)]
    [InlineData(300, 1)] // no rule relates the two
    [InlineData(1, 900)]
    public void MountedIntervals_InsideTheirRanges_AreAcceptedAndBoundToTheirOwnField(int shallow, int deep)
    {
        // Bug classes: an exclusive bound, the two maxima swapped, an invented "deep must be slower"
        // rule, or the two keys bound to each other's field.
        var config = ConfigParser.Parse(
            GlobalToml($"mounted_probe_interval_seconds = {shallow}\nmounted_deep_probe_interval_seconds = {deep}") + HostToml("nas"));

        Assert.Equal(shallow, config.Global.MountedProbeIntervalSeconds);
        Assert.Equal(deep, config.Global.MountedDeepProbeIntervalSeconds);
        AssertClean(ConfigValidator.Validate(config, _ => true));
    }

    [Fact]
    public void MountedInterval_AtItsMaximumWithTheMostFailures_IsTheWorstLegalCombination()
    {
        // Spec: 300 x 10 is legal. Bug class: an invented cap on the product.
        AssertClean(Validate(GlobalToml("mounted_probe_interval_seconds = 300\nfailures_before_unmount = 10") + HostToml("nas")));
    }

    [Theory]
    [InlineData("0", ShallowTooSmall, DeepTooSmall)]
    [InlineData("-1", ShallowTooSmall, DeepTooSmall)]
    [InlineData("-2147483648", ShallowTooSmall, DeepTooSmall)]
    [InlineData("901", ShallowTooLarge, DeepTooLarge)]
    [InlineData("2147483647", ShallowTooLarge, DeepTooLarge)]
    public void MountedIntervals_BothOutOfRange_ReportOneRuleEach(string value, string shallowRule, string deepRule)
    {
        // Zero is a value, not "absent". Bug classes: zero defaulted away, the second interval not
        // checked after the first fails, or minimum and maximum both reported for one value.
        AssertRules(
            Validate(GlobalToml($"mounted_probe_interval_seconds = {value}\nmounted_deep_probe_interval_seconds = {value}") + HostToml("nas")),
            shallowRule,
            deepRule);
    }

    [Theory]
    [InlineData("[global]\nrclone_rc_port = 5599\n")]
    [InlineData("[global]\n")]
    [InlineData("")]
    public void MountedIntervals_Absent_BecomeTheDefaultsAndPass(string global)
    {
        var config = ConfigParser.Parse(global + HostToml("nas"));

        Assert.Equal(60, config.Global.MountedProbeIntervalSeconds);
        Assert.Equal(300, config.Global.MountedDeepProbeIntervalSeconds);
        AssertClean(ConfigValidator.Validate(config, _ => true));
    }

    [Theory]
    [InlineData("mounted_probe_interval_seconds")]
    [InlineData("mounted_deep_probe_interval_seconds")]
    public void MountedInterval_TooLargeForAnInteger_IsRefusedAtLoad_NotWrapped(string key)
    {
        // 4294967356 is 2^32 + 60. Bug class: an unchecked narrowing that turns it into a legal 60.
        Assert.Throws<ConfigParseException>(() => ConfigParser.Parse(GlobalToml($"{key} = 4294967356") + HostToml("nas")));
    }

    [Fact]
    public void AHostsOwnProbeInterval_HasNoMaximum()
    {
        // Spec: probe.interval_seconds is the idle cadence; while mounted the smaller value is used, so
        // a slow idle cadence is harmless. Bug class: the new maximum applied to the per-host field too.
        AssertClean(Validate(HostToml("nas").Replace("interval_seconds = 0", "interval_seconds = 86400", StringComparison.Ordinal)));
    }

    // ===================================================================================
    // identity_file: which rule wins, and no file-system call for a refused shape
    // ===================================================================================

    /// <summary>Path, then the rules expected with Q: mounted by "files" and N: left on a shell-only host.</summary>
    public static TheoryData<string, string, string[]> RefusedIdentityFiles => new()
    {
        // Drive-relative: the mounted-drive rule wins only for a letter that is mounted.
        { "drive-relative-mounted", "Q:id", [OnMountedDrive] },
        { "drive-relative-on-shell-only-hosts-letter", "N:id", [NotAbsolute] },
        { "drive-relative-not-mounted", @"D:keys\id", [NotAbsolute] },
        { "drive-relative-parent", @"C:..\keys\id", [NotAbsolute] },
        { "drive-only", "C:", [NotAbsolute] },

        // Shapes a user is likely to write believing they are absolute.
        { "git-bash-path", "/c/Users/you/.ssh/id_ed25519", [NotAbsolute] },
        { "file-url", "file:///C:/keys/id", [NotAbsolute] },
        { "leading-space", @" C:\keys\id", [NotAbsolute] },
        { "tilde-without-separator", "~id", [NotAbsolute] },
        { "tilde-in-the-middle", @"keys\~\id", [NotAbsolute] },
        { "dot-ssh", ".ssh/id_ed25519", [NotAbsolute] },
        { "parent-only", "..", [NotAbsolute] },

        // The character rule is separate: it is reported beside whichever location rule applies.
        { "powershell-variable", @"$HOME\.ssh\id", [NotAbsolute, BadCharacters] },
        { "cmd-variable", @"%USERPROFILE%\.ssh\id", [NotAbsolute, BadCharacters] },
        { "admin-share", @"\\192.0.2.10\c$\keys\id", [NetworkPath, BadCharacters] },
        { "dollar-on-mounted-drive", @"Q:\$keys\id", [OnMountedDrive, BadCharacters] },
    };

    [Theory]
    [MemberData(nameof(RefusedIdentityFiles))]
    public void IdentityFile_RefusedShape_ReportsExactlyItsRules_WithoutAskingTheFileSystem(string name, string path, string[] rules)
    {
        // The fake says every path exists, so a shape the rules miss is accepted and fails here. Bug
        // classes: the wrong rule winning, a location rule hidden by the character rule, two location
        // rules for one path, or a check made on a path that means something different to ssh and rclone.
        var probe = new ExistenceProbe();

        var result = Validate(
            HostToml("files", "persistent", "Q:") + HostToml("shell", drive: "N:") + HostToml("subject", identityFile: path), probe);

        AssertRules(result, rules);
        Assert.All(result.Errors, e => Assert.StartsWith("hosts.subject: identity_file", e.Message, StringComparison.Ordinal));
        Assert.True(probe.Calls.SequenceEqual([GoodKey, GoodKey]), $"{name}: asked about [{string.Join(", ", probe.Calls)}]");
    }

    [Theory]
    [InlineData("~//keys/id")]
    [InlineData(@"~\\keys\id")]
    [InlineData("~/D:id")]
    [InlineData(@"~/D:\keys\id")]
    [InlineData("~")]
    [InlineData("~/")]
    [InlineData("~/../other/id")]
    [InlineData(" ")]
    [InlineData("C")]
    [InlineData(@"C:\")]
    public void IdentityFile_WhateverTheSpelling_TheFileSystemIsOnlyAskedAboutAnAbsolutePath(string path)
    {
        // Spec: the path is judged after ~ expansion. "~/" followed by a rooted or drive-relative part
        // can expand to a path that is not absolute. Bug class: judging the text as written, then
        // checking the expanded path.
        var probe = new ExistenceProbe();

        Validate(HostToml("nas", identityFile: path), probe);

        Assert.All(probe.Calls, asked => Assert.True(Path.IsPathFullyQualified(asked), $"'{path}' was checked as '{asked}'"));
    }

    [Fact]
    public void IdentityFile_AbsoluteWithDotSegments_IsAccepted()
    {
        // Absolute is about the start of the path. Bug class: comparing with the normalised full path.
        var probe = new ExistenceProbe();

        AssertClean(Validate(HostToml("nas", identityFile: @"C:/keys/../other\.\id"), probe));
        Assert.Single(probe.Calls);
    }

    // ===================================================================================
    // Several errors together
    // ===================================================================================

    [Fact]
    public void OneFile_WithEveryNewViolationSpreadOverHosts_ReportsAllOfThemAgainstTheRightHost()
    {
        // Bug classes: a return or break after the first error, or an error naming the wrong host. The
        // bad hosts surround a good one, so neither the first nor the last host can be the only one checked.
        var result = Validate(
            GlobalToml("mounted_probe_interval_seconds = 301\nmounted_deep_probe_interval_seconds = 901")
            + HostToml("first", identityFile: @"keys\id", session: TabColorLine("red"))
            + HostToml("good", session: TabColorLine("#abc"))
            + HostToml("last", identityFile: @"C:\keys\$id", session: TabColorLine("#abcd")));

        AssertRules(result, ShallowTooLarge, DeepTooLarge, NotAbsolute, BadCharacters, TabColorRule, TabColorRule);
        Assert.Equal([TabColorRule, NotAbsolute], RulesFor(result, "first").OrderDescending(StringComparer.Ordinal));
        Assert.Equal([TabColorRule, BadCharacters], RulesFor(result, "last").OrderDescending(StringComparer.Ordinal));
        Assert.Empty(RulesFor(result, "good"));
        Assert.Single(result.Errors, e => e.Message.Contains("global.mounted_probe_interval_seconds", StringComparison.Ordinal));
        Assert.Single(result.Errors, e => e.Message.Contains("global.mounted_deep_probe_interval_seconds", StringComparison.Ordinal));
    }

    private static IEnumerable<string> RulesFor(ConfigValidationResult result, string hostKey) =>
        result.Errors.Where(e => e.Message.StartsWith($"hosts.{hostKey}:", StringComparison.Ordinal)).Select(e => e.Rule);

    // ===================================================================================
    // Round trip
    // ===================================================================================

    [Theory]
    [InlineData("#aBc", @"C:\my keys\it's mine\id")]
    [InlineData("#2D5f3F", "~/.ssh/id_ed25519")]
    [InlineData("#000000", "c:/keys/id")]
    public void ValuesAtTheEdgeOfTheRules_SurviveWriteAndReload_Unchanged(string tabColor, string identityFile)
    {
        // A save rewrites the whole file, so a value the rules accept must come back the same and still
        // pass. Bug classes: '#' written unquoted (it starts a TOML comment), backslashes not escaped, a
        // colour or path normalised on the way out, or a non-default interval dropped.
        var original = ConfigParser.Parse(
            GlobalToml("mounted_probe_interval_seconds = 300\nmounted_deep_probe_interval_seconds = 900") + HostToml("nas"));
        var host = original.Hosts["nas"];
        original = original with
        {
            Hosts = new Dictionary<string, HostConfig>
            {
                ["nas"] = host with { IdentityFile = identityFile, Session = host.Session with { TabColor = tabColor } },
            },
        };
        AssertClean(ConfigValidator.Validate(original, _ => true));

        var reloaded = ConfigParser.Parse(HostConfigTomlWriter.Write(original));

        Assert.Equal(tabColor, reloaded.Hosts["nas"].Session.TabColor);
        Assert.Equal(identityFile, reloaded.Hosts["nas"].IdentityFile);
        Assert.Equal(300, reloaded.Global.MountedProbeIntervalSeconds);
        Assert.Equal(900, reloaded.Global.MountedDeepProbeIntervalSeconds);
        AssertClean(ConfigValidator.Validate(reloaded, _ => true));
    }

    // ===================================================================================
    // Defaults and the committed example
    // ===================================================================================

    [Fact]
    public void TheCommittedExample_PassesWithAllItsColoursAndAbsoluteKeyPaths()
    {
        // The example is what a new user copies. Bug class: a new rule that refuses it.
        var config = ConfigParser.Parse(File.ReadAllText(ExampleConfigPath()));
        var probe = new ExistenceProbe();

        AssertClean(ConfigValidator.Validate(config, probe.Exists));

        Assert.All(config.Hosts.Values, h => Assert.NotNull(h.Session.TabColor));
        Assert.Equal(config.Hosts.Count, probe.Calls.Count);
        Assert.All(probe.Calls, asked => Assert.True(Path.IsPathFullyQualified(asked), asked));
    }

    [Fact]
    public void ANewHostsDefaults_PassOnceTheBlanksAreFilledIn()
    {
        // Bug class: a default tab colour (or a blank one) that the new rule refuses, which would stop
        // every new host being saved. The four fields set here are the ones the defaults leave blank.
        var current = ConfigParser.Parse(HostToml("nas"));
        var defaults = NewHostDefaults.Create(current, "added");
        var added = defaults with
        {
            Mount = defaults.Mount with { RemotePath = "/srv/added" },
            Hostname = "added.example.internal",
            User = "deploy-user",
            IdentityFile = GoodKey,
        };

        AssertClean(ConfigValidator.Validate(
            current with { Hosts = new Dictionary<string, HostConfig>(current.Hosts) { ["added"] = added } }, _ => true));
    }

    private static string ExampleConfigPath()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "config", "hosts.example.toml");
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("config/hosts.example.toml was not found above the test output folder.");
    }

    // ===================================================================================
    // Reload: refused whole, last good config kept, and the corrected file applied
    // ===================================================================================

    private const string ReloadGlobal = "mounted_probe_interval_seconds = 120\nmounted_deep_probe_interval_seconds = 600";

    private static string LastGood() =>
        GlobalToml(ReloadGlobal) + HostToml("files", "persistent", "Q:", session: TabColorLine("#abc")) + HostToml("jump");

    /// <summary>Case name, then the text to find in <see cref="LastGood"/>, its replacement, and text
    /// the reported error must contain.</summary>
    public static TheoryData<string, string, string, string> InvalidEdits => new()
    {
        { "tab-colour", "'#abc'", "'red'", "hosts.files: session.tab_color" },
        { "shallow-interval", "mounted_probe_interval_seconds = 120", "mounted_probe_interval_seconds = 301", "global.mounted_probe_interval_seconds" },
        { "deep-interval", "mounted_deep_probe_interval_seconds = 600", "mounted_deep_probe_interval_seconds = 901", "global.mounted_deep_probe_interval_seconds" },
        { "relative-key", $"'{GoodKey}'", "'id_ed25519'", "hosts.jump: identity_file" },
        { "dollar-key", $"'{GoodKey}'", @"'C:\keys\$id'", "hosts.jump: identity_file" },
    };

    [Theory]
    [MemberData(nameof(InvalidEdits))]
    public void Reload_WithANewlyInvalidValue_KeepsTheLastGoodConfig_ThenAppliesTheCorrection(
        string name, string find, string replace, string expectedInError)
    {
        // The rejected file also renames the host, and nothing of it may be applied. Bug classes: a new
        // rule not reached on reload, a partly applied file, or a store that stops reloading after a refusal.
        var probe = new ExistenceProbe();
        var reader = new FakeConfigFileReader { Content = LastGood() };
        var watcher = new FakeConfigFileWatcher();
        var time = new FakeTimeProvider();
        var options = new HostConfigStoreOptions();
        using var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, probe.Exists, options);
        var lastGood = store.Current;
        var changes = 0;
        var failures = new List<ConfigReloadFailedEventArgs>();
        store.ConfigChanged += (_, _) => changes++;
        store.ConfigReloadFailed += (_, e) => failures.Add(e);

        var renamed = LastGood().Replace("Host jump", "Jump renamed", StringComparison.Ordinal);
        var invalid = renamed.Replace(find, replace, StringComparison.Ordinal);
        Assert.True(invalid != renamed, $"test setup: edit '{name}' did not apply");
        Reload(invalid);

        Assert.Same(lastGood, store.Current);
        Assert.Equal(0, changes);
        var failure = Assert.Single(failures);
        Assert.Equal(ConfigReloadFailureReason.ValidationFailed, failure.Reason);
        Assert.Contains(failure.Errors, e => e.Contains(expectedInError, StringComparison.Ordinal));
        Assert.DoesNotContain("id_ed25519", probe.Calls);

        Reload(renamed);

        Assert.Equal("Jump renamed", store.Current.Hosts["jump"].DisplayName);
        Assert.Equal(1, changes);
        Assert.Single(failures);

        void Reload(string text)
        {
            reader.Content = text;
            watcher.RaiseChanged();
            time.Advance(options.DebounceDelay);
        }
    }

    // ===================================================================================
    // The host form: a refused save lands on the right field and writes nothing
    // ===================================================================================

    [Theory]
    [InlineData("red", GoodKey, new[] { HostFormFieldId.TabColor })]
    [InlineData("#abcd", GoodKey, new[] { HostFormFieldId.TabColor })]
    [InlineData("#abc", "id_ed25519", new[] { HostFormFieldId.IdentityFile })]
    [InlineData("#abc", @"C:\keys\$id", new[] { HostFormFieldId.IdentityFile })]
    [InlineData("red", "id_ed25519", new[] { HostFormFieldId.IdentityFile, HostFormFieldId.TabColor })]
    [InlineData("red", @"$HOME\id", new[] { HostFormFieldId.IdentityFile, HostFormFieldId.IdentityFile, HostFormFieldId.TabColor })]
    public async Task SavingTheForm_WithARefusedValue_NamesTheField_AndLeavesTheFileAlone(
        string tabColor, string identityFile, HostFormFieldId[] expectedFields)
    {
        // Form, writer, validator and field mapper are the real ones, so the rule ids and the message
        // prefix must agree between them. Bug classes: a rule id the mapper does not know (shown as a
        // general error), a message without the host prefix (dropped from the form), or only the first
        // of two bad fields marked.
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, "hosts.toml");
        File.WriteAllText(path, LastGood());
        var probe = new ExistenceProbe();
        var reader = new FakeConfigFileReader { Source = () => File.ReadAllText(path) };
        using var store = HostConfigStore.Load(
            path, reader, new FakeConfigFileWatcher(), new FakeTimeProvider(), probe.Exists, new HostConfigStoreOptions());
        var controller = new HostEditorController(
            new HostConfigWriter(path, store, probe.Exists, new RecordingDelayTimeProvider()), store);

        var form = HostEditorController.CreateEditForm(store.Current.Hosts["files"]);
        form.TabColor = tabColor;
        form.IdentityFile = identityFile;
        var result = await controller.SaveAsync(form);

        Assert.False(result.Succeeded);
        Assert.Equal(expectedFields.Order(), result.FieldErrors.Select(e => e.Field).Order());
        Assert.All(result.FieldErrors, e => Assert.Contains(e.Message, result.GeneralError, StringComparison.Ordinal));
        Assert.Equal(LastGood(), File.ReadAllText(path));
        Assert.DoesNotContain("id_ed25519", probe.Calls);
    }

    [Fact]
    public void AnotherHostsRefusedColour_IsNotShownOnThisHostsForm()
    {
        // The refused value is quoted in the message, and the mapper also reads host names from a
        // trailing "(a, b)" list. Bug class: a value containing this host's name marking its form.
        var result = Validate(HostToml("nas") + HostToml("other", session: TabColorLine("(nas)")));

        AssertRules(result, TabColorRule);
        Assert.Empty(HostValidationFieldMapper.Map(result.Errors, "nas"));
        Assert.Equal(HostFormFieldId.TabColor, Assert.Single(HostValidationFieldMapper.Map(result.Errors, "other")).Field);
    }
}
