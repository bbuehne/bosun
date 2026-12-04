using Bosun.Rclone;

namespace Bosun.Tests.Rclone;

/// <summary>bs-8cm: recognising a missing <c>remote_path</c> in the text of a failed pre-mount probe.</summary>
public sealed class RemotePathFailureTests
{
    [Theory]
    [InlineData("rc call to 'operations/list' failed: directory not found")]
    [InlineData("rc call to 'operations/list' failed: directory not found\r\n")]
    [InlineData("rc call to 'operations/list' failed: Directory Not Found")]
    public void The_rc_text_for_a_missing_directory_is_recognised(string detail)
    {
        Assert.True(RemotePathFailure.IsNotFound(detail));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("rc call to 'operations/list' failed: couldn't connect SSH: dial tcp: i/o timeout")]
    [InlineData("rc call to 'operations/list' failed: failed to parse private key file: ssh: no key found")]
    [InlineData("No response within 5s.")]
    // Only the END of the text counts: a host or path that happens to contain the phrase must not trigger it.
    [InlineData("rc call to 'operations/list' failed: couldn't connect to directory not found.example.net: refused")]
    public void Anything_else_is_not_taken_for_a_missing_remote_path(string? detail)
    {
        Assert.False(RemotePathFailure.IsNotFound(detail));
    }

    [Fact]
    public void The_reason_names_the_path_and_the_setting_and_does_not_blame_anyone()
    {
        Assert.Equal(
            "remote path '/home/me' (mount.remote_path) was not found on the host",
            RemotePathFailure.Describe("/home/me"));
    }
}
