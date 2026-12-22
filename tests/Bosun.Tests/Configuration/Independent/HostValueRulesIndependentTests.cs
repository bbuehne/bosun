using Bosun.Configuration;
using Bosun.Tests.Configuration.Fakes;

namespace Bosun.Tests.Configuration.Independent;

/// <summary>
/// Independent test-author pass for bs-6fj: host values that reach the <c>ssh</c> command line are
/// validated at load and rejected, never escaped (docs/CONFIG-SCHEMA.md, the five rules
/// <c>invalid-hostname</c>, <c>invalid-user</c>, <c>invalid-port</c>, <c>invalid-tmux-session</c>,
/// <c>invalid-identity-file-characters</c>). Written from the specification, not from the
/// implementer's tests.
/// </summary>
/// <remarks>
/// <para>
/// Every reject case asserts that the config produces exactly ONE error carrying the expected rule
/// id. The baseline hosts are proven clean first, so a lone error can only come from the value
/// under test; that also catches a violation reported under the wrong rule id.
/// </para>
/// <para>
/// Hostile values are keyed by a readable name and the theory parameter is the name, not the value:
/// test runners mishandle NUL and line separators in test display names.
/// </para>
/// <para>
/// No real files: the identity-file existence check is always a fake. The store tests use
/// <see cref="FakeConfigFileReader"/>, <see cref="FakeConfigFileWatcher"/> and
/// <see cref="FakeTimeProvider"/>.
/// </para>
/// </remarks>
public sealed class HostValueRulesIndependentTests
{
    private const string InvalidHostname = "invalid-hostname";
    private const string InvalidUser = "invalid-user";
    private const string InvalidPort = "invalid-port";
    private const string InvalidTmuxSession = "invalid-tmux-session";
    private const string InvalidIdentityFileCharacters = "invalid-identity-file-characters";
    private const string TmuxRequiresSession = "tmux-requires-session";
    private const string IdentityFileNotFound = "identity-file-not-found";

    private static readonly Func<string, bool> AlwaysExists = _ => true;
    private static readonly Func<string, bool> NeverExists = _ => false;

    // ===================================================================================
    // Builders
    // ===================================================================================

    /// <summary>A mount-mode "none" host with realistic, valid values in every ssh field.</summary>
    private static HostConfig ValidHost(string key = "nas") => new()
    {
        Key = key,
        DisplayName = "Host " + key,
        Hostname = "nas.example.internal",
        Port = 22,
        User = "deploy-user",
        IdentityFile = "~/.ssh/id_ed25519",
        Mount = new MountConfig { Mode = MountMode.None },
        Session = new SessionConfig(),
        Probe = new ProbeConfig { IntervalSeconds = 0, DeepProbe = false },
    };

    /// <summary>A persistent-mount host, so the rules can be shown to apply whatever the mode.</summary>
    private static HostConfig ValidPersistentHost(string key = "files") => ValidHost(key) with
    {
        Mount = new MountConfig
        {
            Mode = MountMode.Persistent,
            Drive = "N:",
            RemotePath = "/srv/share",
            VfsCacheMode = "writes",
            NetworkMode = true,
            IdleUnmountSeconds = 0,
        },
        Probe = new ProbeConfig { IntervalSeconds = 60, DeepProbe = true },
    };

    private static BosunConfig ConfigOf(params HostConfig[] hosts) => new()
    {
        Global = new GlobalConfig(),
        Hosts = hosts.ToDictionary(h => h.Key, h => h),
    };

    private static ConfigValidationResult Validate(HostConfig host, Func<string, bool>? exists = null) =>
        ConfigValidator.Validate(ConfigOf(host), exists ?? AlwaysExists);

    private static string Describe(ConfigValidationResult result) =>
        result.IsValid ? "(no errors)" : string.Join(" | ", result.Errors.Select(e => $"{e.Rule}: {e.Message}"));

    private static void AssertSingleRule(ConfigValidationResult result, string expectedRule)
    {
        Assert.False(result.IsValid, $"expected {expectedRule}, but the config was accepted");
        var error = Assert.Single(result.Errors);
        Assert.True(expectedRule == error.Rule, $"expected only {expectedRule}; got {Describe(result)}");
    }

