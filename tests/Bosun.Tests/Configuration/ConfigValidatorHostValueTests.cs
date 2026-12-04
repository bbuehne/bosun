using Bosun.Configuration;
using Bosun.Tests.Terminal.Support;

namespace Bosun.Tests.Configuration;

/// <summary>
/// bs-6fj: the character and range rules for the host values that reach the ssh command line
/// (<c>hostname</c>, <c>user</c>, <c>port</c>, <c>session.tmux_session</c>, <c>identity_file</c>).
/// Each rule has its own id, so each test asserts the id, not just "some error". The identity-file
/// existence check is always injected as "exists" so a rejection can only come from the rule under
/// test. Values use example.com and the documentation ranges 192.0.2.0/24 and 2001:db8::/32.
/// </summary>
public sealed class ConfigValidatorHostValueTests
{
    private static readonly Func<string, bool> AlwaysExists = _ => true;

    // -- hostname ------------------------------------------------------------------------------

    [Theory]
    [InlineData("nas")] // a single-label alias, as in ssh_config
    [InlineData("a")]
    [InlineData("example.com")]
    [InlineData("EXAMPLE.Com")]
    [InlineData("prod-web.example.internal")]
    [InlineData("a-b.c-d.example.com")]
    [InlineData("0day.example.com")]
    [InlineData("192.0.2.10")]
    [InlineData("2001:db8::1")]
    [InlineData("2001:DB8:0:0:0:0:0:1")]
    [InlineData("::1")]
    [InlineData("::ffff:192.0.2.1")]
    public void Hostname_AcceptedForms_Pass(string hostname)
    {
        var result = Validate(h => h with { Hostname = hostname });

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    public void Hostname_LabelOf63Characters_Passes_And64Fails()
    {
        Assert.True(Validate(h => h with { Hostname = new string('a', 63) + ".example.com" }).IsValid);

        AssertSingleRule("invalid-hostname", Validate(h => h with { Hostname = new string('a', 64) + ".example.com" }));
    }

    [Fact]
    public void Hostname_Of253Characters_Passes_And254Fails()
    {
        // 63 + 1 + 63 + 1 + 63 + 1 + 61 = 253 characters.
        var name253 = string.Join('.', new string('a', 63), new string('b', 63), new string('c', 63), new string('d', 61));
        Assert.Equal(253, name253.Length);

        Assert.True(Validate(h => h with { Hostname = name253 }).IsValid);
        AssertSingleRule("invalid-hostname", Validate(h => h with { Hostname = name253 + "d" }));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-oProxyCommand=calc")] // read by ssh as an option without "--"
    [InlineData("-host")]
    [InlineData("-")]
    [InlineData("host-")]
    [InlineData("a.-b.example.com")]
    [InlineData("a-.b.example.com")]
    [InlineData("a..example.com")]
    [InlineData(".example.com")]
    [InlineData("example.com.")] // a trailing dot is not accepted (documented)
    [InlineData("a_b.example.com")] // '_' is not in RFC 1123 labels (documented)
    [InlineData("a&calc")]
    [InlineData("x|y")]
    [InlineData("a\"b")]
    [InlineData("%PATH%")]
    [InlineData("a!b")]
    [InlineData("a b")]
    [InlineData("a)b")]
    [InlineData("a\nb")]
    [InlineData("a\r\nb")]
    [InlineData("example.com\n")] // $ would let a trailing newline through; \z does not
    [InlineData("a\tb")]
    [InlineData("a^b")]
    [InlineData("a;b")]
    [InlineData("user@example.com")]
    [InlineData("m\u00fcnchen.example")] // non-ASCII letters are not accepted
    [InlineData("[2001:db8::1]")] // bracketed IPv6 is not accepted (documented)
    [InlineData("2001:db8::1%eth0")] // zone id contains '%'
    [InlineData("2001:db8::zz")]
    [InlineData("1:2:3")]
    [InlineData("2001:db8::1\n")]
    [InlineData(":::")]
    public void Hostname_RejectedForms_FailWithTheirOwnRule(string hostname)
    {
        AssertSingleRule("invalid-hostname", Validate(h => h with { Hostname = hostname }));
    }

    [Fact]
    public void Hostname_RejectionMessageNamesTheHostAndTheValue()
    {
        var result = Validate(h => h with { Hostname = "a&calc" });

        var error = Assert.Single(result.Errors);
        Assert.StartsWith("hosts.host-a: ", error.Message);
        Assert.Contains("a&calc", error.Message);
    }

    // -- user ----------------------------------------------------------------------------------

    [Theory]
    [InlineData("someuser")]
    [InlineData("svc_backup")]
    [InlineData("a.b-c")]
    [InlineData("User01")]
    [InlineData("x")]
    public void User_AcceptedForms_Pass(string user)
    {
        var result = Validate(h => h with { User = user });

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-x")]
    [InlineData("-oProxyCommand=calc")]
    [InlineData("a&calc")]
    [InlineData("x|y")]
    [InlineData("a\"b")]
    [InlineData("%USERNAME%")]
    [InlineData("a!b")]
    [InlineData("a b")]
    [InlineData("a)b")]
    [InlineData("a\nb")]
    [InlineData("user\n")]
    [InlineData("user@example.com")]
    [InlineData("DOMAIN\\user")]
    [InlineData("\u00fcser")]
    public void User_RejectedForms_FailWithTheirOwnRule(string user)
    {
        AssertSingleRule("invalid-user", Validate(h => h with { User = user }));
    }

    // -- port ----------------------------------------------------------------------------------

    [Theory]
    [InlineData(1)]
    [InlineData(22)]
    [InlineData(2222)]
    [InlineData(65535)]
    public void Port_InRange_Passes(int port)
    {
        Assert.True(Validate(h => h with { Port = port }).IsValid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void Port_OutOfRange_FailsWithItsOwnRule(int port)
    {
        var result = Validate(h => h with { Port = port });

        AssertSingleRule("invalid-port", result);
        Assert.Contains(port.ToString(System.Globalization.CultureInfo.InvariantCulture), Assert.Single(result.Errors).Message);
    }

    // -- session.tmux_session ------------------------------------------------------------------

    [Theory]
    [InlineData("main")]
    [InlineData("work.1")]
    [InlineData("a_b-c")]
    [InlineData("A1")]
    public void TmuxSession_AcceptedForms_Pass(string session)
    {
        var result = Validate(h => h with { Session = h.Session with { Tmux = true, TmuxSession = session } });

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Theory]
    [InlineData("-x")]
    [InlineData("-")]
    [InlineData("main&calc")]
    [InlineData("main|y")]
    [InlineData("a\"b")]
    [InlineData("%PATH%")]
    [InlineData("a!b")]
    [InlineData("two words")]
    [InlineData(" main")]
    [InlineData(" ")]
    [InlineData("a)b")]
    [InlineData("a\nb")]
    [InlineData("main\n")]
    [InlineData("a;rm")]
    public void TmuxSession_RejectedForms_FailWithTheirOwnRule(string session)
    {
        var result = Validate(h => h with { Session = h.Session with { Tmux = true, TmuxSession = session } });

        AssertSingleRule("invalid-tmux-session", result);
    }

    [Fact]
    public void TmuxSession_HostileValueIsRejectedEvenWhenTmuxIsOff()
    {
        // The value is still written to config and may be switched on later; the rule applies
        // whenever a value is given.
        var result = Validate(h => h with { Session = h.Session with { Tmux = false, TmuxSession = "a&calc" } });

        AssertSingleRule("invalid-tmux-session", result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TmuxSession_AbsentWithTmuxOff_IsNotAnError(string? session)
    {
        var result = Validate(h => h with { Session = h.Session with { Tmux = false, TmuxSession = session } });

        Assert.True(result.IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TmuxSession_AbsentWithTmuxOn_IsStillOnlyTheExistingTmuxRequiresSessionRule(string? session)
    {
        var result = Validate(h => h with { Session = h.Session with { Tmux = true, TmuxSession = session } });

        AssertSingleRule("tmux-requires-session", result);
    }

    // -- identity_file -------------------------------------------------------------------------

    [Theory]
    [InlineData("~/.ssh/id_ed25519")]
    [InlineData(@"~\.ssh\id_ed25519")]
    [InlineData(@"C:\Users\me\.ssh\id_ed25519")]
    [InlineData(@"C:\Program Files\keys\id_ed25519")]
    [InlineData(@"C:\Program Files (x86)\keys\id_ed25519")]
    [InlineData("/home/me/.ssh/key with spaces")]
    public void IdentityFile_AcceptedForms_Pass(string path)
    {
        var result = Validate(h => h with { IdentityFile = path });

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Theory]
    [InlineData("~/.ssh/a\"b")]
    [InlineData("\"~/.ssh/id_ed25519\"")]
    [InlineData("~/.ssh/%PATH%")]
    [InlineData("%USERPROFILE%/.ssh/id")]
    [InlineData("~/.ssh/100%")]
    [InlineData("~/.ssh/a!b")]
    [InlineData("~/.ssh/a\nb")]
    [InlineData("~/.ssh/a\rb")]
    [InlineData("~/.ssh/a\tb")]
    [InlineData("~/.ssh/a\0b")]
    [InlineData("~/.ssh/a\u007fb")]
    [InlineData(@"C:\keys\id\")]
    public void IdentityFile_RejectedForms_FailWithTheirOwnRule(string path)
    {
        var result = Validate(h => h with { IdentityFile = path });

        AssertSingleRule("invalid-identity-file-characters", result);
    }

    [Fact]
    public void IdentityFile_CharacterRuleAndExistenceRuleAreSeparateErrors()
    {
        var config = TerminalHostFixtures.Build(HostWith(h => h with { IdentityFile = "~/.ssh/a!b" }));

        var result = ConfigValidator.Validate(config, _ => false);

        Assert.Equal(
            ["identity-file-not-found", "invalid-identity-file-characters"],
            result.Errors.Select(e => e.Rule).OrderBy(r => r, StringComparer.Ordinal).ToArray());
    }

    // -- together ------------------------------------------------------------------------------

    [Fact]
    public void EveryViolationIsReported_NotJustTheFirst()
    {
        var result = Validate(h => h with
        {
            Hostname = "a&calc",
            User = "-x",
            Port = 0,
            IdentityFile = "~/.ssh/a!b",
            Session = h.Session with { Tmux = true, TmuxSession = "two words" },
        });

        Assert.Equal(
            ["invalid-hostname", "invalid-identity-file-characters", "invalid-port", "invalid-tmux-session", "invalid-user"],
            result.Errors.Select(e => e.Rule).OrderBy(r => r, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void TheRulesApplyToAMountModeNoneHostToo()
    {
        // A shell-only jump host still gets a Terminal profile and so still reaches ssh.
        var result = Validate(h => h with
        {
            Hostname = "a&calc",
            Mount = new MountConfig { Mode = MountMode.None },
        });

        AssertSingleRule("invalid-hostname", result);
    }

    // -- fixtures ------------------------------------------------------------------------------

    private static HostConfig HostWith(Func<HostConfig, HostConfig> mutate) =>
        mutate(TerminalHostFixtures.Host("host-a", tmux: true, tmuxSession: "main", reconnect: true));

    private static ConfigValidationResult Validate(Func<HostConfig, HostConfig> mutate) =>
        ConfigValidator.Validate(TerminalHostFixtures.Build(HostWith(mutate)), AlwaysExists);

    private static void AssertSingleRule(string rule, ConfigValidationResult result)
    {
        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors);
        Assert.Equal(rule, error.Rule);
        Assert.StartsWith("hosts.host-a: ", error.Message);
    }
}
