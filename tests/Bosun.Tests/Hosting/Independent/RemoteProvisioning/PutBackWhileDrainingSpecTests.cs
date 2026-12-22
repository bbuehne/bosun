using System.Text;
using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Independent.SuspendBudget;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n (ADR-012 amendment 2, decision 4): config edits that arrive while a host's drive is still coming
/// down, removal and putting back among them. Whatever the edits were and whatever began the drain, once the
/// drive is gone the host is what the LAST edit says, and nothing else.
/// </summary>
/// <remarks>Exhaustive: every sequence of three edits, for each way the drain can have begun.</remarks>
public sealed class PutBackWhileDrainingSpecTests
{
    private const string Key = "alpha";
    private const string ElsewhereHostname = "alpha.elsewhere.internal";

    private static readonly HostConfig Bystander = HostFixtures.Persistent("beta", drive: "T:");

    /// <summary>What an edit can leave in the file for the host; null when it removes it.</summary>
    private static readonly (string Name, HostConfig? Host)[] Edits =
    [
        ("gone", null),
        ("persistent", HostFixtures.Persistent(Key, drive: "P:")),
        ("on-demand", HostFixtures.OnDemand(Key, drive: "P:")),
        ("none", HostFixtures.None(Key)),
        ("other letter", HostFixtures.Persistent(Key, drive: "Q:")),
        ("other machine", HostFixtures.Persistent(Key, drive: "P:") with { Hostname = ElsewhereHostname }),
    ];

    public enum DrainBegunBy
    {
        TheFirstEdit,
        TheUser,
        Suspend,
        ADeadHost,
    }

    public static TheoryData<DrainBegunBy, bool, string> Starts()
    {
        var data = new TheoryData<DrainBegunBy, bool, string>();
        foreach (var by in Enum.GetValues<DrainBegunBy>())
        {
            foreach (var (name, _) in Edits)
            {
                data.Add(by, true, name);
                data.Add(by, false, name);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Starts))]
    public async Task When_the_drive_is_gone_the_host_is_what_the_last_edit_says(DrainBegunBy by, bool persistent, string first)
    {
        var problems = new StringBuilder();
        foreach (var second in Edits)
        {
            foreach (var third in Edits)
            {
                var names = new[] { first, second.Name, third.Name };
                if (await RunAsync(by, persistent, names) is { } problem)
                {
                    problems.AppendLine($"{string.Join(", ", names)}: {problem}");
                }
            }
        }

        Assert.True(problems.Length == 0, problems.ToString());
    }

    [Fact]
    public async Task A_terminal_only_host_removed_and_put_back_while_its_old_drive_comes_down_is_not_probed()
    {
        // The shortest case the exhaustive test above fails on. mode = "none" means never probed and never mounted;
        // putting the host back judges it by the definition being unmounted, not by the one in the file.
        var h = await TerminalOnlyPutBackAsync();
        var probes = Probes(h);

        await h.AdvanceAsync(TimeSpan.FromMinutes(5));

        Assert.Equal(probes, Probes(h));
        Assert.Equal(MountState.Disabled, h.State(Key));
    }

    [Fact]
    public async Task A_terminal_only_host_put_back_while_its_old_drive_comes_down_cannot_be_mounted()
    {
        var h = await TerminalOnlyPutBackAsync();
        await h.AdvanceAsync(TimeSpan.FromSeconds(30));

        var before = h.Rclone.TotalMountCalls;
        _ = await Record.ExceptionAsync(() => h.RunAsync(() => h.Supervisor.RequestMountAsync(Key)));

        Assert.Equal(before, h.Rclone.TotalMountCalls);
        Assert.Equal(MountState.Disabled, h.State(Key));
    }

    [Fact]
    public async Task A_terminal_only_host_put_back_while_its_old_drive_comes_down_is_mounted_once_it_is_made_persistent()
    {
        // What the user meets: the file says persistent, and the drive never comes.
        var h = await TerminalOnlyPutBackAsync();
        await h.AdvanceAsync(TimeSpan.FromSeconds(30));

        await h.ReloadAsync(Config(HostFixtures.Persistent(Key, drive: "P:")));
        await h.AdvanceAsync(TimeSpan.FromMinutes(5));

        Assert.Equal(MountState.Mounted, h.State(Key));
    }

    private static async Task<SuspendBudgetHarness> TerminalOnlyPutBackAsync()
    {
        var h = new SuspendBudgetHarness(Config(HostFixtures.Persistent(Key, drive: "P:")));
        await h.StartAsync();
        h.Rclone.ConfirmUnmountAtCall("P:", int.MaxValue);
        await h.ReloadAsync(Config(HostFixtures.None(Key)));
        await h.ReloadAsync(Config(null));
        await h.ReloadAsync(Config(HostFixtures.None(Key)));
        Assert.Equal(MountState.Draining, h.State(Key));
        h.Rclone.ConfirmUnmountAtCall("P:", 1);
        return h;
    }

