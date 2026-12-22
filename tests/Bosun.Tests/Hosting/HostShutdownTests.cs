using Bosun.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Bosun.Tests.Hosting;

/// <summary>
/// bs-v7f3: Exit works while the host is still starting, so the stop must run under a start that has not
/// finished -- stopping the services that are up, which is what unmounts. Uses a real generic host with a
/// fake hosted service: no rclone, no mount, no WPF.
/// </summary>
public sealed class HostShutdownTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(15);

    private sealed class SlowStartService : IHostedService
    {
        public TaskCompletionSource StartEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource ReleaseStart { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            StartEntered.TrySetResult();
            await ReleaseStart.Task.WaitAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Stopped.TrySetResult();
            return Task.CompletedTask;
        }
    }

    private sealed class FakeHost(Func<CancellationToken, Task> stop) : IHost
    {
        public bool Disposed { get; private set; }

        public IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => stop(cancellationToken);

        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task Stopping_WhileTheHostIsStillStarting_StopsTheService_AndDoesNotWaitForTheStartToFinish()
    {
        var service = new SlowStartService();
        var host = Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddSingleton<IHostedService>(service))
            .Build();

        var start = host.StartAsync();
        await service.StartEntered.Task.WaitAsync(Guard);
        Assert.False(start.IsCompleted);

        // What OnExit does when Exit is chosen from the startup tray icon.
        var stop = Task.Run(() => HostShutdown.StopAndDispose(host, TimeSpan.FromSeconds(10), NullLogger.Instance));
        await stop.WaitAsync(Guard);

        Assert.True(service.Stopped.Task.IsCompletedSuccessfully);

        // Let the abandoned start end so the test leaves nothing running.
        service.ReleaseStart.TrySetResult();
        try
        {
            await start.WaitAsync(Guard);
        }
        catch (Exception)
        {
            // A start that ends under a stop may report it; the process is leaving.
        }
    }

    [Fact]
    public void AStopThatFails_IsSwallowed_AndTheHostIsStillDisposed()
    {
        var host = new FakeHost(_ => throw new InvalidOperationException("stop failed"));

        var exception = Record.Exception(() => HostShutdown.StopAndDispose(host, TimeSpan.FromSeconds(10), NullLogger.Instance));

        Assert.Null(exception);
        Assert.True(host.Disposed);
    }

    [Fact]
    public void AStopThatOutlastsTheBound_IsCancelled_AndTheHostIsStillDisposed()
    {
        var host = new FakeHost(async token => await Task.Delay(Timeout.Infinite, token));

        var exception = Record.Exception(() => HostShutdown.StopAndDispose(host, TimeSpan.FromMilliseconds(50), NullLogger.Instance));

        Assert.Null(exception);
        Assert.True(host.Disposed);
    }

    [Fact]
    public void ADisposeThatThrows_IsSwallowed()
    {
        var host = new ThrowingDisposeHost();

        var exception = Record.Exception(() => HostShutdown.StopAndDispose(host, TimeSpan.FromSeconds(10), NullLogger.Instance));

        Assert.Null(exception);
    }

    private sealed class ThrowingDisposeHost : IHost
    {
        public IServiceProvider Services { get; } = new ServiceCollection().BuildServiceProvider();

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void Dispose() => throw new InvalidOperationException("dispose failed");
    }
}
