using System.Globalization;
using System.IO;
using Bosun.Configuration;
using Bosun.Import;
using Microsoft.Extensions.Logging;

namespace Bosun.UI.HostEditor;

/// <summary>The importers and the key converter the flow runs. A concrete list, one per source.</summary>
public sealed record ImportServices
{
    public required OpenSshConfigImporter OpenSsh { get; init; }

    public required FileZillaSiteImporter FileZilla { get; init; }

    public required PuttyRegistryImporter Putty { get; init; }

    public required WinScpImporter WinScp { get; init; }

    public required RcloneConfigImporter Rclone { get; init; }

    public required IBitviseProfileParser Bitvise { get; init; }

    public required IPpkImporter Ppk { get; init; }

    /// <summary>Reads a Bitvise profile's bytes. A property so a test never opens a real file.</summary>
    public Func<string, CancellationToken, Task<BitviseProfileReadResult>> ReadBitviseProfile { get; init; } =
        (path, cancellationToken) => BitviseProfileFile.ReadAsync(path, BitviseProfileFile.DefaultMaxBytes, cancellationToken);
}

/// <summary>
/// The decisions behind the Import window (bs-coy8.3, ADR-019): which source is read from where, which
/// connections can be picked, what is marked, what runs after a pick, and what happens to a PuTTY key.
/// WPF-free, so every rule here is unit-tested with fakes and the window stays chrome.
/// </summary>
/// <remarks>
/// <para>
/// <b>Order, and why.</b> (1) <see cref="LoadAsync"/> reads one source, only after the user has chosen
/// it. (2) The user picks one row. (3) <see cref="ImportAsync"/> runs, for an OpenSSH name, <c>ssh -G</c>
/// for that name and no other (a <c>Match exec</c> rule makes ssh run commands, so the whole list is
/// never resolved); then deals with a <c>.ppk</c> key, never silently. (4) The window asks for the short
/// name and opens the ordinary new-host form, pre-filled. This class never saves a host: it has no
/// <see cref="IHostConfigWriter"/>, so "nothing is saved without Save" holds by construction.
/// </para>
/// <para>
/// <b>Threads.</b> Every read, every <c>ssh</c> run and every conversion happens inside
/// <see cref="Task.Run(Func{Task})"/>; the prompts are called on the caller's thread (the UI thread),
/// between awaits. A cancelled token stops reading and stops <c>ssh</c>; once the user has agreed to
/// write a key the write is finished whatever the token says, so a file is never left half-made and
/// never made without the user being told.
/// </para>
/// <para>
/// <b>Logging.</b> Source names, counts and statuses only. No host name, user name, key path or text
/// read from a source is logged.
/// </para>
/// </remarks>
public sealed class ImportHostsController
{
    private readonly ImportServices _services;
    private readonly ImportEnvironment _environment;
    private readonly Func<BosunConfig> _currentConfig;
    private readonly KeyLocationPolicy _keyPolicy;
    private readonly ILogger? _logger;

    public ImportHostsController(
        ImportServices services,
        ImportEnvironment environment,
        Func<BosunConfig> currentConfig,
        ILogger<ImportHostsController>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(currentConfig);

        _services = services;
        _environment = environment;
        _currentConfig = currentConfig;
        _logger = logger;
        _keyPolicy = new KeyLocationPolicy(
            currentConfig,
            environment.IsNetworkDrive,
            environment.PathExists,
            environment.UserProfileDirectory,
            environment.KeyFallbackFolder);
    }

    public IReadOnlyList<ImportSourceOption> Sources => ImportSourceCatalog.All;

    /// <summary>The place a source is read from when the user does not choose a file, as text for the
    /// "looked in" sentence; for a source with no file, the registry key.</summary>
    public string DescribePlace(ImportSource source, string? chosenFile) => source switch
    {
        ImportSource.OpenSshConfig => OpenSshConfigPath(),
        ImportSource.FileZilla => chosenFile ?? FileZillaPath(),
        ImportSource.Putty => "the registry key HKEY_CURRENT_USER\\" + PuttyRegistryImporter.SessionsKey,
        ImportSource.WinScp when chosenFile is not null => chosenFile,
        ImportSource.WinScp => "the registry key HKEY_CURRENT_USER\\" + WinScpImporter.SessionsKey + " and the file " + WinScpIniPath(),
        ImportSource.Rclone => chosenFile ?? _environment.RcloneConfigPath(),
        ImportSource.Bitvise => chosenFile ?? string.Empty,
        _ => string.Empty,
    };

