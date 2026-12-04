namespace Bosun.Supervisor;

/// <summary>
/// The one way the supervisor compares a <c>mount/listmounts</c> mount point with a configured drive
/// (bs-7nc follow-up). The configured drive is <c>P:</c>; rclone may report the same mount as <c>P:</c>,
/// <c>P:\</c> or <c>p:/</c>. Both sides are normalised (surrounding whitespace and trailing <c>\</c> and
/// <c>/</c> removed) and compared ordinal-ignore-case, so a claimed drive listed with a trailing separator
/// is never taken for an unclaimed one (the sweep would unmount it) or for a missing one (a drain would be
/// started for a live mount), and a drain is confirmed against the same reading.
/// </summary>
internal sealed class MountPointComparer : IEqualityComparer<string>
{
    public static readonly MountPointComparer Instance = new();

    public static string Normalize(string mountPoint) => mountPoint.Trim().TrimEnd('\\', '/');

    public static bool Same(string? a, string? b) =>
        a is not null && b is not null
        && string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    public bool Equals(string? x, string? y) => Same(x, y);

    public int GetHashCode(string obj) => StringComparer.OrdinalIgnoreCase.GetHashCode(Normalize(obj));
}