    private static void AssertClean(ConfigValidationResult result) =>
        Assert.True(result.IsValid, Describe(result));

    // ===================================================================================
    // Baselines: if these fail, every reject test below is meaningless
    // ===================================================================================

    [Fact]
    public void Baseline_NoneModeHost_IsValid()
    {
        // Bug class: a baseline that is itself invalid would let "exactly one error" pass for the
        // wrong reason, or make every reject test fail with noise.
        AssertClean(Validate(ValidHost()));
    }

    [Fact]
    public void Baseline_PersistentHost_IsValid()
    {
        AssertClean(Validate(ValidPersistentHost()));
    }

    // ===================================================================================
    // invalid-hostname
    // ===================================================================================

    private static readonly string Label63 = new('a', 63);
    private static readonly string Label64 = new('a', 64);

    // 63 + 1 + 63 + 1 + 63 + 1 + 61 = 253 characters, every label within 63.
    private static readonly string Total253 = $"{Label63}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 61)}";

    // Same shape with a 62-character last label: 254 characters, every label still within 63, so
    // only the total-length rule can reject it.
    private static readonly string Total254 = $"{Label63}.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 62)}";

    private static readonly Dictionary<string, string> GoodHostnames = new()
    {
        ["single-label-alias"] = "nas",
        ["localhost"] = "localhost",
        ["fqdn"] = "nas.example.internal",
        ["mixed-case"] = "NAS.Example.Internal",
        ["hyphen-and-digits"] = "jump-01.example.com",
        ["punycode-label"] = "xn--bcher-kva.example",
        ["leading-digit-label"] = "123.example.com",
        ["one-char"] = "a",
        ["label-exactly-63"] = Label63 + ".example.com",
        ["total-exactly-253"] = Total253,
        ["ipv4"] = "192.0.2.10",
        ["ipv6-compressed"] = "2001:db8::1",
        ["ipv6-loopback"] = "::1",
        ["ipv6-v4-mapped"] = "::ffff:192.0.2.1",
        ["ipv6-full-uppercase"] = "2001:DB8:0:0:0:0:0:1",
        ["ipv6-link-local-no-zone"] = "fe80::1",
        ["ipv6-mixed"] = "2001:db8:85a3::8a2e:370:7334",
    };

    public static TheoryData<string> GoodHostnameCases => new(GoodHostnames.Keys);

    [Theory]
    [MemberData(nameof(GoodHostnameCases))]
    public void Hostname_Legitimate_IsAccepted(string name)
    {
        // Bug class: an over-strict allow-list that rejects single-label aliases, 63/253 boundary
        // values, uppercase, or an unbracketed IPv6 literal -- all explicitly allowed by the spec.
        AssertClean(Validate(ValidHost() with { Hostname = GoodHostnames[name] }));
    }

