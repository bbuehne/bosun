namespace Bosun.UI.HostEditor;

/// <summary>
/// What the Add Host and Import buttons say when there is no host editor to open (bs-gc9t). The editor is
/// wired only when <c>hosts.toml</c> loaded (bs-4js); the buttons used to do nothing at all in that case,
/// which reads as a broken button. The cause is already shown in the health banner, so this points there.
/// </summary>
public static class HostEditorUnavailableNotice
{
    public const string Title = "Hosts cannot be added or changed";

    public static string Message(string? hostsFilePath)
    {
        var where = string.IsNullOrWhiteSpace(hostsFilePath) ? "hosts.toml" : $"hosts.toml ({hostsFilePath})";
        return $"Hosts cannot be added or changed from this window right now, because {where} could not be loaded."
            + Environment.NewLine + Environment.NewLine
            + "The banner at the top of the window says what is wrong with it.";
    }
}
