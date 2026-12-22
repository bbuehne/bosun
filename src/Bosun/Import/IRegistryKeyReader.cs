namespace Bosun.Import;

/// <summary>
/// Read-only access to the current user's registry hive (<c>HKEY_CURRENT_USER</c>), for the PuTTY and
/// WinSCP importers (bs-coy8.1). A seam so no default-suite test reads the real registry. There is no
/// way to list or read every value of a key: callers ask for the values they want by name, so a saved
/// password or passphrase is never read.
/// </summary>
public interface IRegistryKeyReader
{
    /// <summary>The names of the sub-keys of <paramref name="keyPath"/> (relative to HKCU, backslash
    /// separated), or null when the key does not exist. Names are returned as stored (still escaped).
    /// Throws <see cref="ImportReadException"/> when the key exists but cannot be read.</summary>
    IReadOnlyList<string>? GetSubKeyNames(string keyPath);

    /// <summary>The named string value, or null when the key or value is missing or is not a string.</summary>
    string? ReadString(string keyPath, string valueName);

    /// <summary>The named numeric value, or null when the key or value is missing or is not a number.</summary>
    int? ReadInt(string keyPath, string valueName);
}

/// <summary>A source existed but could not be read (access denied, an I/O error). The message is safe
/// to show: it never contains a value read from the source.</summary>
public sealed class ImportReadException(string message, Exception? inner = null) : Exception(message, inner);
