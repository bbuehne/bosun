using System.Windows.Threading;

namespace Bosun.Tests.UI.Accessibility;

/// <summary>
/// Runs WPF code on a thread of its own (bs-4shq). A window can only be built on an STA thread, and
/// each call here gets a fresh one with a dispatcher of its own, so tests that use it never share a
/// window, a dispatcher or a static with one another and are safe with the suite's parallelism.
/// </summary>
/// <remarks>
/// No window is ever shown: nothing here calls <c>Show</c>, so no handle is created and nothing
/// appears on the user's screen. The dispatcher is never pumped; the thread shuts it down when the
/// work ends, which also discards any <c>DispatcherTimer</c> the window started.
/// </remarks>
internal static class StaWpf
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    public static void Run(Action work)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                work();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Dispatcher.CurrentDispatcher.InvokeShutdown();
            }
        })
        {
            IsBackground = true,
            Name = "Bosun accessibility test (STA)",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(Limit))
        {
            throw new TimeoutException($"The WPF work did not finish within {Limit.TotalSeconds:0} seconds.");
        }

        if (failure is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
