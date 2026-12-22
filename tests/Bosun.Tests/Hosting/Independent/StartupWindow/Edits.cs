using Bosun.Configuration;
using static Bosun.Tests.Hosting.Independent.StartupWindow.HostSpec;

namespace Bosun.Tests.Hosting.Independent.StartupWindow;

/// <summary>
/// Single edits to one configuration, by name. With the start held at media's shallow probe, <c>nas</c>
/// has been mounted by the start, <c>media</c> is the host it is on, and <c>archive</c> and
/// <c>scratch</c> have not been reached, so the edits meet a host in each of those positions.
/// </summary>
internal static class Edits
{
    private static readonly HostSpec Nas = Persistent("nas", "P:");
    private static readonly HostSpec Media = Persistent("media", "Q:");
    private static readonly HostSpec Archive = Persistent("archive", "R:");
    private static readonly HostSpec Scratch = OnDemand("scratch", "S:");

    private static readonly Dictionary<string, HostSpec[]> All = new(StringComparer.Ordinal)
    {
        ["add persistent"] = [Nas, Media, Archive, Scratch, Persistent("lab", "T:")],
        ["add on-demand"] = [Nas, Media, Archive, Scratch, OnDemand("lab", "T:")],
        ["remove mounted"] = [Media, Archive, Scratch],
        ["remove current"] = [Nas, Archive, Scratch],
        ["remove not reached"] = [Nas, Media, Scratch],
        ["move mounted to another machine"] = [Nas with { Site = "b" }, Media, Archive, Scratch],
        ["move current to another machine"] = [Nas, Media with { Site = "b" }, Archive, Scratch],
        ["move not reached to another machine"] = [Nas, Media, Archive with { Site = "b" }, Scratch],
        ["new letter for mounted"] = [Nas with { Drive = "T:" }, Media, Archive, Scratch],
        ["new letter for not reached"] = [Nas, Media, Archive with { Drive = "T:" }, Scratch],
        ["new path for mounted"] = [Nas with { RemotePath = "/srv/other" }, Media, Archive, Scratch],
        ["mounted becomes terminal-only"] = [TerminalOnly("nas"), Media, Archive, Scratch],
        ["on-demand becomes persistent"] = [Nas, Media, Archive, Scratch with { Mode = MountMode.Persistent }],
        ["mounted hands its letter to a new host"] = [Media, Archive, Scratch, Persistent("lab", "P:")],
    };

    public static IEnumerable<string> Names => All.Keys;

    public static HostSpec[] Before => [Nas, Media, Archive, Scratch];

    public static HostSpec[] After(string name) => All[name];
}