    /// <returns>What is wrong at the end, or null.</returns>
    private static async Task<string?> RunAsync(DrainBegunBy by, bool persistent, string[] edits)
    {
        var original = Edits.Single(e => e.Name == (persistent ? "persistent" : "on-demand")).Host!;
        var h = new SuspendBudgetHarness(Config(original));
        await h.StartAsync();
        if (!persistent)
        {
            await h.RunAsync(() => h.Supervisor.RequestMountAsync(Key));
        }

        Assert.Equal(MountState.Mounted, h.State(Key));

        // The drive does not go until the last edit is in.
        h.Rclone.ConfirmUnmountAtCall("P:", int.MaxValue);
        await BeginDrainAsync(h, by);

        // The park a user's unmount sets, by the rules of ADR-015's amendment (bs-uzy): a switch to persistent or
        // out of none is a later act that clears it, and a host that was removed and added again never had one.
        var parked = by == DrainBegunBy.TheUser;
        HostConfig? now = original;
        foreach (var name in edits)
        {
            var next = Edits.Single(e => e.Name == name).Host;
            parked &= next is not null && now is not null && now.Mount.Mode != MountMode.None
                && !(now.Mount.Mode == MountMode.OnDemand && next.Mount.Mode == MountMode.Persistent);
            now = next;
            await h.ReloadAsync(Config(next));
        }

        h.Rclone.ConfirmUnmountAtCall("P:", 1);
        await h.AdvanceAsync(TimeSpan.FromSeconds(90));
        if (by == DrainBegunBy.Suspend)
        {
            if (h.Rclone.FsAt("P:") is not null || h.Rclone.FsAt("Q:") is not null)
            {
                return "something is mounted while the machine sleeps";
            }

            await h.ResumeAsync();
            await h.AdvanceAsync(TimeSpan.FromSeconds(90));
        }

        return await JudgeAsync(h, now, parked);
    }

    private static async Task BeginDrainAsync(SuspendBudgetHarness h, DrainBegunBy by)
    {
        switch (by)
        {
            case DrainBegunBy.TheUser:
                await h.RunAsync(() => h.Supervisor.RequestUnmountAsync(Key));
                break;
            case DrainBegunBy.Suspend:
                await h.SuspendAsync();
                break;
            case DrainBegunBy.ADeadHost:
                h.Probe.SetShallow($"{Key}.example.internal", Bosun.Probe.ShallowProbeOutcome.Timeout, times: 3);
                await h.AdvanceAsync(TimeSpan.FromMinutes(4));
                break;
            default:
                return;
        }

        Assert.Equal(MountState.Draining, h.State(Key));
    }

    private static async Task<string?> JudgeAsync(SuspendBudgetHarness h, HostConfig? wanted, bool parked)
    {
        var upAtP = h.Rclone.FsAt("P:") is not null;
        var upAtQ = h.Rclone.FsAt("Q:") is not null;
        if (h.State("beta") != MountState.Mounted)
        {
            return $"the other host is {h.State("beta")}";
        }

        if (wanted is null)
        {
            return h.IsSupervised(Key) ? $"still supervised, {h.State(Key)}" : upAtP || upAtQ ? "gone, and its drive is up" : null;
        }

        if (!h.IsSupervised(Key))
        {
            return "forgotten";
        }

        var state = h.State(Key);
        var shownDrive = h.Snapshot(Key).Drive;
        if (wanted.Mount.Mode == MountMode.None)
        {
            var probes = Probes(h);
            await h.AdvanceAsync(TimeSpan.FromMinutes(2));
            return state != MountState.Disabled ? $"mode none, and it is {state}"
                : upAtP || upAtQ ? "mode none, and its drive is up"
                : Probes(h) != probes ? "mode none, and it is probed"
                : null;
        }

        if (shownDrive != wanted.Mount.Drive)
        {
            return $"shown at {shownDrive ?? "no drive"}, wanted {wanted.Mount.Drive}";
        }

        var up = wanted.Mount.Drive == "P:" ? upAtP : upAtQ;
        if (wanted.Mount.Drive == "P:" ? upAtQ : upAtP)
        {
            return "a drive is up at the letter it no longer has";
        }

        if (up != (state == MountState.Mounted))
        {
            return $"{state}, and its drive is {(up ? "up" : "not up")}";
        }

        if (wanted.Mount.Mode == MountMode.Persistent)
        {
            var expected = parked ? MountState.Ready : MountState.Mounted;
            if (state != expected)
            {
                return $"persistent and {(parked ? "parked by the user" : "reachable")}, and it is {state}";
            }
        }
        else if (state is not (MountState.Ready or MountState.Mounted))
        {
            // Whether an on-demand drive comes back by itself is ADR-022's business, not this suite's.
            return $"on-demand and reachable, and it is {state}";
        }

        return wanted.Hostname == ElsewhereHostname && h.Probe.ShallowCount(ElsewhereHostname) == 0
            ? "the machine it was moved to was never probed"
            : null;
    }

    private static int Probes(SuspendBudgetHarness h) =>
        h.Probe.ShallowCount($"{Key}.example.internal") + h.Probe.ShallowCount(ElsewhereHostname) + h.Probe.DeepCount(Key);

    private static BosunConfig Config(HostConfig? host) => HostFixtures.Build(
        HostFixtures.Global(), host is null ? [Bystander] : [host, Bystander]);
}
