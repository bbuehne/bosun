using Bosun.Import;

namespace Bosun.UI.HostEditor;

/// <summary>One thing the Import window can read connections from (bs-coy8.3). A fixed list, not a
/// plug-in point: <see cref="ImportSourceCatalog.All"/>.</summary>
/// <param name="Source">Which importer reads it.</param>
/// <param name="Name">What the user sees in the list.</param>
/// <param name="FileTitle">Title of the file dialog, or null when the source has no file to choose.</param>
/// <param name="FileFilter">The dialog's file filter, or null.</param>
/// <param name="FileRequired">True when there is no standard place to read: the user must choose a file
/// first (Bitvise keeps profiles wherever the user saved them).</param>
public sealed record ImportSourceOption(
    ImportSource Source, string Name, string? FileTitle, string? FileFilter, bool FileRequired)
{
    public bool CanChooseFile => FileTitle is not null;
}

/// <summary>The sources, in the order the window lists them.</summary>
public static class ImportSourceCatalog
{
    public static IReadOnlyList<ImportSourceOption> All { get; } =
    [
        new(ImportSource.OpenSshConfig, "OpenSSH config", null, null, false),
        new(ImportSource.FileZilla, "FileZilla", "Choose FileZilla's site list", "FileZilla site list (*.xml)|*.xml|All files (*.*)|*.*", false),
        new(ImportSource.Putty, "PuTTY", null, null, false),
        new(ImportSource.WinScp, "WinSCP", "Choose a WinSCP settings file", "WinSCP settings (*.ini)|*.ini|All files (*.*)|*.*", false),
        new(ImportSource.Rclone, "rclone", "Choose an rclone configuration file", "rclone configuration (*.conf)|*.conf|All files (*.*)|*.*", false),
        new(ImportSource.Bitvise, "Bitvise", "Choose a Bitvise profile", "Bitvise profiles (*.bscp;*.tlp)|*.bscp;*.tlp|All files (*.*)|*.*", true),
    ];

    public static ImportSourceOption For(ImportSource source) => All.First(o => o.Source == source);
}

/// <summary>One row of the list in the Import window: what to show, and whether it can be imported.</summary>
public sealed record ImportEntry
{
    public required ImportSource Source { get; init; }

    public required string Name { get; init; }

    /// <summary>Empty for an OpenSSH name, whose details are read only after it is picked.</summary>
    public string Host { get; init; } = string.Empty;

    public string User { get; init; } = string.Empty;

    public string Port { get; init; } = string.Empty;

    /// <summary>Why it cannot be imported, or what to know about it. Plain text, may be empty.</summary>
    public string Note { get; init; } = string.Empty;

    /// <summary>False for an entry that was found but cannot become a host. Such a row is shown and
    /// cannot be picked.</summary>
    public bool IsSelectable { get; init; }

    /// <summary>What a screen reader says for the row (bs-4shq): the name, then what is known about the
    /// connection, then why it cannot be imported when it cannot. The columns' own text is not enough
    /// on its own: the row as a whole has no text.</summary>
    public string AccessibleName
    {
        get
        {
            var parts = new List<string> { Name };
            if (Host.Length > 0)
            {
                parts.Add(Host);
            }

            if (User.Length > 0)
            {
                parts.Add($"user {User}");
            }

            if (Port.Length > 0)
            {
                parts.Add($"port {Port}");
            }

            if (!IsSelectable)
            {
                parts.Add("cannot be imported");
            }

            var text = string.Join(", ", parts);
            return Note.Length > 0 ? $"{text}. {Note}" : text;
        }
    }

    /// <summary>The connection the source already described, or null for an OpenSSH name that is
    /// resolved (with <c>ssh -G</c>) only when the user imports it.</summary>
    public ImportedConnection? Connection { get; init; }

    /// <summary>The OpenSSH <c>Host</c> name to resolve after it is picked; null for every other row.</summary>
    public string? SshName { get; init; }

    /// <summary>The display name of the configured host that already has this host, user and port, or
    /// null. Only a mark: it never stops an import.</summary>
    public string? AlreadyAddedAs { get; init; }
}

/// <summary>What reading one source gave: rows to show, and the sentence to show above them.</summary>
public sealed record ImportSourceListing
{
    public required ImportSource Source { get; init; }

    public IReadOnlyList<ImportEntry> Entries { get; init; } = [];

    /// <summary>One sentence for the status line: how many were found, or why none could be read
    /// (and, for a source that is not there, where Bosun looked).</summary>
    public required string Message { get; init; }

    /// <summary>Notes about the source as a whole (a limit that was reached, a part that was skipped).</summary>
    public IReadOnlyList<string> Notices { get; init; } = [];

    /// <summary>False when nothing could be read (not found, unreadable, encrypted).</summary>
    public bool Succeeded { get; init; }
}

/// <summary>The result of importing one picked entry: a connection ready to pre-fill the new-host form,
/// or why there is none. Carries no key material and no password.</summary>
public sealed record ImportOutcome
{
    public ImportedConnection? Connection { get; init; }

    /// <summary>A sentence for the user when <see cref="Connection"/> is null.</summary>
    public string? Failure { get; init; }

    /// <summary>The suggestion for the host's short name, derived from the entry's label.</summary>
    public string SuggestedShortName { get; init; } = string.Empty;

    /// <summary>The text for the form's import notice: where this came from, then every notice.</summary>
    public string FormNotice { get; init; } = string.Empty;

    /// <summary>The full path of the OpenSSH key file Bosun wrote during this import, or null. When it
    /// is set and the host is not saved afterwards, the user is told where the file is.</summary>
    public string? KeyFileWritten { get; init; }

    public bool Succeeded => Connection is not null;

    public static ImportOutcome Refused(string failure) => new() { Failure = failure };
}

/// <summary>What the user is told before Bosun writes a converted key, and the place it suggests.</summary>
/// <param name="KeyFileName">The name of the <c>.ppk</c> file (no folder).</param>
/// <param name="SuggestedPath">Where the copy would be saved by default, or null when no suitable place was found.</param>
/// <param name="Message">The full explanation, ending in the question.</param>
public sealed record KeyConversionOffer(string KeyFileName, string? SuggestedPath, string Message);

/// <summary>
/// What the import flow needs from the user's side of the screen (bs-coy8.3). The window implements it
/// with message boxes and a save dialog; the tests implement it with scripted answers. Every method runs
/// on the caller's thread: the controller awaits between calls and does its disk work elsewhere.
/// </summary>
public interface IImportPrompts
{
    /// <summary>Explains the conversion and asks. True means "yes, let me choose where".</summary>
    bool OfferKeyConversion(KeyConversionOffer offer);

    /// <summary>A save dialog, opened at <paramref name="suggestedPath"/> when there is one. Returns the
    /// full path chosen, or null if the user cancelled. Does not check the place: the controller does.</summary>
    string? PickKeyDestination(string? suggestedPath);

    /// <summary>Tells the user why the place they chose cannot be used; the dialog then opens again.</summary>
    void ShowProblem(string message);

    /// <summary>Bosun is about to create the key file. The window must not close until
    /// <see cref="KeyWriteFinished"/>, or the user would never be told where the file went.</summary>
    void KeyWriteStarted();

    void KeyWriteFinished();
}