    private static Dictionary<string, string> BuildBadHostnames()
    {
        var d = new Dictionary<string, string>
        {
            ["empty"] = "",
            ["space-only"] = " ",
            ["leading-hyphen-option"] = "-oProxyCommand=calc",
            ["leading-hyphen"] = "-nas",
            ["leading-hyphen-inner-label"] = "nas.-bad.example",
            ["trailing-hyphen-inner-label"] = "nas-.example",
            ["trailing-hyphen-last-label"] = "nas.example-",
            ["label-64"] = Label64 + ".example.com",
            ["single-label-64"] = Label64,
            ["total-254"] = Total254,
            ["empty-middle-label"] = "nas..example",
            ["leading-dot"] = ".nas.example",
            ["trailing-dot"] = "nas.example.internal.",
            ["dot-only"] = ".",
            ["underscore"] = "my_nas.example.internal",
            ["underscore-leading"] = "_ssh.example.internal",
            ["inner-space"] = "nas example",
            ["trailing-space"] = "nas.example.internal ",
            ["leading-space"] = " nas.example.internal",
            ["tab"] = "nas\t.example",
            ["trailing-lf"] = "nas.example.internal\n",
            ["trailing-crlf"] = "nas.example.internal\r\n",
            ["trailing-cr"] = "nas.example.internal\r",
            ["leading-lf"] = "\nnas.example.internal",
            ["embedded-lf"] = "nas\nexample.internal",
            ["embedded-nul"] = "nas\0.example.internal",
            ["trailing-nul"] = "nas.example.internal\0",
            ["user-at-host"] = "someone@nas.example.internal",
            ["host-colon-port"] = "nas.example.internal:22",
            ["ipv4-colon-port"] = "192.0.2.10:22",
            ["ipv4-trailing-lf"] = "192.0.2.10\n",

            // Non-ASCII look-alikes. Each defeats a check written with char.IsLetterOrDigit,
            // Regex \w or \d, or [a-z] under RegexOptions.IgnoreCase.
            ["idn-umlaut"] = "b\u00FCcher.example",
            ["fullwidth-letters"] = "\uFF4E\uFF41\uFF53",
            ["fullwidth-digits"] = "\uFF11\uFF19\uFF12.\uFF10.\uFF12.\uFF11",
            ["arabic-indic-digit"] = "nas\u0661",
            ["cyrillic-a"] = "n\u0430s",
            ["kelvin-sign"] = "\u212Aelvin.example",
            ["dotless-i"] = "\u0131nternal.example",
            ["long-s"] = "na\u017F.example",
            ["superscript-two"] = "nas\u00B2.example",
            ["fullwidth-hyphen"] = "nas\uFF0Dbox",
            ["en-dash"] = "nas\u2013box",
            ["nbsp"] = "nas\u00A0example",
            ["line-separator"] = "nas\u2028example",
            ["ideographic-space"] = "nas\u3000example",
            ["zero-width-space"] = "nas\u200B.example",
            ["bom-prefix"] = "\uFEFFnas.example",
            ["soft-hyphen"] = "nas\u00ADbox",

            // IPv6 that is not an unbracketed, zone-free literal.
            ["ipv6-bracketed"] = "[2001:db8::1]",
            ["ipv6-bracketed-loopback"] = "[::1]",
            ["ipv6-bracketed-with-port"] = "[::1]:22",
            ["ipv6-zone-name"] = "fe80::1%eth0",
            ["ipv6-zone-number"] = "fe80::1%3",
            ["ipv6-triple-colon"] = "2001:db8:::1",
            ["ipv6-nine-groups"] = "1:2:3:4:5:6:7:8:9",
            ["ipv6-bad-hex"] = "2001:db8::g",
            ["ipv6-colons-only"] = ":::",
            ["ipv6-prefix-length"] = "2001:db8::1/64",
            ["ipv6-trailing-space"] = "2001:db8::1 ",
            ["ipv6-trailing-lf"] = "2001:db8::1\n",
            ["ipv6-bad-embedded-v4"] = "::ffff:192.0.2.256",
        };

        // Shell and ssh metacharacters, each placed mid-value.
        foreach (var c in "&|<>^()\"%!;,'`/\\*?=$#[]{}+~")
        {
            d[$"metachar-U+{(int)c:X4}"] = $"nas{c}box.example";
        }

        return d;
    }

    private static readonly Dictionary<string, string> BadHostnames = BuildBadHostnames();

    public static TheoryData<string> BadHostnameCases => new(BadHostnames.Keys);

    [Theory]
    [MemberData(nameof(BadHostnameCases))]
    public void Hostname_OutsideAllowList_IsRejectedAsInvalidHostname(string name)
    {
        // Bug classes: a regex anchored with $ (which matches before a trailing \n), Unicode-aware
        // character classes, a missing per-label length or total-length check, IPAddress.TryParse
        // accepting brackets, ports or zone ids, and any metacharacter that cmd.exe or ssh would act
        // on reaching the command line.
        AssertSingleRule(Validate(ValidHost() with { Hostname = BadHostnames[name] }), InvalidHostname);
    }

    // ===================================================================================
    // invalid-user
    // ===================================================================================

    private static readonly Dictionary<string, string> GoodUsers = new()
    {
        ["hyphenated"] = "deploy-user",
        ["root"] = "root",
        ["underscore"] = "svc_backup",
        ["leading-underscore"] = "_svc",
        ["dotted"] = "first.last",
        ["digits"] = "user01",
        ["leading-digit"] = "9lives",
        ["one-char"] = "a",
        ["uppercase"] = "DEPLOY",
        ["trailing-hyphen"] = "deploy-",
    };

    public static TheoryData<string> GoodUserCases => new(GoodUsers.Keys);

