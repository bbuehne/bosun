namespace Bosun.UI.HostEditor;

/// <summary>
/// Prompts the user to choose a file for the Import window (bs-coy8.3): FileZilla's site list, a WinSCP
/// settings file, an rclone configuration or a Bitvise profile. Behind an interface for the same reason
/// as <see cref="IIdentityFilePicker"/>: a file dialog is real Win32 UI and has no place in the default
/// test suite. Replaces the Bitvise-only picker of bs-ww9.9.
/// </summary>
public interface IImportFilePicker
{
    /// <summary>Shows an open-file dialog. Returns the chosen path, or <see langword="null"/> if the
    /// user cancelled.</summary>
    /// <param name="title">The dialog's title.</param>
    /// <param name="filter">A Win32 file-dialog filter string.</param>
    string? PickFile(string title, string filter);
}

/// <summary>
/// Prompts the user for where to save a converted key (bs-coy8.3). A save dialog is not a place the rules
/// can be left to: the controller checks what comes back (<c>KeyLocationPolicy.DestinationProblem</c>)
/// and asks again, so a place the dialog would accept is still refused when it breaks the rules.
/// </summary>
public interface IKeyDestinationPicker
{
    /// <summary>Shows a save dialog, opened at <paramref name="suggestedPath"/> when there is one.
    /// Returns the full path chosen, or <see langword="null"/> if the user cancelled. Never overwrites
    /// without being asked, and Bosun never writes over an existing file in any case.</summary>
    string? PickDestination(string? suggestedPath);
}
