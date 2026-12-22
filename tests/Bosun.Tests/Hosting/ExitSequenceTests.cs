using Bosun.Hosting;

namespace Bosun.Tests.Hosting;

/// <summary>
/// bs-8wu8: leaving the application runs every step, in order, whatever an earlier one did. The first step
/// used to be saving the window's placement, which could throw and so skipped the host stop (the unmount),
/// the single-instance release and the shutdown guard's completion.
/// </summary>
public sealed class ExitSequenceTests
{
    [Fact]
    public void Run_RunsEveryStepInOrder_WhenNoneFail()
    {
        var ran = new List<string>();
        var sequence = new ExitSequence((_, _) => ran.Add("recorded"))
            .Add("one", () => ran.Add("one"))
            .Add("two", () => ran.Add("two"))
            .Add("three", () => ran.Add("three"));

        var failed = sequence.Run();

        Assert.Equal(["one", "two", "three"], ran);
        Assert.Empty(failed);
    }

    [Fact]
    public void Run_RunsTheStepsAfterOneThatThrows_AndNamesTheFailure()
    {
        var ran = new List<string>();
        var recorded = new List<(string Name, Exception Exception)>();
        var boom = new ArgumentException("Rect.Empty");
        var sequence = new ExitSequence((name, ex) => recorded.Add((name, ex)))
            .Add("persist placement", () => throw boom)
            .Add("stop host", () => ran.Add("stop host"))
            .Add("release single instance", () => ran.Add("release single instance"))
            .Add("complete shutdown guard", () => ran.Add("complete shutdown guard"));

        var failed = sequence.Run();

        Assert.Equal(["stop host", "release single instance", "complete shutdown guard"], ran);
        Assert.Equal(["persist placement"], failed);
        var single = Assert.Single(recorded);
        Assert.Equal("persist placement", single.Name);
        Assert.Same(boom, single.Exception);
    }

    [Fact]
    public void Run_ReportsEachFailureOnce_WhenSeveralStepsThrow()
    {
        var recorded = new List<string>();
        var sequence = new ExitSequence((name, _) => recorded.Add(name))
            .Add("a", () => throw new InvalidOperationException())
            .Add("b", () => { })
            .Add("c", () => throw new IOException());

        var failed = sequence.Run();

        Assert.Equal(["a", "c"], failed);
        Assert.Equal(["a", "c"], recorded);
    }

    [Fact]
    public void Run_KeepsGoing_WhenTheFailureCallbackItselfThrows()
    {
        var ran = false;
        var sequence = new ExitSequence((_, _) => throw new InvalidOperationException("the log is broken"))
            .Add("first", () => throw new InvalidOperationException())
            .Add("second", () => ran = true);

        var exception = Record.Exception(() => sequence.Run());

        Assert.Null(exception);
        Assert.True(ran);
    }

    [Fact]
    public void Run_WithNoSteps_ReturnsEmpty()
    {
        Assert.Empty(new ExitSequence((_, _) => { }).Run());
    }
}