    // ---- 1. reading a source --------------------------------------------------------------------------

    /// <summary>Reads <paramref name="source"/> from its standard place, or from
    /// <paramref name="chosenFile"/> when the user chose one. Never throws for a source that is missing,
    /// unreadable or odd; that is a listing with a message. Does not run <c>ssh</c>.</summary>
    public async Task<ImportSourceListing> LoadAsync(ImportSource source, string? chosenFile, CancellationToken cancellationToken)
    {
        var option = ImportSourceCatalog.For(source);
        try
        {
            var listing = await LoadCoreAsync(source, chosenFile, cancellationToken);
            _logger?.LogInformation(
                "Import: read {Source}: {Found} connection(s), {Message}",
                option.Name,
                listing.Entries.Count,
                listing.Succeeded ? "ok" : "not read");
            return listing;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // The importers return failures instead of throwing; this is the net under them.
            _logger?.LogWarning(ex, "Import: reading {Source} failed unexpectedly", option.Name);
            return Failure(source, ImportTexts.CouldNotRead(option.Name));
        }
    }

    private async Task<ImportSourceListing> LoadCoreAsync(ImportSource source, string? chosenFile, CancellationToken ct)
    {
        switch (source)
        {
            case ImportSource.OpenSshConfig:
                return FromNames(await Task.Run(() => _services.OpenSsh.ListHostNamesAsync(ct), ct));

            case ImportSource.FileZilla:
            {
                var path = chosenFile ?? FileZillaPath();
                return FromListing(source, path, await Task.Run(() => _services.FileZilla.ListAsync(path, ct), ct));
            }

            case ImportSource.Putty:
                return FromListing(source, DescribePlace(source, null), await Task.Run(() => _services.Putty.List(ct), ct));

            case ImportSource.WinScp:
                return await LoadWinScpAsync(chosenFile, ct);

            case ImportSource.Rclone:
            {
                var path = chosenFile ?? _environment.RcloneConfigPath();
                return FromListing(source, path, await Task.Run(() => _services.Rclone.ListAsync(path, ct), ct));
            }

            case ImportSource.Bitvise:
                return await LoadBitviseAsync(chosenFile, ct);

            default:
                return Failure(source, ImportTexts.CouldNotRead(ImportSourceCatalog.For(source).Name));
        }
    }

    // The registry first; WinSCP.ini when the registry has no saved sites. A file the user chose is the only thing read.
    private async Task<ImportSourceListing> LoadWinScpAsync(string? chosenFile, CancellationToken ct)
    {
        if (chosenFile is not null)
        {
            return FromListing(ImportSource.WinScp, chosenFile, await Task.Run(() => _services.WinScp.ListIniAsync(chosenFile, ct), ct));
        }

        var fromRegistry = await Task.Run(() => _services.WinScp.ListRegistry(ct), ct);
        if (fromRegistry.Succeeded && fromRegistry.Connections.Count > 0)
        {
            return FromListing(ImportSource.WinScp, DescribePlace(ImportSource.WinScp, null), fromRegistry);
        }

        var iniPath = WinScpIniPath();
        var fromIni = await Task.Run(() => _services.WinScp.ListIniAsync(iniPath, ct), ct);
        if (fromIni.Succeeded)
        {
            return FromListing(ImportSource.WinScp, iniPath, fromIni);
        }

        if (fromRegistry.Succeeded)
        {
            return FromListing(ImportSource.WinScp, DescribePlace(ImportSource.WinScp, null), fromRegistry);
        }

        // Neither gave anything. Both missing is one plain sentence; a source that exists but cannot be read says why.
        var failed = !fromIni.NotFound ? fromIni : !fromRegistry.NotFound ? fromRegistry : null;
        return failed is not null
            ? FromListing(ImportSource.WinScp, DescribePlace(ImportSource.WinScp, null), failed)
            : FromListing(
                ImportSource.WinScp,
                DescribePlace(ImportSource.WinScp, null),
                ImportListing.Failed("WinSCP has no saved sites in the registry, and its settings file (WinSCP.ini) was not found.", notFound: true));
    }

