using Bosun.Rclone.Process;

namespace Bosun.Tests.Rclone.Process;

/// <summary>
/// bs-qdry: the port-owner WMI calls are bounded. <see cref="RcPortGuard"/> runs them on the supervise loop's path (and
/// on host startup for the first start); a WMI service that never answers must cost a timeout, not the application. This
/// pins that the options the inspector builds carry a finite timeout. It cannot make WMI hang: that is for a real machine
/// (<see cref="RcPortProbesIntegrationTests"/> exercises the real calls, with the same options).
/// </summary>
public sealed class CimProcessInspectorTimeoutTests
{
    [Fact]
    public void The_query_timeout_is_finite_and_modest()
    {
        Assert.True(CimProcessInspector.QueryTimeout > TimeSpan.Zero);
        Assert.True(CimProcessInspector.QueryTimeout <= TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Connecting_to_wmi_is_bounded()
    {
        var scope = CimProcessInspector.CreateScope();

        Assert.Equal(CimProcessInspector.QueryTimeout, scope.Options.Timeout);
    }

    [Fact]
    public void Enumerating_the_process_row_is_bounded()
    {
        Assert.Equal(CimProcessInspector.QueryTimeout, CimProcessInspector.CreateEnumerationOptions().Timeout);
    }

    [Fact]
    public void Asking_for_the_owner_is_bounded()
    {
        Assert.Equal(CimProcessInspector.QueryTimeout, CimProcessInspector.CreateInvokeOptions().Timeout);
    }
}
