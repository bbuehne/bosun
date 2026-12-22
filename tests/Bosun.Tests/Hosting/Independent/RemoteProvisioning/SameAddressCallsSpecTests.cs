using System.Text;
using static Bosun.Tests.Hosting.Independent.RemoteProvisioning.Machine;

namespace Bosun.Tests.Hosting.Independent.RemoteProvisioning;

/// <summary>
/// bs-dh6n (ADR-012 amendment 2, decision 1): two calls for a host that write the same address do not count as
/// overlapping. That may never let one of them vouch for the remote while a call that writes another address is
/// before, between or behind them.
/// </summary>
/// <remarks>Exhaustive: every choice of address for three calls that are out together, every order in which rcd
/// gets to them, and each way they can end. <see cref="ProvisioningBench.AssertTruthful"/> runs after every step.</remarks>
[Collection(RemoteProvisioningCollection.Name)]
public sealed class SameAddressCallsSpecTests
{
    private static readonly int[][] Orders = [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]];

    public enum Ends
    {
        /// <summary>rcd gets to each when it is let go, and answers.</summary>
        Answered,

        /// <summary>The first rcd gets to is refused; the others are applied.</summary>
        FirstRefused,

        /// <summary>The callers all give up after 10 s; rcd applies the calls later all the same.</summary>
        TimedOut,

        /// <summary>None was accepted before rclone was restarted, so the new process gets all three.</summary>
        ServedByTheNextRcd,

        /// <summary>One lands, and then rclone is restarted.</summary>
        RestartedAfterTheFirst,
    }

    public static TheoryData<string, Ends> Cases()
    {
        var data = new TheoryData<string, Ends>();
        foreach (var sites in new[] { "bbb", "bbc", "bcb", "cbb", "ccb", "cbc", "bcc", "ccc" })
        {
            foreach (var ends in Enum.GetValues<Ends>())
            {
                data.Add(sites, ends);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Three_calls_out_together_never_vouch_for_an_address_the_remote_does_not_hold(string sites, Ends ends)
    {
        foreach (var order in Orders)
        {
            using var bench = await new ProvisioningBench(Persistent("nas", "P:")).ProvisionedAsync();
            bench.Rcd.Say($"addresses {sites}, let go in the order {string.Join(' ', order)}, {ends}");

            var calls = new List<Gate>();
            foreach (var site in sites)
            {
                var gate = bench.Gates.Arm(ends == Ends.ServedByTheNextRcd ? "connect:create:nas" : "create:nas");
                bench.Move("nas", site.ToString());
                await bench.HeldAsync(gate);
                calls.Add(gate);
            }

            await bench.QuietAsync();
            Assert.False(bench.IsConfirmed("nas"), bench.Explain("confirmed while every call is still out"));

            if (ends == Ends.FirstRefused)
            {
                bench.Rcd.Reject("nas", "scripted refusal");
            }
            else if (ends == Ends.TimedOut)
            {
                await bench.AdvanceAsync(TimeSpan.FromSeconds(12));
            }
            else if (ends == Ends.ServedByTheNextRcd)
            {
                bench.RcdDies();
                await bench.QuietAsync();
                bench.RcdComesBack();
                await bench.QuietAsync();
            }

            foreach (var i in order)
            {
                calls[i].Release();
                await bench.QuietAsync();
                bench.Rcd.Accept("nas");
                if (ends == Ends.RestartedAfterTheFirst && i == order[0])
                {
                    bench.RcdDies();
                    await bench.QuietAsync();
                    bench.RcdComesBack();
                    await bench.QuietAsync();
                }
            }

            await bench.AdvanceAsync(TimeSpan.FromMinutes(6), TimeSpan.FromSeconds(5));
            Assert.True(bench.IsConfirmed("nas"), bench.Explain("not confirmed in the end"));
            Assert.Empty(bench.Shown);
        }
    }
}
