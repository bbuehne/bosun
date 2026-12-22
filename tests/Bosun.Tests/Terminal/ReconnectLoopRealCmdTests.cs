using System.Diagnostics;
using Bosun.Terminal;

namespace Bosun.Tests.Terminal;

/// <summary>
/// bs-ghrz: runs the generated reconnect wrapper in a real <c>cmd.exe</c> with a harmless stand-in for
/// ssh (<c>cmd /c exit /b N</c>, or a command name that does not exist). Never ssh, never wt.exe, no
/// network, no files. Only the paths that finish at once are run here: the pauses and the give-up
/// take about 75 seconds with the real constants and are checked by hand (see docs/CONFIG-SCHEMA.md).
/// If the 9009 stop were missing the loop would announce a reconnect, which is what these tests look for;
/// <see cref="Limit"/> only stops a runaway loop, and is generous so a busy machine cannot fail a test.
/// </summary>
public sealed class ReconnectLoopRealCmdTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(254)]
    [InlineData(256)]
    public void AnExitCodeOtherThan255_EndsTheLoopAtOnceWithThatCode(int code)
    {
        var (exit, output, finished) = Run($"cmd /c exit /b {code}");

        Assert.True(finished, "the loop retried instead of stopping");
        Assert.Equal(code, exit);
        Assert.DoesNotContain("reconnecting", output);
    }

    [Fact]
    public void ASshThatCannotBeLaunched_StopsAtOnceWithItsOwnMessageAndCode9009()
    {
        var (exit, output, finished) = Run("bosun-test-no-such-ssh -p 22 -- someuser@example.invalid");

        Assert.True(finished, "the loop retried a missing ssh instead of stopping");
        Assert.Equal(9009, exit);
        Assert.Contains("ssh.exe was not found", output);
        Assert.DoesNotContain("reconnecting", output);
        Assert.DoesNotContain("giving up", output);
    }

    [Fact]
    public void ADroppedConnection_IsAnnouncedWithItsPauseBeforeTheNextAttempt()
    {
        // 255 is the retry case: the first thing the loop does is say how long it will wait. The loop
        // is then killed -- the wait itself is not run to completion in the default suite.
        var wrapper = FragmentProfileGenerator.WrapWithReconnectLoop("cmd /c exit /b 255");
        using var process = Start(wrapper);

        var line = process.StandardOutput.ReadLine();

        Assert.Equal(
            $"Bosun: connection lost -- reconnecting in {FragmentProfileGenerator.ReconnectFirstPauseSeconds} s -- Ctrl+C to stop ",
            line);
        process.Kill(entireProcessTree: true);
        process.WaitForExit();
    }

    private static (int Exit, string Output, bool Finished) Run(string standIn)
    {
        using var process = Start(FragmentProfileGenerator.WrapWithReconnectLoop(standIn));
        var output = process.StandardOutput.ReadToEndAsync();

        var finished = process.WaitForExit(Limit);
        if (!finished)
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
        }

        return (process.ExitCode, output.GetAwaiter().GetResult() + process.StandardError.ReadToEnd(), finished);
    }

    // The wrapper is "cmd.exe <arguments>": start cmd.exe with the arguments as one raw string, which is
    // what Windows Terminal does with a profile's commandline. Stdin is redirected and closed on purpose:
    // the loop must not need a console input.
    private static Process Start(string wrapper)
    {
        const string prefix = "cmd.exe ";
        Assert.StartsWith(prefix, wrapper);
        var info = new ProcessStartInfo("cmd.exe")
        {
            Arguments = wrapper[prefix.Length..],
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        var process = Process.Start(info)!;
        process.StandardInput.Close();
        return process;
    }
}
