using System.IO;

namespace Bosun.UI.HostEditor;

/// <summary>
/// The machine facts the import flow depends on, handed in so that no default-suite test reads the real
/// user profile, <c>%APPDATA%</c> or the real drives (bs-coy8.3). <see cref="FromSystem"/> is the only
/// place that asks the machine, and only the application calls it.
/// </summary>
public sealed record ImportEnvironment
{
    /// <summary>The user's profile folder; the OpenSSH config is read from its <c>.ssh</c> folder.</summary>
    public required string UserProfileDirectory { get; init; }

    /// <summary><c>%APPDATA%</c>: where FileZilla's site list and <c>WinSCP.ini</c> live.</summary>
    public required string AppDataDirectory { get; init; }

    /// <summary>Where a converted key is suggested when the place beside the <c>.ppk</c> is not allowed:
    /// a folder under the user's profile. Null when there is none.</summary>
    public string? KeyFallbackFolder { get; init; }

    /// <summary>The current Windows user name. <c>ssh -G</c> reports it as the user when the config sets none.</summary>
    public required string WindowsUserName { get; init; }

    /// <summary>Bosun's configured rclone configuration file, read at the moment it is needed so a
    /// change to <c>rclone_config_path</c> is seen.</summary>
    public required Func<string> RcloneConfigPath { get; init; }

    /// <summary>True when a file or folder is at the path. Never called for a UNC or device path.</summary>
    public required Func<string, bool> PathExists { get; init; }

    /// <summary>Creates a folder; returns null on success or a reason it could not be made.</summary>
    public required Func<string, string?> EnsureFolder { get; init; }

    /// <summary>True when the drive letter is a network drive.</summary>
    public required Func<char, bool> IsNetworkDrive { get; init; }

    /// <summary>The real machine. Not exercised by the default suite.</summary>
    public static ImportEnvironment FromSystem(Func<string> rcloneConfigPath)
    {
        ArgumentNullException.ThrowIfNull(rcloneConfigPath);

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return new ImportEnvironment
        {
            UserProfileDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            AppDataDirectory = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            KeyFallbackFolder = string.IsNullOrEmpty(localAppData) ? null : Path.Combine(localAppData, "Bosun", "keys"),
            WindowsUserName = Environment.UserName,
            RcloneConfigPath = rcloneConfigPath,
            PathExists = path => File.Exists(path) || Directory.Exists(path),
            EnsureFolder = folder =>
            {
                try
                {
                    Directory.CreateDirectory(folder);
                    return null;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return ex.Message;
                }
            },
            IsNetworkDrive = letter =>
            {
                try
                {
                    return new DriveInfo(letter.ToString()).DriveType == DriveType.Network;
                }
                catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            },
        };
    }
}
