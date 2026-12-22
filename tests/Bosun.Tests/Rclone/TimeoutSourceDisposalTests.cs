using System.Net;
using System.Net.Http;
using Bosun.Probe;
using Bosun.Rclone;
using Bosun.Rclone.Process;
using Bosun.Tests.Configuration.Fakes;
using Bosun.Tests.Probe.Fakes;
using Bosun.Tests.Rclone.Fakes;
using Bosun.Tests.Rclone.Process.Fakes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Rclone;

/// <summary>
/// bs-qdry: every timeout in the probe, the rc client and the rcd process service is a source whose timer fires
/// <c>Cancel()</c>. A timer callback that is already running when the source is disposed (at the end of the call)
/// must not throw: on a timer thread an <see cref="ObjectDisposedException"/> is unhandled and ends the process. Each
/// test finishes the operation, then runs the timer callbacks it armed, as a late timer thread would
/// (<see cref="CallbackCapturingTimeProvider"/>), and requires that nothing throws and that at least one callback
/// really ran, so the test cannot pass by finding no timer.
/// </summary>
public sealed class TimeoutSourceDisposalTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task A_late_timer_callback_after_a_shallow_probe_has_finished_does_not_throw()
    {
        var time = new CallbackCapturingTimeProvider(new FakeTimeProvider());
        var tcp = new FakeTcpProbeTransport();
        tcp.SucceedsImmediately();
        var probe = new HostProbe(tcp, new FakeMountProbeTransport(), time, NullLogger<HostProbe>.Instance);

        var result = await probe.ProbeShallowAsync("example-nas.internal", 22, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(ShallowProbeOutcome.Success, result.Outcome);
        AssertLateCallbacksAreHarmless(time);
    }

    [Fact]
    public async Task A_late_timer_callback_after_a_deep_probe_has_finished_does_not_throw()
    {
        var time = new CallbackCapturingTimeProvider(new FakeTimeProvider());
        var mount = new FakeMountProbeTransport();
        mount.SucceedsImmediately();
        var probe = new HostProbe(new FakeTcpProbeTransport(), mount, time, NullLogger<HostProbe>.Instance);

        var deep = await probe.ProbeDeepAsync("example-nas", TimeSpan.FromSeconds(5), CancellationToken.None);
        var mounted = await probe.ProbeMountedAsync("example-nas", TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.Equal(DeepProbeOutcome.Success, deep.Outcome);
        Assert.Equal(DeepProbeOutcome.Success, mounted.Outcome);
        AssertLateCallbacksAreHarmless(time);
    }

    [Fact]
    public async Task A_late_timer_callback_after_an_rc_call_has_finished_does_not_throw()
    {
        var time = new CallbackCapturingTimeProvider(new FakeTimeProvider());
        var handler = new FakeHttpMessageHandler();
        handler.EnqueueJson(HttpStatusCode.OK, "{}");
        var client = new RcloneClient(
            new HttpClient(handler) { BaseAddress = new Uri("http://127.0.0.1:5572/") },
            new RcloneRcCredential("bosun-test-user", "bosun-test-pass"),
            time);

        await client.UnmountAsync("N:", CancellationToken.None);

        AssertLateCallbacksAreHarmless(time);
    }

    [Fact]
    public async Task A_late_timer_callback_after_rcd_was_stopped_does_not_throw()
    {
        var time = new CallbackCapturingTimeProvider(new FakeTimeProvider());
        var launcher = new FakeRcloneProcessLauncher();
        launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        var service = NewService(launcher, new FakeRcloneClient(), time, liveness: TimeSpan.Zero);
        await service.StartAsync(CancellationToken.None);

        await service.StopAsync(CancellationToken.None).WaitAsync(Guard);

        AssertLateCallbacksAreHarmless(time);
    }

    [Fact]
    public async Task A_late_timer_callback_after_a_liveness_check_has_finished_does_not_throw()
    {
        var interval = TimeSpan.FromSeconds(30);
        var time = new CallbackCapturingTimeProvider(new FakeTimeProvider());
        var client = new FakeRcloneClient();
        var launcher = new FakeRcloneProcessLauncher();
        launcher.EnqueueSuccess(new FakeRcloneProcessHandle());
        var service = NewService(launcher, client, time, liveness: interval);
        await service.StartAsync(CancellationToken.None);

        time.Inner.Advance(interval);
        await client.WhenNoopAuthCallsAtLeastAsync(1).WaitAsync(Guard);

        // The check has returned and the loop has armed the next interval's delay: its timeout source is disposed.
        var now = time.GetUtcNow();
        await time.Inner.WhenTimerDueWithinAsync(now, now + interval).WaitAsync(Guard);

        AssertLateCallbacksAreHarmless(time);

        await service.StopAsync(CancellationToken.None).WaitAsync(Guard);
    }

    private static void AssertLateCallbacksAreHarmless(CallbackCapturingTimeProvider time)
    {
        var ran = 0;
        var thrown = Record.Exception(() => ran = time.InvokeTimeoutSourceCallbacks());

        Assert.Null(thrown);
        Assert.True(ran > 0, "no timeout timer was armed, so this test proved nothing");
    }

    private static RcloneProcessService NewService(
        FakeRcloneProcessLauncher launcher, FakeRcloneClient client, TimeProvider time, TimeSpan liveness) =>
        new(
            launcher,
            client,
            new RcloneProcessServiceOptions
            {
                RcloneRcPort = 5572,
                RcloneConfigPath = @"C:\fixture\rclone.conf",
                LivenessCheckInterval = liveness,
            },
            time,
            NullLogger<RcloneProcessService>.Instance,
            new RcloneRcCredential("bosun-test-user", "bosun-test-pass"));
}