    [Theory]
    [MemberData(nameof(GoodUserCases))]
    public void User_Legitimate_IsAccepted(string name)
    {
        // Bug class: forbidding '-' anywhere (only a LEADING '-' is forbidden), or rejecting '.',
        // '_' or digits, all inside [A-Za-z0-9._-].
        AssertClean(Validate(ValidHost() with { User = GoodUsers[name] }));
    }

    /// <summary>Values that must fail both the user rule and the tmux-session rule: the two share
    /// the character set [A-Za-z0-9._-] and the no-leading-'-' rule.</summary>
    private static Dictionary<string, string> BuildBadNameTokens()
    {
        var d = new Dictionary<string, string>
        {
            ["space-only"] = " ",
            ["leading-hyphen"] = "-root",
            ["leading-hyphen-option"] = "-oProxyCommand=calc",
            ["hyphen-only"] = "-",
            ["user-at-domain"] = "someone@example.com",
            ["domain-backslash-user"] = "EXAMPLE\\someone",
            ["inner-space"] = "deploy user",
            ["trailing-space"] = "deploy ",
            ["tab"] = "deploy\tuser",
            ["trailing-lf"] = "deploy\n",
            ["trailing-crlf"] = "deploy\r\n",
            ["trailing-cr"] = "deploy\r",
            ["leading-lf"] = "\ndeploy",
            ["embedded-nul"] = "dep\0loy",
            ["trailing-nul"] = "deploy\0",
            ["escape"] = "deploy\u001B",
            ["umlaut"] = "j\u00F6rg",
            ["kelvin-sign"] = "\u212Aelvin",
            ["cyrillic-u"] = "deplo\u0443",
            ["fullwidth"] = "\uFF44\uFF45\uFF50",
            ["arabic-indic-digit"] = "user\u0661",
            ["nbsp"] = "deploy\u00A0",
            ["line-separator"] = "deploy\u2028",
            ["zero-width-space"] = "deploy\u200B",
        };

        foreach (var c in "&|<>^()\"%!;,'`/\\*?=$#[]{}+~:@")
        {
            d[$"metachar-U+{(int)c:X4}"] = $"dep{c}loy";
        }

        return d;
    }

    private static readonly Dictionary<string, string> BadNameTokens = BuildBadNameTokens();

    public static TheoryData<string> BadNameTokenCases => new(BadNameTokens.Keys);

    [Fact]
    public void User_Empty_IsRejectedAsInvalidUser()
    {
        // Bug class: "non-empty" forgotten, producing "ssh ... -- @host" (ssh would fall back to the
        // local username, silently connecting as someone else).
        AssertSingleRule(Validate(ValidHost() with { User = "" }), InvalidUser);
    }

    [Theory]
    [MemberData(nameof(BadNameTokenCases))]
    public void User_OutsideAllowList_IsRejectedAsInvalidUser(string name)
    {
        // Bug classes: a leading '-' read by ssh as an option; '@' or '\' changing where ssh
        // splits user from host; cmd.exe metacharacters running commands in the reconnect loop;
        // Unicode-aware character classes; a $-anchored regex passing a trailing newline.
        AssertSingleRule(Validate(ValidHost() with { User = BadNameTokens[name] }), InvalidUser);
    }

    // ===================================================================================
    // invalid-port
    // ===================================================================================