    private async Task<ImportSourceListing> LoadBitviseAsync(string? file, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return Failure(ImportSource.Bitvise, ImportTexts.ChooseBitviseFirst);
        }

        var read = await _services.ReadBitviseProfile(file, ct);
        if (!read.Succeeded)
        {
            return Failure(ImportSource.Bitvise, read.Error ?? ImportTexts.CouldNotRead("The Bitvise profile"));
        }

        var parsed = await Task.Run(() => _services.Bitvise.Parse(read.Bytes!), ct);
        if (!parsed.Succeeded)
        {
            return Failure(ImportSource.Bitvise, parsed.Error ?? ImportTexts.CouldNotRead("The Bitvise profile"));
        }

        var connection = ImportedConnectionFactory.Create(
            ImportSource.Bitvise,
            Path.GetFileNameWithoutExtension(file),
            parsed.Hostname,
            parsed.Port,
            parsed.Username,
            keyFilePath: null,
            remoteFolder: null,
            [ImportTexts.BitvisePort, ImportTexts.BitviseKey]);
        return FromListing(ImportSource.Bitvise, file, new ImportListing { Connections = [connection] });
    }

    private ImportSourceListing FromNames(SshHostNameListing names)
    {
        if (!names.Succeeded)
        {
            var message = names.NotFound ? ImportTexts.LookedIn(names.Failure!, OpenSshConfigPath()) : names.Failure!;
            return Failure(ImportSource.OpenSshConfig, message);
        }

        var entries = names.Names.Select(name =>
        {
            // A name ssh would read as an option or a URL is listed, with the reason, and never handed to ssh.
            var problem = OpenSshConfigImporter.CheckName(name);
            return new ImportEntry
            {
                Source = ImportSource.OpenSshConfig,
                Name = ImportedConnectionFactory.Shown(name),
                Note = problem ?? ImportTexts.DetailsReadOnImport,
                IsSelectable = problem is null,
                SshName = problem is null ? name : null,
            };
        }).ToList();

        return new ImportSourceListing
        {
            Source = ImportSource.OpenSshConfig,
            Entries = entries,
            Message = entries.Count == 0 ? ImportTexts.NoneFound : ImportTexts.FoundCount(entries.Count, entries.Count(e => !e.IsSelectable)),
            Notices = names.Notices,
            Succeeded = true,
        };
    }

    private ImportSourceListing FromListing(ImportSource source, string place, ImportListing listing)
    {
        if (!listing.Succeeded)
        {
            return Failure(source, listing.NotFound ? ImportTexts.LookedIn(listing.Failure!, place) : listing.Failure!);
        }

        var entries = listing.Connections.Select(ToEntry).ToList();
        return new ImportSourceListing
        {
            Source = source,
            Entries = entries,
            Message = entries.Count == 0 ? ImportTexts.NoneFound : ImportTexts.FoundCount(entries.Count, entries.Count(e => !e.IsSelectable)),
            Notices = listing.Notices,
            Succeeded = true,
        };
    }

    private static ImportSourceListing Failure(ImportSource source, string message) =>
        new() { Source = source, Message = message, Succeeded = false };

    private ImportEntry ToEntry(ImportedConnection connection)
    {
        if (!connection.IsUsable)
        {
            return new ImportEntry
            {
                Source = connection.Source,
                Name = connection.Label,
                Note = connection.UnusableReason!,
                IsSelectable = false,
                Connection = connection,
            };
        }

        var alreadyAdded = FindAlreadyAdded(connection);
        var note = new List<string>();
        if (alreadyAdded is not null)
        {
            note.Add(ImportTexts.AlreadyAddedMark(alreadyAdded));
        }

        note.AddRange(connection.Notices);

        return new ImportEntry
        {
            Source = connection.Source,
            Name = connection.Label,
            Host = connection.Hostname ?? string.Empty,
            User = connection.User ?? string.Empty,
            Port = connection.Port.ToString(CultureInfo.InvariantCulture),
            Note = string.Join(" ", note),
            IsSelectable = true,
            Connection = connection,
            AlreadyAddedAs = alreadyAdded,
        };
    }

    /// <summary>The display name of a configured host with the same host name (any case), port and user;
    /// null when there is none or the import names no user to compare.</summary>
    private string? FindAlreadyAdded(ImportedConnection connection)
    {
        if (connection.Hostname is null || connection.User is null)
        {
            return null;
        }

        return _currentConfig().Hosts.Values.FirstOrDefault(host =>
            string.Equals(host.Hostname, connection.Hostname, StringComparison.OrdinalIgnoreCase)
            && host.Port == connection.Port
            && string.Equals(host.User, connection.User, StringComparison.Ordinal))?.DisplayName;
    }

    // ---- 2. importing the one that was picked --------------------------------------------------------

    /// <summary>Turns the picked row into a connection for the new-host form: resolves an OpenSSH name
    /// with <c>ssh -G</c> (this is the only place ssh runs), adds the notices the form should show, and
    /// deals with a <c>.ppk</c> key through <paramref name="prompts"/>. Never saves anything.</summary>
    public async Task<ImportOutcome> ImportAsync(ImportEntry entry, IImportPrompts prompts, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(prompts);

        if (!entry.IsSelectable)
        {
            return ImportOutcome.Refused(entry.Note.Length > 0 ? entry.Note : ImportTexts.NotPickable);
        }

        var connection = entry.Connection;
        if (connection is null)
        {
            if (entry.SshName is not { } name)
            {
                return ImportOutcome.Refused(ImportTexts.NotPickable);
            }

            connection = await Task.Run(() => _services.OpenSsh.ResolveAsync(name, cancellationToken), cancellationToken);
            if (!connection.IsUsable)
            {
                _logger?.LogInformation("Import: ssh could not describe the chosen OpenSSH entry");
                return ImportOutcome.Refused(ImportedConnectionFactory.Shown(connection.UnusableReason));
            }
        }

        if (!connection.IsUsable)
        {
            return ImportOutcome.Refused(ImportedConnectionFactory.Shown(connection.UnusableReason));
        }

        var notices = connection.Notices.ToList();

        // ssh reports the local account name as the user when the config sets none; it cannot be told apart
        // from a User line that happens to say the same, so it is flagged to check, not removed.
        if (connection.Source == ImportSource.OpenSshConfig
            && connection.User is { } user
            && string.Equals(user, _environment.WindowsUserName, StringComparison.OrdinalIgnoreCase))
        {
            notices.Add(ImportTexts.WindowsAccountNameGuess(user));
        }

        if (FindAlreadyAdded(connection) is { } existing)
        {
            notices.Add(ImportTexts.AlreadyAddedNotice(existing));
        }

        string? keyFileWritten = null;
        if (connection.KeyFileNeedsConversion && connection.KeyFilePath is { } ppkPath)
        {
            (connection, keyFileWritten) = await HandlePpkKeyAsync(connection, ppkPath, notices, prompts, cancellationToken);
        }

        var option = ImportSourceCatalog.For(connection.Source);
        return new ImportOutcome
        {
            Connection = connection with { Notices = notices },
            SuggestedShortName = ShortNameDeriver.Derive(connection.Label),
            FormNotice = ImportTexts.FormNotice(option.Name, connection.Label, notices),
            KeyFileWritten = keyFileWritten,
        };
    }

    // ---- 3. a PuTTY key ------------------------------------------------------------------------------

    // The key setting is left empty (null) unless a converted copy was written; the notice says why.
    private async Task<(ImportedConnection Connection, string? Written)> HandlePpkKeyAsync(
        ImportedConnection connection, string ppkPath, List<string> notices, IImportPrompts prompts, CancellationToken ct)
    {
        var keyName = ImportTexts.KeyName(ppkPath);
        var withoutKey = connection with { KeyFilePath = null, KeyFileNeedsConversion = false };
        var source = ConfigValidator.ExpandHome(ppkPath);

        // The .ppk is read, so the same place rule applies: not a network path, not a drive a host mounts.
        if (_keyPolicy.LocationProblem(source) is { } place)
        {
            notices.Add(ImportTexts.KeyInUnsafePlace(keyName, place));
            return (withoutKey, null);
        }

        if (!Path.IsPathFullyQualified(source))
        {
            notices.Add(ImportTexts.KeyNotFullPath(keyName));
            return (withoutKey, null);
        }

        var inspected = await _services.Ppk.InspectAsync(source, ct);

        // The window may have closed while the key was read: no question may follow.
        ct.ThrowIfCancellationRequested();
        if (inspected.Status == PpkImportStatus.Protected)
        {
            notices.Add(ImportTexts.KeyProtected(keyName));
            return (withoutKey, null);
        }

        if (!inspected.Succeeded)
        {
            _logger?.LogInformation("Import: a PuTTY key could not be converted ({Status})", inspected.Status);
            notices.Add(ImportTexts.KeyUnreadable(keyName, inspected.Message));
            return (withoutKey, null);
        }

        var suggested = _keyPolicy.SuggestDestination(source);
        var offer = new KeyConversionOffer(keyName, suggested, ImportTexts.KeyOffer(keyName, suggested));
        if (!prompts.OfferKeyConversion(offer))
        {
            notices.Add(ImportTexts.KeyDeclined(keyName));
            return (withoutKey, null);
        }

        // The place is checked here, not in the dialog: a place that breaks the rule is told so and asked for again.
        string? destination;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            destination = prompts.PickKeyDestination(suggested);
            if (destination is null)
            {
                notices.Add(ImportTexts.KeyNoPlaceChosen(keyName));
                return (withoutKey, null);
            }

            var problem = _keyPolicy.DestinationProblem(destination);
            if (problem is null)
            {
                break;
            }

            prompts.ShowProblem(problem);
            suggested = _keyPolicy.SuggestDestination(source);
        }

        destination = ConfigValidator.ExpandHome(destination.Trim());

        // From here the file is made or removed whatever happens to the token: only the window's closing is held.
        ct.ThrowIfCancellationRequested();
        prompts.KeyWriteStarted();
        try
        {
            var folder = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(folder) && !_environment.PathExists(folder)
                && _environment.EnsureFolder(folder) is { } folderProblem)
            {
                notices.Add(ImportTexts.KeyUnreadable(keyName, ImportTexts.KeyFolderNotCreated(folderProblem)));
                return (withoutKey, null);
            }

            var result = await _services.Ppk.ImportAsync(source, destination, CancellationToken.None);
            if (!result.Succeeded)
            {
                _logger?.LogWarning("Import: converting a PuTTY key failed ({Status})", result.Status);
                notices.Add(ImportTexts.KeyUnreadable(keyName, result.Message));
                return (withoutKey, null);
            }

            var written = result.DestinationPath ?? destination;
            _logger?.LogInformation("Import: converted a PuTTY key to OpenSSH format ({Algorithm})", result.Algorithm);
            notices.Add(ImportTexts.KeyConverted(written));
            return (connection with { KeyFilePath = written, KeyFileNeedsConversion = false }, written);
        }
        finally
        {
            prompts.KeyWriteFinished();
        }
    }

    // ---- places --------------------------------------------------------------------------------------

    private string OpenSshConfigPath() => Path.Combine(_environment.UserProfileDirectory, ".ssh", "config");

    private string FileZillaPath() => Path.Combine(_environment.AppDataDirectory, "FileZilla", "sitemanager.xml");

    private string WinScpIniPath() => Path.Combine(_environment.AppDataDirectory, "WinSCP.ini");
}
