using System.Text;
using Bosun.Configuration;

namespace Bosun.Import;

/// <summary>
/// Turns the raw strings an importer read into an <see cref="ImportedConnection"/>, applying the
/// <see cref="ConfigValidator"/> rules that decide what the form would accept (bs-coy8.1). The
/// importers hold the strings of files they did not write, so nothing leaves here that the validator
/// would reject: a bad host name or port makes the entry unusable; a bad user name, key path or
/// folder is left out with a notice. The form validates again on save.
/// </summary>
internal static class ImportedConnectionFactory
{
    private const int MaxLabelLength = 100;
    private const int MaxFolderLength = 1024;
    private const int MaxShownLength = 60;

    public static ImportedConnection Create(
        ImportSource source,
        string? label,
        string? hostname,
        int? port,
        string? user,
        string? keyFilePath,
        string? remoteFolder,
        IEnumerable<string>? notices = null)
    {
        var allNotices = notices is null ? [] : new List<string>(notices);
        var cleanLabel = CleanText(label, MaxLabelLength);

        var host = hostname?.Trim();
        if (string.IsNullOrEmpty(host))
        {
            return Unusable(source, label, "It has no host name.", allNotices);
        }

        if (!ConfigValidator.IsValidHostname(host))
        {
            return Unusable(
                source,
                cleanLabel.Length > 0 ? cleanLabel : host,
                $"Its host name '{Shown(host)}' is not one Bosun accepts (a DNS name, an IPv4 address or an unbracketed IPv6 address).",
                allNotices);
        }

        if (port is < 1 or > 65535)
        {
            return Unusable(source, cleanLabel.Length > 0 ? cleanLabel : host, $"Its port {port} is not between 1 and 65535.", allNotices);
        }

        var cleanUser = user?.Trim();
        if (string.IsNullOrEmpty(cleanUser))
        {
            cleanUser = null;
        }
        else if (!ConfigValidator.IsSafeName(cleanUser))
        {
            allNotices.Add(
                $"The user name '{Shown(cleanUser)}' was left out: Bosun accepts only letters, digits, '.', '_' and '-' and no leading '-'.");
            cleanUser = null;
        }

        var key = keyFilePath?.Trim();
        var needsConversion = false;
        if (string.IsNullOrEmpty(key))
        {
            key = null;
        }
        else if (ConfigValidator.IsUncOrDevicePath(key))
        {
            allNotices.Add("The key file path was left out: it is a network or device path, and Bosun does not look for keys on one.");
            key = null;
        }
        else if (ConfigValidator.HasUnsafeIdentityFileCharacters(key))
        {
            allNotices.Add(
                "The key file path was left out: it has a double quote, '%', '!' or a control character, or ends with a backslash, " +
                "which Bosun cannot put in an ssh command line.");
            key = null;
        }
        else
        {
            needsConversion = key.EndsWith(".ppk", StringComparison.OrdinalIgnoreCase);
        }

        var folder = remoteFolder?.Trim();
        if (string.IsNullOrEmpty(folder))
        {
            folder = null;
        }
        else if (folder.Length > MaxFolderLength || folder.Any(char.IsControl))
        {
            allNotices.Add("The remote folder was left out: it is too long or has a control character.");
            folder = null;
        }

        return new ImportedConnection
        {
            Source = source,
            Label = cleanLabel.Length > 0 ? cleanLabel : host,
            Hostname = host,
            Port = port ?? 22,
            User = cleanUser,
            KeyFilePath = key,
            KeyFileNeedsConversion = needsConversion,
            RemoteFolder = folder,
            Notices = allNotices,
        };
    }

    /// <summary>An entry that was found but cannot become a host. <paramref name="reason"/> is a full
    /// sentence shown to the user.</summary>
    public static ImportedConnection Unusable(
        ImportSource source, string? label, string reason, IReadOnlyList<string>? notices = null)
    {
        var cleanLabel = CleanText(label, MaxLabelLength);
        return new ImportedConnection
        {
            Source = source,
            Label = cleanLabel.Length > 0 ? cleanLabel : "(unnamed)",
            Notices = notices ?? [],
            UnusableReason = reason,
        };
    }

    /// <summary>Removes control characters, trims, and cuts to <paramref name="maxLength"/>: text from
    /// somebody else's file is shown in the window, so it must not carry line breaks or escapes.</summary>
    public static string CleanText(string? text, int maxLength)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(Math.Min(text.Length, maxLength));
        foreach (var ch in text)
        {
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
                if (builder.Length >= maxLength)
                {
                    break;
                }
            }
        }

        return builder.ToString().Trim();
    }

    /// <summary>A value quoted back to the user inside a message, cleaned and cut short.</summary>
    public static string Shown(string? value) => CleanText(value, MaxShownLength);
}
