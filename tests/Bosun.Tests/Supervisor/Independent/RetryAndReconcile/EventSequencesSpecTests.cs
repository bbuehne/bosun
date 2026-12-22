using System.Text;
using Bosun.Configuration;
using Bosun.Supervisor;
using Bosun.Tests.Hosting.Independent.StartupWindow;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Supervisor.Independent.RetryAndReconcile;

/// <summary>
/// bs-nhvs, bs-j2tc and bs-745r at once: every pair of events in every situation a host can be in, and longer
/// random sequences, some of them raised while the supervisor is inside a call. The rules of
/// <see cref="SupervisorWorld.AssertRules"/> hold after each event; and once the obstacles are gone and the
/// machine is awake, the end state is worked out from the latest config and the user's last word alone.
/// </summary>
/// <remarks>A failure prints the sequence and everything that happened. A sequence replays exactly: events are
/// raised while the supervisor is quiet or held in a call that nothing but the test ends.</remarks>
public sealed class EventSequencesSpecTests
{
    /// <summary>
    /// S suspend, R resume, N network change, t the first rung passes (5 s), T a reconciliation interval passes;
    /// edits of nas: L other letter, F other folder, 0 mode none, 1 persistent, D on-demand, X removed, W an edit
    /// of media instead; f the next mount of nas is refused, w its letter shows another machine's files, l rclone
    /// loses its mount, k rclone will not let go of its letter, u it does again
    /// (and 5 s pass); U the user unmounts nas, M mounts
    /// it, A repairs, C repairs but has given up before the command is reached.
    /// </summary>
    private const string Events = "SRNtTLF01DXWfwlkuUMAC";

    /// <summary>What nas is doing when the sequence begins.</summary>
    public enum Situation
    {
        Mounted,
        MountedOnDemand,
        WaitingToRetry,
        FailedMountDraining,
        Unreachable,
    }

    public static TheoryData<Situation, char> SituationsAndFirstEvents()
    {
        var data = new TheoryData<Situation, char>();
        foreach (var situation in Enum.GetValues<Situation>())
        {
            foreach (var first in Events)
            {
                data.Add(situation, first);
            }
        }

        return data;
    }

    public static TheoryData<int> Seeds => [.. Enumerable.Range(1, 150)];

