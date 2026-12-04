using Bosun.Rclone;

namespace Bosun.Tests.Rclone;

/// <summary>bs-7nc: recognising "the drive letter is taken" in the text of a failed mount/mount. The texts
/// are read from rclone's source, not observed; see <see cref="DriveLetterInUseFailure"/>.</summary>
public sealed class DriveLetterInUseFailureTests
{
    [Theory]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:", "P:")]
    [InlineData("rc call to 'mount/mount' failed: failed to mount FUSE fs: mountpoint path already exists: P:", "P:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:\r\n", "P:")]
    [InlineData("rc call to 'mount/mount' failed: Mountpoint Path Already Exists: p:", "P:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:\\", "P:")]
    public void The_rclone_text_for_a_taken_letter_is_recognised(string text, string drive)
    {
        Assert.True(DriveLetterInUseFailure.IsInUse(text, drive));
    }

    [Theory]
    [InlineData(null, "P:")]
    [InlineData("", "P:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:", null)]
    // Some other failure.
    [InlineData("rc call to 'mount/mount' failed: failed to mount FUSE fs: mount failed", "P:")]
    [InlineData("rc call to 'mount/mount' failed: couldn't connect SSH: dial tcp: i/o timeout", "P:")]
    // About a different letter than the one Bosun asked for.
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: Q:", "P:")]
    // The phrase is not the END of the text: a path or host that merely contains it must not trigger this.
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P:\\sub\\dir", "P:")]
    [InlineData("rc call to 'mount/mount' failed: mountpoint path already exists: P: while connecting to host", "P:")]
    public void Anything_else_is_not_taken_for_a_taken_letter(string? text, string? drive)
    {
        Assert.False(DriveLetterInUseFailure.IsInUse(text, drive));
    }

    [Fact]
    public void The_reason_names_the_drive_says_what_to_do_and_does_not_blame_anyone()
    {
        Assert.Equal(
            "P: is already in use by something else on this PC. Free the letter or choose another drive for this host.",
            DriveLetterInUseFailure.Describe("P:"));
    }
}