    [Theory]
    [InlineData(1)]
    [InlineData(22)]
    [InlineData(2222)]
    [InlineData(65535)]
    public void Port_InRange_IsAccepted(int port)
    {
        // Bug class: an off-by-one at either end of 1-65535.
        AssertClean(Validate(ValidHost() with { Port = port }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(100000)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void Port_OutOfRange_IsRejectedAsInvalidPort(int port)
    {
        // Bug class: an off-by-one at either end, or a negative port reaching "-p -1", which ssh
        // could read as the option "-1".
        AssertSingleRule(Validate(ValidHost() with { Port = port }), InvalidPort);
    }

    // ===================================================================================
    // invalid-tmux-session
    // ===================================================================================

    [Theory]
    [InlineData("main")]
    [InlineData("work")]
    [InlineData("dev-1")]
    [InlineData("my_session")]
    [InlineData("v1.2")]
    public void TmuxSession_Legitimate_WithTmuxOn_IsAccepted(string session)
    {
        AssertClean(Validate(ValidHost() with { Session = new SessionConfig { Tmux = true, TmuxSession = session } }));
    }

    [Theory]
    [MemberData(nameof(BadNameTokenCases))]
    public void TmuxSession_OutsideAllowList_WithTmuxOn_IsRejectedAsInvalidTmuxSession(string name)
    {
        // Bug class: a space adding remote words, a leading '-' read by tmux as an option, or a
        // metacharacter acting in the cmd.exe reconnect loop.
        var session = new SessionConfig { Tmux = true, TmuxSession = BadNameTokens[name] };
        var result = Validate(ValidHost() with { Session = session });

        // The whitespace-only case is the one place the spec leaves room for a second reading
        // (see the report): it may be treated as empty and reported as tmux-requires-session.
        // Either way it must not load.
        if (name == "space-only")
        {
            Assert.False(result.IsValid, "a whitespace-only tmux_session with tmux = true was accepted");
            return;
        }

        AssertSingleRule(result, InvalidTmuxSession);
    }

    [Theory]
    [MemberData(nameof(BadNameTokenCases))]
    public void TmuxSession_OutsideAllowList_WithTmuxOff_IsStillRejected(string name)
    {
        // Spec: checked "when a value is given (whatever session.tmux says)". Bug class: the check
        // is gated on Tmux = true, so a hostile value lies dormant and becomes live the moment the
        // user flips tmux on in the editor.
        if (name == "space-only")
        {
            // Whitespace-only with tmux off is a spec gap (empty or a value?); not asserted here.
            return;
        }

        var session = new SessionConfig { Tmux = false, TmuxSession = BadNameTokens[name] };
        AssertSingleRule(Validate(ValidHost() with { Session = session }), InvalidTmuxSession);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TmuxSession_EmptyOrAbsent_WithTmuxOff_IsAccepted(string? session)
    {
        // Bug class: the new rule fires on an absent value (it is "not this rule's business").
        AssertClean(Validate(ValidHost() with { Session = new SessionConfig { Tmux = false, TmuxSession = session } }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TmuxSession_EmptyOrAbsent_WithTmuxOn_IsOnlyTmuxRequiresSession(string? session)
    {
        // Bug class: an empty value double-reported, or reported under the new rule instead of the
        // existing tmux-requires-session.
        var result = Validate(ValidHost() with { Session = new SessionConfig { Tmux = true, TmuxSession = session } });
        AssertSingleRule(result, TmuxRequiresSession);
    }

    // ===================================================================================
    // invalid-identity-file-characters
    // ===================================================================================

    private static readonly Dictionary<string, string> GoodIdentityFiles = new()
    {
        ["tilde"] = "~/.ssh/id_ed25519",
        ["windows-absolute"] = @"C:\Users\someone\.ssh\id_ed25519",
        ["space"] = @"C:\Users\some one\.ssh\id_ed25519",
        ["non-ascii"] = "C:\\Users\\J\u00FCrgen\\.ssh\\id_ed25519",
        ["parentheses"] = @"D:\keys\work (old)\id_rsa",
        ["ampersand"] = @"D:\keys\R&D\id_ed25519",
        ["caret"] = @"D:\keys\^top\id_ed25519",
        ["single-quote"] = @"D:\keys\it's\id_ed25519",
        // A UNC key path used to be listed here. bs-1jg (maintainer decision 2026-12-03) now rejects
        // UNC paths under their own rule, identity-file-network-path; the tests for that are in
        // ConfigValidatorBoundsTests. The character rule still has no quarrel with backslashes.
        ["forward-slashes"] = "C:/Users/someone/.ssh/id_ed25519",
    };

    public static TheoryData<string> GoodIdentityFileCases => new(GoodIdentityFiles.Keys);

    [Theory]
    [MemberData(nameof(GoodIdentityFileCases))]
    public void IdentityFile_Legitimate_IsAccepted(string name)
    {
        // Spec: the rule rejects only '"', '%', '!' and control characters. Bug class: the rule
        // reuses a hostname- or user-style allow-list and rejects real Windows key paths with
        // spaces, parentheses or non-ASCII names. These characters are inside the double quotes in
        // both the direct and the cmd.exe-wrapped command line.
        AssertClean(Validate(ValidHost() with { IdentityFile = GoodIdentityFiles[name] }));
    }

    private static readonly Dictionary<string, string> BadIdentityFiles = new()
    {
        ["double-quote-inside"] = "C:\\keys\\\"id\"",
        ["double-quote-breakout"] = "~/.ssh/id_ed25519\" & calc & \"",
        ["double-quote-trailing"] = "~/.ssh/id_ed25519\"",
        ["percent-variable"] = @"C:\keys\%USERPROFILE%\id_ed25519", // bs-98hb: a leading %VAR% is also "not absolute"; keep this one rule
        ["percent-lone"] = @"C:\keys\100%\id",
        ["percent-for-variable"] = @"C:\keys\%n\id",
        ["bang"] = @"C:\keys\wow!\id",
        ["bang-delayed-expansion"] = @"C:\keys\!errorlevel!\id",
        ["trailing-lf"] = "~/.ssh/id_ed25519\n",
        ["trailing-crlf"] = "~/.ssh/id_ed25519\r\n",
        ["trailing-cr"] = "~/.ssh/id_ed25519\r",
        ["lf-inside"] = "~/.ssh/\nid_ed25519", // bs-98hb: a LEADING newline would also be "not absolute"
        ["tab"] = "~/.ssh/id\ted25519",
        ["nul"] = "~/.ssh/id\0ed25519",
        ["escape"] = "~/.ssh/id_ed25519\u001B",
        ["bell"] = "~/.ssh/id_ed25519\u0007",
        ["delete"] = "~/.ssh/id_ed25519\u007F",
        ["c1-next-line"] = "~/.ssh/id_ed25519\u0085",
        ["c1-csi"] = "~/.ssh/id_ed25519\u009B",
    };

    public static TheoryData<string> BadIdentityFileCases => new(BadIdentityFiles.Keys);

    [Theory]
    [MemberData(nameof(BadIdentityFileCases))]
    public void IdentityFile_ForbiddenCharacter_IsRejected(string name)
    {
        // Bug classes: '"' closing the quotes around -i's value; '%' expanded by cmd.exe (including
        // the loop's own %n); '!' expanded under /v:on; a control character (including DEL and the
        // C1 range, which are control characters too) splitting or corrupting the line.
        AssertSingleRule(Validate(ValidHost() with { IdentityFile = BadIdentityFiles[name] }), InvalidIdentityFileCharacters);
    }

    [Fact]
    public void IdentityFile_ForbiddenCharacterAndMissing_ReportsBothRules()
    {
        // Spec: "This rule is separate from identity-file-not-found; a path can trip both."
        // Bug class: one rule short-circuits the other (an else-if, or an early return).
        var result = Validate(ValidHost() with { IdentityFile = @"C:\keys\wow!\id" }, NeverExists);

        var rules = result.Errors.Select(e => e.Rule).ToHashSet();
        Assert.True(rules.SetEquals([InvalidIdentityFileCharacters, IdentityFileNotFound]), Describe(result));
    }

    // ===================================================================================
    // Several violations at once: all are reported
    // ===================================================================================

    [Fact]
    public void OneHost_ViolatingAllFiveRules_ReportsAllFive()
    {
        // Project rule: "A config violating two rules must report both." Bug class: an early
        // return after the first host-value violation.
        var host = ValidHost() with
        {
            Hostname = "nas example",
            User = "-root",
            Port = 0,
            IdentityFile = @"C:\keys\%USERPROFILE%\id_ed25519",
            Session = new SessionConfig { Tmux = true, TmuxSession = "a b" },
        };

        var result = Validate(host);

        var rules = result.Errors.Select(e => e.Rule).ToList();
        Assert.True(
            rules.Order().SequenceEqual(new[] { InvalidHostname, InvalidUser, InvalidPort, InvalidTmuxSession, InvalidIdentityFileCharacters }.Order()),
            Describe(result));
    }

    [Fact]
    public void TwoHosts_EachWithADifferentViolation_ReportsBoth()
    {
        // Bug class: validation stops after the first host with an error.
        var first = ValidHost("alpha") with { User = "someone@example.com" };
        var second = ValidHost("beta") with { Hostname = "beta.example.internal\n" };

        var result = ConfigValidator.Validate(ConfigOf(first, second), AlwaysExists);

        var rules = result.Errors.Select(e => e.Rule).Order().ToList();
        Assert.True(rules.SequenceEqual(new[] { InvalidHostname, InvalidUser }.Order()), Describe(result));
    }

    [Fact]
    public void TwoHosts_WithTheSameViolation_ReportEachHost()
    {
        // Bug class: errors de-duplicated by rule id, so the second offending host is hidden and
        // only surfaces after the user fixes the first.
        var first = ValidHost("alpha") with { Hostname = "[2001:db8::1]" };
        var second = ValidHost("beta") with { Hostname = "fe80::1%eth0" };

        var result = ConfigValidator.Validate(ConfigOf(first, second), AlwaysExists);

        Assert.Equal(2, result.Errors.Count(e => e.Rule == InvalidHostname));
        Assert.Equal(2, result.Errors.Count);
    }

    // ===================================================================================
    // The rules apply whatever mount.mode is
    // ===================================================================================

    public static TheoryData<string> RuleCases => new()
    {
        InvalidHostname, InvalidUser, InvalidPort, InvalidTmuxSession, InvalidIdentityFileCharacters,
    };

    private static HostConfig Break(HostConfig host, string rule) => rule switch
    {
        InvalidHostname => host with { Hostname = "-oProxyCommand=calc" },
        InvalidUser => host with { User = "-oProxyCommand=calc" },
        InvalidPort => host with { Port = 65536 },
        InvalidTmuxSession => host with { Session = host.Session with { TmuxSession = "x;calc" } },
        InvalidIdentityFileCharacters => host with { IdentityFile = "~/.ssh/id\" & calc & \"" },
        _ => throw new ArgumentOutOfRangeException(nameof(rule)),
    };

    [Theory]
    [MemberData(nameof(RuleCases))]
    public void Rule_AppliesToPersistentHosts(string rule)
    {
        // Spec: "all of them apply to every host, whatever its mount.mode". Bug class: the checks
        // placed inside a mode-specific branch.
        AssertSingleRule(Validate(Break(ValidPersistentHost(), rule)), rule);
    }

    [Theory]
    [MemberData(nameof(RuleCases))]
    public void Rule_AppliesToOnDemandHosts(string rule)
    {
        var host = ValidPersistentHost() with
        {
            Mount = ValidPersistentHost().Mount with { Mode = MountMode.OnDemand, IdleUnmountSeconds = 600 },
            Probe = new ProbeConfig { IntervalSeconds = 0, DeepProbe = true },
        };
        AssertClean(Validate(host));

        AssertSingleRule(Validate(Break(host, rule)), rule);
    }

    [Theory]
    [MemberData(nameof(RuleCases))]
    public void Rule_AppliesToTerminalOnlyHosts(string rule)
    {
        // mode = "none" hosts still get a Terminal profile, so their values still reach ssh.
        AssertSingleRule(Validate(Break(ValidHost(), rule)), rule);
    }

    // ===================================================================================
    // End to end through the store: a hostile value rejects the whole config, previous kept
    // ===================================================================================

    private const string ValidToml = """
        [hosts.nas]
        display_name  = "NAS"
        hostname      = "nas.example.internal"
        port          = 2222
        user          = "deploy-user"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.nas.mount]
          mode = "none"

          [hosts.nas.session]
          tmux         = true
          tmux_session = "work"

          [hosts.nas.probe]
          interval_seconds = 0
          deep_probe       = false

        [hosts.jump]
        display_name  = "Jump"
        hostname      = "jump.example.com"
        port          = 22
        user          = "deploy-user"
        identity_file = "~/.ssh/id_ed25519"

          [hosts.jump.mount]
          mode = "none"

          [hosts.jump.probe]
          interval_seconds = 0
          deep_probe       = false
        """;

    private const string NasIdentityLine = "port          = 2222\nuser          = \"deploy-user\"\nidentity_file = \"~/.ssh/id_ed25519\"";

    /// <summary>Each entry is a single textual substitution into <see cref="ValidToml"/>. The TOML
    /// basic-string escapes (\n, \u0000) are real control characters after parsing, which proves the
    /// rule runs on what the parser produced rather than on the raw file text.</summary>
    public static TheoryData<string, string, string> HostileTomlEdits => new()
    {
        { "hostname-ampersand", "hostname      = \"nas.example.internal\"", "hostname      = \"nas.example.internal & calc\"" },
        { "hostname-trailing-newline-escape", "hostname      = \"nas.example.internal\"", "hostname      = \"nas.example.internal\\n\"" },
        { "hostname-bracketed-ipv6", "hostname      = \"nas.example.internal\"", "hostname      = \"[2001:db8::1]\"" },
        { "user-leading-hyphen", "port          = 2222\nuser          = \"deploy-user\"", "port          = 2222\nuser          = \"-oProxyCommand=calc\"" },
        { "port-zero", "port          = 2222", "port          = 0" },
        { "port-too-high", "port          = 2222", "port          = 65536" },
        { "tmux-session-space", "tmux_session = \"work\"", "tmux_session = \"work evil\"" },
        { "identity-bang", NasIdentityLine, "port          = 2222\nuser          = \"deploy-user\"\nidentity_file = 'C:\\keys\\wow!\\id'" },
        { "identity-nul-escape", NasIdentityLine, "port          = 2222\nuser          = \"deploy-user\"\nidentity_file = \"~/.ssh/id\\u0000ed25519\"" },
    };

    [Theory]
    [MemberData(nameof(HostileTomlEdits))]
    public void Reload_WithAHostileHostValue_IsRejected_AndThePreviousConfigIsKept(string name, string find, string replace)
    {
        // Spec: reject the whole config, keep the previous one, surface the error. Bug class: the
        // new rules exist in the validator but the reload path does not reach them, or a partial
        // config (the untouched host) is adopted.
        var edited = ValidToml.ReplaceLineEndings("\n").Replace(find, replace, StringComparison.Ordinal);
        Assert.True(edited != ValidToml.ReplaceLineEndings("\n"), $"test setup: edit '{name}' did not apply");

        using var harness = StoreHarness.Load(ValidToml);
        var before = harness.Store.Current;
        var failures = new List<ConfigReloadFailedEventArgs>();
        harness.Store.ConfigReloadFailed += (_, e) => failures.Add(e);

        harness.Reload(edited);

        Assert.Same(before, harness.Store.Current);
        var failure = Assert.Single(failures);
        Assert.Equal(ConfigReloadFailureReason.ValidationFailed, failure.Reason);
        Assert.NotEmpty(failure.Errors);
        Assert.Equal("nas.example.internal", harness.Store.Current.Hosts["nas"].Hostname);
        Assert.Equal(2222, harness.Store.Current.Hosts["nas"].Port);
    }

    [Fact]
    public void Load_TheValidToml_IsAccepted()
    {
        // Guards the theory above: if the starting config were itself invalid, "previous kept"
        // would be untestable.
        var config = ConfigParser.Parse(ValidToml);
        AssertClean(ConfigValidator.Validate(config, AlwaysExists));
    }

    private sealed class StoreHarness : IDisposable
    {
        private StoreHarness(HostConfigStore store, FakeConfigFileReader reader, FakeConfigFileWatcher watcher, FakeTimeProvider time, HostConfigStoreOptions options)
        {
            Store = store;
            Reader = reader;
            Watcher = watcher;
            Time = time;
            Options = options;
        }

        public HostConfigStore Store { get; }
        public FakeConfigFileReader Reader { get; }
        public FakeConfigFileWatcher Watcher { get; }
        public FakeTimeProvider Time { get; }
        public HostConfigStoreOptions Options { get; }

        public static StoreHarness Load(string initialText)
        {
            var reader = new FakeConfigFileReader { Content = initialText };
            var watcher = new FakeConfigFileWatcher();
            var time = new FakeTimeProvider();
            var options = new HostConfigStoreOptions();
            var store = HostConfigStore.Load("hosts.toml", reader, watcher, time, AlwaysExists, options);
            return new StoreHarness(store, reader, watcher, time, options);
        }

        public void Reload(string newText)
        {
            Reader.Content = newText;
            Watcher.RaiseChanged();
            Time.Advance(Options.DebounceDelay);
        }

        public void Dispose() => Store.Dispose();
    }
}
