using System.IO;
using Bosun.Import;

namespace Bosun.UI.HostEditor;

/// <summary>
/// Everything the import flow says to the user, in one place so a test can pin it (bs-coy8.3). Short,
/// plain, and about what happened and what to do next; none of it says whose fault a problem is.
/// </summary>
public static class ImportTexts
{
    public const string WindowTitle = "Import hosts";

    public const string ChooseSource = "Choose where to import from. Nothing is read until you do.";

    /// <summary>One sentence, shown while the OpenSSH config is the source.</summary>
    public const string SshRunsOnlyForThePickedName =
        "Only the entry you pick is looked up with ssh, after you press Import, because an ssh config can name commands to run.";

    public const string DetailsReadOnImport = "Read when you press Import.";

    public const string Reading = "Reading...";

    public const string Importing = "Importing...";

    public const string NothingSelected = "Pick one connection to import.";

    public const string ChooseBitviseFirst = "Choose a Bitvise profile file (.bscp or .tlp) to read.";

    public const string KeySaveDialogTitle = "Save the converted key";

    public static string SourceIntro(ImportSource source) => source switch
    {
        ImportSource.OpenSshConfig => "Reads the ssh config in your user folder.",
        ImportSource.FileZilla => "Reads FileZilla's site list.",
        ImportSource.Putty => "Reads PuTTY's saved sessions.",
        ImportSource.WinScp => "Reads WinSCP's saved sites.",
        ImportSource.Rclone => "Reads the sftp remotes in rclone's configuration file.",
        ImportSource.Bitvise => "Reads one Bitvise profile file.",
        _ => string.Empty,
    };

    public static string FoundCount(int total, int unusable)
    {
        var found = total == 1 ? "Found 1 connection." : $"Found {total} connections.";
        return unusable == 0
            ? found
            : unusable == total
                ? found + " None can be imported."
                : found + (unusable == 1 ? " 1 cannot be imported." : $" {unusable} cannot be imported.");
    }

    public const string NoneFound = "No connections were found.";

    public static string LookedIn(string failure, string place) => $"{failure} Looked in: {place}";

    public static string CouldNotRead(string sourceName) => $"{sourceName} could not be read.";

    public static string AlreadyAddedMark(string displayName) => $"Already added as '{displayName}'.";

    public static string AlreadyAddedNotice(string displayName) =>
        $"A host with this address, user and port is already added as '{displayName}'. Saving this one adds a second entry for the same place.";

    public static string WindowsAccountNameGuess(string user) =>
        $"ssh uses your Windows account name ('{user}') when the config sets no user, so this user name may be a guess. Check it against the host.";

    public const string NotPickable = "That entry cannot be imported.";

    public static string SshCouldNotRun(string name) => $"'{name}' could not be read with ssh.";

    // ---- the key -------------------------------------------------------------------------------------

    public static string KeyName(string keyPath) => ImportedConnectionFactory.Shown(Path.GetFileName(keyPath));

    public static string KeyOffer(string keyFileName, string? suggestedPath) =>
        $"'{keyFileName}' is a PuTTY key file, a format that ssh and rclone cannot read."
        + Environment.NewLine + Environment.NewLine
        + "Bosun can write a new copy of the key in OpenSSH format. The copy has no passphrase, and only this Windows account can read it. The .ppk file is not changed."
        + Environment.NewLine + Environment.NewLine
        + (suggestedPath is null
            ? "You choose where to save it next."
            : $"Suggested place: {suggestedPath}{Environment.NewLine}You can choose another place next.")
        + Environment.NewLine + Environment.NewLine
        + "Nothing is written until you have chosen a place. Convert the key?";

    public const string KeyOfferTitle = "Convert the PuTTY key?";

    public static string KeyDeclined(string keyFileName) =>
        $"The key file '{keyFileName}' was not converted, so the key file field is empty. Bosun cannot use a .ppk file as it is: choose an OpenSSH key file, or import again and convert it.";

    public static string KeyNoPlaceChosen(string keyFileName) =>
        $"No place was chosen for the converted copy of '{keyFileName}', so it was not converted and the key file field is empty.";

    public static string KeyProtected(string keyFileName) =>
        $"The key file '{keyFileName}' is protected by a passphrase. Bosun cannot convert a protected key yet, and a protected key cannot mount a drive today. The key file field is empty; choose an OpenSSH key without a passphrase to mount a drive.";

    public static string KeyUnreadable(string keyFileName, string reason) =>
        $"The key file '{keyFileName}' could not be converted: {reason} The key file field is empty.";

    public static string KeyInUnsafePlace(string keyFileName, string problem) =>
        $"Bosun did not look at the key file '{keyFileName}'. {problem} The key file field is empty.";

    public static string KeyNotFullPath(string keyFileName) =>
        $"The key file '{keyFileName}' is named without a full path, so Bosun cannot tell which file is meant. The key file field is empty.";

    public static string KeyConverted(string newPath) =>
        $"The key was converted. The new OpenSSH copy is {newPath}. It has no passphrase and only this Windows account can read it. The .ppk file was not changed.";

    public static string KeyFolderNotCreated(string reason) => $"The folder for the key could not be created: {reason}";

    public const string KeyWasWrittenTitle = "A converted key was kept";

    /// <summary>Shown when the host is not saved after a key was written: the file stays, and the user needs to know where.</summary>
    public static string KeyKeptMessage(string newPath) =>
        $"No host was added, but the converted key was kept at:{Environment.NewLine}{newPath}{Environment.NewLine}{Environment.NewLine}"
        + "It has no passphrase. Delete it if you do not need it.";

    // ---- the form ------------------------------------------------------------------------------------

    public static string FormNotice(string sourceName, string label, IReadOnlyList<string> notices)
    {
        var lines = new List<string>
        {
            $"Imported from {sourceName}: '{label}'. Check each value, then press Save. Nothing is saved until you do.",
        };
        lines.AddRange(notices.Select(n => "- " + n));
        return string.Join(Environment.NewLine, lines);
    }

    // ---- Bitvise (its profile holds neither a port nor a key file) ------------------------------------

    public const string BitvisePort =
        "The port is 22, the ssh default. Bosun does not read the port from a Bitvise profile, so check it against the profile in Bitvise.";

    public const string BitviseKey =
        "Bitvise keeps its keys in its own store, not as files. Choose an OpenSSH private key file in the form, or export one from Bitvise's key manager first.";
}