    [Theory]
    [MemberData(nameof(SituationsAndFirstEvents))]
    public async Task Any_two_events_end_where_the_latest_inputs_say(Situation situation, char first)
    {
        foreach (var second in Events)
        {
            await using var run = new Run();
            await run.CheckedAsync(async () =>
            {
                await run.BeginAsync(situation);
                await run.RaiseAsync(first);
                await run.RaiseAsync(second);
                await run.MendAsync();
            });
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public async Task A_random_sequence_ends_where_the_latest_inputs_say(int seed)
    {
        var random = new Random(seed);
        await using var run = new Run();
        await run.CheckedAsync(async () =>
        {
            await run.BeginAsync((Situation)random.Next(5));
            for (var step = 0; step < 14; step++)
            {
                if (random.Next(3) == 0)
                {
                    await run.RaiseDuringACallAsync(random);
                }
                else
                {
                    await run.RaiseAsync(Events[random.Next(Events.Length)]);
                }
            }

            await run.MendAsync();
        });
    }

    private sealed class Run : IAsyncDisposable
    {
        private const string NasHostname = "nas.a.example.com";

        private static readonly HostSpec Media = Persistent("media", "Q:");
        private static readonly HostSpec Stranger = Persistent("stranger", "P:");
        private static readonly string[] Points =
            ["list", "shallow:nas", "deep:nas", "mount:nas", "unmount:P:", "unmount:T:", "shallow:media", "deep:media", "unmount:Q:"];

        private readonly StringBuilder script = new();
        private readonly SupervisorWorld world = new([Persistent("nas", "P:"), Media]);

        /// <summary>Whether the user's last word on nas was "unmount" (ADR-015); null where the order of things
        /// inside the supervisor decides, or the spec does not say.</summary>
        private bool? parked = false;

        public async Task BeginAsync(Situation situation)
        {
            script.Append(situation).Append(':');
            switch (situation)
            {
                case Situation.WaitingToRetry:
                    world.Rclone.RefuseMounts("nas", 1);
                    break;
                case Situation.Unreachable:
                    world.Probe.SetReachable(NasHostname, false);
                    break;
                case Situation.FailedMountDraining:
                    // The letter is taken just as the refused mount is cleaned up, and rclone will not free it.
                    world.Rclone.RefuseMounts("nas", 1);
                    var hold = world.Checkpoints.Arm("unmount:P:", deaf: true);
                    var start = world.Start();
                    await world.ReachAsync(hold);
                    world.Rclone.Stick("P:");
                    world.Rclone.Take("P:", Stranger);
                    hold.Release();
                    await world.QuiesceAsync(start);
                    Assert.Equal(MountState.Draining, world.State("nas"));
                    return;
            }

            await world.StartedAsync();
            if (situation == Situation.MountedOnDemand)
            {
                await world.QuiesceAsync(world.Edit("nas", _ => OnDemand("nas", "P:")));
            }

            Assert.Equal(
                situation switch
                {
                    Situation.WaitingToRetry => MountState.Disabled,
                    Situation.Unreachable => MountState.Unreachable,
                    _ => MountState.Mounted,
                },
                world.State("nas"));
        }

        public async Task CheckedAsync(Func<Task> body)
        {
            try
            {
                await body();
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException($"{script}{Environment.NewLine}{ex.Message}", ex);
            }
        }

        public async Task RaiseAsync(char e)
        {
            script.Append(' ').Append(e);
            await world.QuiesceAsync(Raise(e, quiet: true));
            world.AssertRules();
        }

        /// <summary>Starts something, and if the supervisor gets to the chosen call, raises a few events while it is
        /// in there. The call then answers normally, whoever has given up on it.</summary>
        public async Task RaiseDuringACallAsync(Random random)
        {
            var hold = world.Checkpoints.Arm(Points[random.Next(Points.Length)], deaf: true);
            var trigger = "NTRA1L"[random.Next(6)];
            script.Append($" [{hold.Point} {trigger}");
            var command = Raise(trigger, quiet: true);
            var passed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            world.Supervisor.Enqueue(_ =>
            {
                passed.TrySetResult();
                return Task.CompletedTask;
            });
            await Task.WhenAny(hold.Entered, passed.Task).WaitAsync(SupervisorWorld.Guard);
            var raised = new List<Task> { command };
            var letGo = false;
            if (!passed.Task.IsCompleted)
            {
                script.Append(':');
                for (var n = random.Next(1, 5); n > 0; n--)
                {
                    var e = Events[random.Next(Events.Length)];
                    script.Append(' ').Append(e);
                    letGo |= e == 'u';
                    raised.Add(Raise(e, quiet: false));
                }
            }

            script.Append(']');
            world.Checkpoints.Disarm(hold);
            await world.QuiesceAsync(Task.WhenAll(raised));
            if (letGo)
            {
                // The drain step that was held arms its next try only now.
                await world.PassAsync(TimeSpan.FromSeconds(5));
            }

            world.AssertRules();
        }

        /// <summary>Removes every obstacle, wakes the machine, and lets the longest pause of the ladder pass twice.</summary>
        public async Task MendAsync()
        {
            script.Append(" | mend");
            world.Rclone.UnstickAll();
            world.Rclone.RefuseMounts("nas", 0);
            world.Probe.SetReachable(NasHostname, true);
            var from = world.Tape.Count;
            if (world.Asleep)
            {
                await world.QuiesceAsync(world.Resume());
            }

            await world.PassAsync(TimeSpan.FromMinutes(11));
            if (world.Find("nas")?.State == MountState.Unreachable && world.Hosts.Single(h => h.Key == "nas").Mode == MountMode.OnDemand)
            {
                // Nobody looks at an on-demand host by itself (ADR-014).
                await world.QuiesceAsync(world.Supervisor.RequestRetryNowAsync("nas"));
            }

            HashSet<string> nas = ["nas"];
            world.AssertAtRest(parked == true ? nas : null, parked is null ? nas : null);
            foreach (var key in new[] { "nas", "media" })
            {
                Assert.True(
                    world.Sent(Happened.MountSent, key, from) <= 1,
                    world.Explain($"{key} was mounted more than once after everything was mended (since {from})"));
            }

            await world.AssertQuietForTenMinutesAsync();
        }

        public ValueTask DisposeAsync() => world.DisposeAsync();

        /// <param name="e">The event.</param>
        /// <param name="quiet">Whether the supervisor has nothing else to do, so that the state it shows is the
        /// state the event finds.</param>
        private Task Raise(char e, bool quiet)
        {
            var nas = world.Hosts.SingleOrDefault(h => h.Key == "nas");
            var letter = nas?.Drive ?? "P:";
            switch (e)
            {
                case 'S':
                    return world.Suspend();
                case 'R':
                    return world.Resume();
                case 'N':
                    return world.Supervisor.NetworkChangedAsync();
                case 't':
                    world.Time.Advance(TimeSpan.FromSeconds(5));
                    return Task.CompletedTask;
                case 'T':
                    world.Time.Advance(TimeSpan.FromSeconds(30));
                    return Task.CompletedTask;
                case 'L' when nas?.Drive is not null:
                    return world.Edit("nas", h => h! with { Drive = letter == "P:" ? "T:" : "P:" });
                case 'F' when nas?.Drive is not null:
                    return world.Edit("nas", h => h! with { RemotePath = h.RemotePath + "/deeper" });
                case '0':
                    return world.Edit("nas", _ => TerminalOnly("nas"));
                case '1':
                case 'D':
                    // Out of none, and from on-demand to persistent, clear a park (ADR-015), and a host that is new
                    // has none. A host put back while its old drain may still run is not named there.
                    var clears = nas is null or { Mode: MountMode.None } || (nas.Mode == MountMode.OnDemand && e == '1');
                    parked = !clears ? parked : nas is null && parked != false ? null : false;
                    return world.Edit("nas", _ => e == '1' ? Persistent("nas", letter) : OnDemand("nas", letter));
                case 'X':
                    return world.Edit("nas", _ => null);
                case 'W':
                    return world.Edit("media", h => h! with { RemotePath = h.RemotePath + "/deeper" });
                case 'f':
                    world.Rclone.RefuseMounts("nas", 1);
                    return Task.CompletedTask;
                case 'w' or 'l':
                    if (world.Find("nas")?.State == MountState.Mounted)
                    {
                        world.Rclone.Replace(letter, e == 'w' ? Stranger : null);
                    }

                    return Task.CompletedTask;
                case 'k':
                    world.Rclone.Stick(letter);
                    return Task.CompletedTask;
                case 'u':
                    // The drain's next try comes within five seconds.
                    world.Rclone.UnstickAll();
                    world.Time.Advance(TimeSpan.FromSeconds(5));
                    return Task.CompletedTask;
                case 'U' when nas is not null:
                    // A click on a host that is not mounted neither unmounts nor parks it. On one that something
                    // else is draining, the spec does not say.
                    parked = parked == true ? true
                        : !quiet || world.State("nas") == MountState.Draining ? null
                        : world.State("nas") == MountState.Mounted ? true
                        : parked;
                    return Observed(world.Supervisor.RequestUnmountAsync("nas"));
                case 'M' when nas is not null:
                    // Refused during a sleep, and then it changes nothing.
                    parked = parked == false || (quiet && world.Asleep) ? parked
                        : quiet && world.State("nas") == MountState.Ready ? false
                        : null;
                    return Observed(world.Supervisor.RequestMountAsync("nas"));
                case 'A':
                    return Observed(world.Supervisor.RepairAllAsync());
                case 'C':
                    return Observed(world.Supervisor.RepairAllAsync(new CancellationToken(canceled: true)));
                default:
                    return Task.CompletedTask; // an edit of a host that is not there or has no drive
            }
        }

        /// <summary>A click may be refused; the reason is not what these tests are about.</summary>
        private static Task Observed(Task click) => click.ContinueWith(
            t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }
}
