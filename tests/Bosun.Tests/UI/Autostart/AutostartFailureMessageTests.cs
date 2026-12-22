using Bosun.UI.Autostart;

namespace Bosun.Tests.UI.Autostart;

public sealed class AutostartFailureMessageTests
{
    [Fact]
    public void Turning_it_on_says_what_did_not_happen_and_what_that_means()
    {
        var text = AutostartFailureMessage.For(wantedEnabled: true);

        Assert.Contains("turn on", text, StringComparison.Ordinal);
        Assert.Contains("will not start", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Turning_it_off_says_what_did_not_happen_and_what_that_means()
    {
        var text = AutostartFailureMessage.For(wantedEnabled: false);

        Assert.Contains("turn off", text, StringComparison.Ordinal);
        Assert.Contains("will still start", text, StringComparison.Ordinal);
    }
}
