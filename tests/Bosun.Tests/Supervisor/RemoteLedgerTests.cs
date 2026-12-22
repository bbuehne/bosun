using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor;

/// <summary>bs-dh6n: what is known about each host's rclone remote, and when a host is refused for it.</summary>
public sealed class RemoteLedgerTests
{
    private static readonly RemoteDefinition Nas = RemoteDefinition.Of(HostFixtures.Persistent("nas"));

    [Fact]
    public void A_host_nobody_has_confirmed_is_refused()
    {
        Assert.NotNull(new RemoteLedger().RefusalFor("nas", Nas));
    }

    [Fact]
    public void A_confirmed_definition_opens_the_gate_for_that_definition_only()
    {
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Nas);

        Assert.Null(ledger.RefusalFor("nas", Nas));
        Assert.NotNull(ledger.RefusalFor("nas", Nas with { Hostname = "elsewhere.example.com" }));
        Assert.NotNull(ledger.RefusalFor("nas", Nas with { Port = 2222 }));
        Assert.NotNull(ledger.RefusalFor("nas", Nas with { User = "someone-else" }));
        Assert.NotNull(ledger.RefusalFor("nas", Nas with { IdentityFile = "~/.ssh/other" }));
        Assert.NotNull(ledger.RefusalFor("media", Nas));
    }

    [Fact]
    public void A_failure_closes_the_gate_and_says_why()
    {
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Nas);
        ledger.MarkFailed("nas", Nas, "config/create refused");

        Assert.Contains("config/create refused", ledger.RefusalFor("nas", Nas));
    }

    [Fact]
    public void A_call_that_may_rewrite_the_remote_closes_the_gate_until_it_says_otherwise()
    {
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Nas);
        ledger.MarkUnknown("nas");

        Assert.NotNull(ledger.RefusalFor("nas", Nas));
    }

    [Fact]
    public void Changed_is_raised_only_when_a_host_becomes_confirmed_not_when_it_is_confirmed_again_or_fails()
    {
        var ledger = new RemoteLedger();
        var raised = 0;
        ledger.Changed += () => raised++;

        ledger.MarkProvisioned("nas", Nas);
        Assert.Equal(1, raised);

        ledger.MarkProvisioned("nas", Nas);
        ledger.MarkFailed("nas", Nas, "x");
        ledger.MarkUnknown("nas");
        ledger.Clear();
        Assert.Equal(1, raised);

        ledger.MarkProvisioned("nas", Nas);
        Assert.Equal(2, raised);
    }

    [Fact]
    public void Retain_drops_the_hosts_that_left_and_Clear_drops_everything()
    {
        var ledger = new RemoteLedger();
        var media = RemoteDefinition.Of(HostFixtures.Persistent("media"));
        ledger.MarkProvisioned("nas", Nas);
        ledger.MarkProvisioned("media", media);

        ledger.Retain(["nas"]);
        Assert.Null(ledger.RefusalFor("nas", Nas));
        Assert.NotNull(ledger.RefusalFor("media", media));

        ledger.Clear();
        Assert.NotNull(ledger.RefusalFor("nas", Nas));
    }

    [Fact]
    public void A_cleared_ledger_refuses_every_host_with_a_reason_whatever_rcd_reports()
    {
        // Nothing here asks about rcd: its reported status can lag a process that already answers, and its
        // remotes come from rclone.conf on disk, which may still hold an address Bosun has replaced.
        var ledger = new RemoteLedger();
        ledger.MarkProvisioned("nas", Nas);
        ledger.Clear();

        Assert.False(string.IsNullOrWhiteSpace(ledger.RefusalFor("nas", Nas)));
        Assert.False(ledger.IsProvisioned("nas", Nas));
    }
}
