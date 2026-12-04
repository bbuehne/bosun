using Bosun.Configuration;
using Bosun.Rclone;
using Bosun.Status;
using Bosun.Supervisor;
using Bosun.Tests.Supervisor.Support;

namespace Bosun.Tests.Supervisor.Bs7ncSpec;

/// <summary>
/// bs-7nc, decision 4 (ARCHITECTURE §6 "Drive letter already in use"): a <c>mount/mount</c> failure whose
/// text ends "mountpoint path already exists: &lt;the host's drive&gt;" (a prefix may precede it) shows
/// "&lt;drive&gt; is already in use by something else on this PC. Free the letter or choose another drive
/// for this host."; any other failure keeps the generic text; the retry cadence is unchanged; Bosun does not
/// check the letter itself.
/// </summary>
public sealed class DriveLetterInUseSpecTests
{
    private const string Sentence = "P: is already in use by something else on this PC. Free the letter or choose another drive for this host.";

    private static Bs7ncRig Rig(HostConfig host) => new(HostFixtures.Build(HostFixtures.Global(), host));

    private static Exception RcFailure(string text) => new RcloneRcException("mount/mount", 500, text);

    private static async Task<HostMountSnapshot> FailOnceAsync(string rcText)
    {
        var host = HostFixtures.OnDemand("alpha", drive: "P:");
        var rig = Rig(host);
        await rig.StartAsync();
        rig.Rclone.MakeMountFail("P:", RcFailure(rcText));
        await rig.RunAsync(() => rig.Supervisor.RequestMountAsync("alpha"));
        var snapshot = rig.Snapshot("alpha");
        Assert.NotEqual(MountState.Mounted, snapshot.State);
        Assert.Equal(1, snapshot.ConsecutiveMountFailures);
        return snapshot;
    }

    /// <summary>Bug caught: a match anchored at the start of the text (the client's and mountlib's prefixes
    /// defeat it); a case-sensitive or slash-sensitive comparison of the letter; the sentence not reaching the
    /// host's row.</summary>
    [Theory]
    [InlineData("mountpoint path already exists: P:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:")]
    [InlineData("rc call to 'mount/mount' failed: failed to mount FUSE fs: mountpoint path already exists: P:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: p:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:\\")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:\n")]
    public async Task The_in_use_failure_for_the_hosts_own_letter_shows_the_sentence(string rcText)
    {
        var snapshot = await FailOnceAsync(rcText);

        Assert.Equal(Sentence, snapshot.LastMountFailureReason);

        var row = StatusDerivation.DeriveRow(snapshot, HostFixtures.OnDemand("alpha", drive: "P:"), sessionCount: 0);
        Assert.Contains(Sentence, row.StatusText);
    }

    /// <summary>Bug caught: a substring match that classifies a failure about another letter, a path under the
    /// letter, a phrase in the middle of a longer message, or an unrelated failure as "letter in use" (the user
    /// would be told to free the wrong thing); the generic path losing rclone's own text.</summary>
    [Theory]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: Q:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:\\share")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P: (while retrying something else)")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: XP:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists:")]
    [InlineData("rc call to 'mount/mount' failed: cannot find winfsp")]
    public async Task Any_other_failure_keeps_the_generic_text_with_rclones_own_words(string rcText)
    {
        var snapshot = await FailOnceAsync(rcText);

        Assert.NotNull(snapshot.LastMountFailureReason);
        Assert.DoesNotContain("already in use by something else", snapshot.LastMountFailureReason);
        Assert.Contains(rcText.Trim(), snapshot.LastMountFailureReason);
    }

    /// <summary>The same persistent host failing every mount for 30 minutes, once with the in-use text and once
    /// with a generic text: the mount attempts must land at identical times.
    /// Bug caught: the in-use case given its own (faster: hammering a taken letter; or slower / never) retry
    /// schedule, or treated as permanent.</summary>
    [Fact]
    public async Task The_retry_cadence_is_the_same_as_for_any_other_mount_failure()
    {
        var inUse = await MountAttemptOffsetsAsync("rc call to 'mount/mount' failed: mountpoint path already exists: P:");
        var generic = await MountAttemptOffsetsAsync("rc call to 'mount/mount' failed: some other failure");

        Assert.True(inUse.Count >= 3, $"only {inUse.Count} attempt(s) in 30 minutes");
        Assert.Equal(generic, inUse);
    }

    private static async Task<List<TimeSpan>> MountAttemptOffsetsAsync(string rcText)
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        rig.Rclone.MakeMountFail("P:", RcFailure(rcText));
        var start = rig.Now;
        await rig.StartAsync();

        var offsets = new List<TimeSpan>();
        var seen = rig.Rclone.MountCalls.Count;
        for (var i = 0; i < seen; i++)
        {
            offsets.Add(TimeSpan.Zero);
        }

        rig.Rclone.MakeMountFail("P:", RcFailure(rcText));
        await rig.StepAsync(TimeSpan.FromMinutes(30), () =>
        {
            while (seen < rig.Rclone.MountCalls.Count)
            {
                seen++;
                offsets.Add(rig.Now - start);
                rig.Rclone.MakeMountFail("P:", RcFailure(rcText));
            }
        });

        Assert.NotEqual(MountState.Mounted, rig.Snapshot("alpha").State);
        return offsets;
    }

    /// <summary>Bug caught: Bosun asking Windows about the letter before mounting (a disconnected <c>net use</c>
    /// letter can block that call); the sentence outliving the failure once the letter is freed; the host not
    /// recovering on its own once it is.</summary>
    [Fact]
    public async Task No_local_check_of_the_letter_and_the_host_mounts_by_itself_once_the_letter_is_free()
    {
        var rig = Rig(HostFixtures.Persistent("alpha", drive: "P:"));
        rig.Rclone.MakeMountFail("P:", RcFailure("rc call to 'mount/mount' failed: mountpoint path already exists: P:"));
        await rig.StartAsync();

        Assert.Equal(Sentence, rig.Snapshot("alpha").LastMountFailureReason);
        Assert.DoesNotContain(rig.DriveTypes.Reads, d => string.Equals(d, "P:", StringComparison.OrdinalIgnoreCase));

        // The fake's failure was one-shot: the letter is now free.
        var mounted = await rig.StepUntilAsync(() => rig.Snapshot("alpha").State == MountState.Mounted, TimeSpan.FromMinutes(30));

        Assert.True(mounted);
        Assert.Null(rig.Snapshot("alpha").LastMountFailureReason);
        Assert.Equal(0, rig.Snapshot("alpha").ConsecutiveMountFailures);
        rig.AssertNoGuardViolations();
        rig.AssertNothingReachedMountingExceptFromReady();
    }
}
