using System.IO;
using System.Security;
using Microsoft.Win32;

namespace Bosun.Import;

/// <summary>
/// The real <see cref="IRegistryKeyReader"/>. Deliberately thin and not covered by the default suite:
/// it reads the real registry. Opens keys read-only.
/// </summary>
public sealed class CurrentUserRegistryKeyReader : IRegistryKeyReader
{
    public IReadOnlyList<string>? GetSubKeyNames(string keyPath)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
            return key?.GetSubKeyNames();
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            throw new ImportReadException("The registry key could not be read (" + ex.GetType().Name + ").", ex);
        }
    }

    public string? ReadString(string keyPath, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
            return key?.GetValue(valueName) as string;
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            throw new ImportReadException("A registry value could not be read (" + ex.GetType().Name + ").", ex);
        }
    }

    public int? ReadInt(string keyPath, string valueName)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(keyPath, writable: false);
            return key?.GetValue(valueName) switch
            {
                int number => number,
                string text when int.TryParse(text, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null,
            };
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            throw new ImportReadException("A registry value could not be read (" + ex.GetType().Name + ").", ex);
        }
    }
}
