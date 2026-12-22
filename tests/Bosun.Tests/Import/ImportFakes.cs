using Bosun.Import;

namespace Bosun.Tests.Import;

/// <summary>An in-memory <see cref="IImportFiles"/>: nothing here touches the real file system.</summary>
internal sealed class FakeImportFiles : IImportFiles
{
    private readonly Dictionary<string, ImportFileRead> _files = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Every path the code asked about (read, exists or list), in order.</summary>
    public List<string> Touched { get; } = [];

    public FakeImportFiles Add(string path, string text)
    {
        _files[path] = new ImportFileRead(ImportFileStatus.Read, text);
        return this;
    }

    public FakeImportFiles AddStatus(string path, ImportFileStatus status)
    {
        _files[path] = new ImportFileRead(status);
        return this;
    }

    public Task<ImportFileRead> ReadTextAsync(string path, int maxBytes, CancellationToken cancellationToken)
    {
        Touched.Add(path);
        if (!_files.TryGetValue(path, out var file))
        {
            return Task.FromResult(new ImportFileRead(ImportFileStatus.NotFound));
        }

        return Task.FromResult(file.Text is not null && file.Text.Length > maxBytes
            ? new ImportFileRead(ImportFileStatus.TooLarge)
            : file);
    }

    public bool FileExists(string path)
    {
        Touched.Add(path);
        return _files.TryGetValue(path, out var file) && file.Status == ImportFileStatus.Read;
    }

    public IReadOnlyList<string> ListFileNames(string directory)
    {
        Touched.Add(directory);
        var prefix = directory.TrimEnd('\\', '/') + "\\";
        return _files.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.IndexOf('\\', prefix.Length) < 0)
            .Select(k => k[prefix.Length..])
            .ToList();
    }
}

/// <summary>An in-memory registry: keys by HKCU-relative path. Records which values were requested.</summary>
internal sealed class FakeRegistry : IRegistryKeyReader
{
    private readonly Dictionary<string, Dictionary<string, object>> _keys = new(StringComparer.OrdinalIgnoreCase);

    public List<string> RequestedValueNames { get; } = [];

    public bool ThrowOnSubKeys { get; set; }

    /// <summary>Adds (or extends) a key; values are strings or ints.</summary>
    public FakeRegistry Add(string keyPath, params (string Name, object Value)[] values)
    {
        var parts = keyPath.Split('\\');
        for (var i = 1; i < parts.Length; i++)
        {
            var ancestor = string.Join('\\', parts.Take(i));
            _keys.TryAdd(ancestor, new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase));
        }

        if (!_keys.TryGetValue(keyPath, out var key))
        {
            _keys[keyPath] = key = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        }

        foreach (var (name, value) in values)
        {
            key[name] = value;
        }

        return this;
    }

    public IReadOnlyList<string>? GetSubKeyNames(string keyPath)
    {
        if (ThrowOnSubKeys)
        {
            throw new ImportReadException("access denied");
        }

        if (!_keys.ContainsKey(keyPath))
        {
            return null;
        }

        var prefix = keyPath + "\\";
        return _keys.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && k.IndexOf('\\', prefix.Length) < 0)
            .Select(k => k[prefix.Length..])
            .ToList();
    }

    public string? ReadString(string keyPath, string valueName)
    {
        RequestedValueNames.Add(valueName);
        return _keys.TryGetValue(keyPath, out var key) && key.TryGetValue(valueName, out var value) ? value as string : null;
    }

    public int? ReadInt(string keyPath, string valueName)
    {
        RequestedValueNames.Add(valueName);
        return _keys.TryGetValue(keyPath, out var key) && key.TryGetValue(valueName, out var value) && value is int number
            ? number
            : null;
    }
}

internal sealed class FakeSshDumper(Func<string, SshDumpResult> respond) : ISshConfigDumper
{
    public List<string> Requested { get; } = [];

    public Task<SshDumpResult> DumpAsync(string hostName, CancellationToken cancellationToken)
    {
        Requested.Add(hostName);
        return Task.FromResult(respond(hostName));
    }
}
