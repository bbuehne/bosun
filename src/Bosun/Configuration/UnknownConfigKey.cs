namespace Bosun.Configuration;

/// <summary>
/// A table or key in <c>hosts.toml</c> that Bosun's configuration model does not map (bs-0vp): a
/// misspelt key, or a table from a newer Bosun. Bosun accepts the file anyway, but
/// <see cref="HostConfigTomlWriter"/> regenerates the whole file from the model, so a host-editor save
/// would delete it. That is why the store reports these and the writer refuses while any are present.
/// </summary>
/// <param name="Path">Dotted path as written in the file, for example <c>hosts.nas.mount.drve</c>.
/// A segment that is not a plain bare key is quoted, as in <c>hosts."my host".extra</c>. An unknown
/// table is named once, by the table; the keys inside it are not listed.</param>
/// <param name="Line">1-based line where the path first appears in the file. 0 means there is no line: the
/// entry is the store's note that the check itself could not run (it fails closed), not a key.</param>
public sealed record UnknownConfigKey(string Path, int Line)
{
    /// <summary>The form shown to people: <c>hosts.nas.mount.drve (line 14)</c>.</summary>
    public override string ToString() => Line > 0 ? $"{Path} (line {Line})" : Path;

    /// <summary>Every key in <paramref name="keys"/> in one line, in file order.</summary>
    public static string Describe(IEnumerable<UnknownConfigKey> keys)
    {
        ArgumentNullException.ThrowIfNull(keys);
        return string.Join(", ", keys.Select(k => k.ToString()));
    }
}
