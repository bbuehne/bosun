using System.Reflection;
using Tomlyn.Parsing;
using Tomlyn.Serialization;
using Tomlyn.Syntax;

namespace Bosun.Configuration;

/// <summary>
/// Finds the tables and keys in <c>hosts.toml</c> text that the raw configuration model
/// (<c>ConfigRawModel.cs</c>) does not map (bs-0vp). Tomlyn's deserializer accepts them silently, and
/// <see cref="HostConfigTomlWriter"/> then drops them on the next host-editor save.
/// </summary>
/// <remarks>
/// <para>
/// <b>One source of truth.</b> The set of known keys is read by reflection from the
/// <see cref="TomlPropertyNameAttribute"/> names on <c>BosunConfigRaw</c> and the classes it reaches. A
/// new key added to the raw model is known here with no second edit; a key the model lacks is reported
/// here whatever the docs say. There is no hand-kept list to fall out of step. The one exception is a key
/// Bosun used to have: <see cref="RetiredTomlKeyAttribute"/> on the raw class of its table keeps it, and
/// anything written below it, from being reported there (bs-t1u3, bs-06jr).
/// </para>
/// <para>
/// <b>Line numbers</b> come from Tomlyn's syntax tree (<see cref="SyntaxParser"/>), which the deserializer
/// does not expose. The text is parsed a second time for this; the file is tiny and loads are rare. The
/// finder is a pure function of the text. It assumes <see cref="ConfigParser"/> has already accepted the
/// text. For text that does not parse it returns a single "could not check" entry (line 0) rather than
/// nothing, so it fails closed like a check that throws.
/// </para>
/// <para>
/// <b>What is reported.</b> A path is walked from the root against the schema, one segment at a time, and
/// is reported as the prefix ending at the first segment the schema does not know. So
/// <c>[hosts.nas.extra]</c> with two keys inside reports <c>hosts.nas.extra</c> once, and a misspelt
/// <c>drve</c> under <c>[hosts.nas.mount]</c> reports <c>hosts.nas.mount.drve</c>. The segment directly
/// under <c>hosts</c> is a host key the user chose, so it is never unknown. Tables, dotted keys and
/// inline tables are all walked.
/// </para>
/// </remarks>
internal static class UnknownConfigKeyFinder
{
    private static readonly SchemaNode Schema = Describe(typeof(BosunConfigRaw));

    /// <summary>Unknown tables and keys in <paramref name="tomlText"/>, in file order, each path once.</summary>
    public static IReadOnlyList<UnknownConfigKey> Find(string tomlText, string sourceName = "hosts.toml")
    {
        ArgumentNullException.ThrowIfNull(tomlText);

        var document = SyntaxParser.Parse(tomlText, sourceName, validate: false);
        if (document.HasErrors)
        {
            // The store only asks after ConfigParser accepted the text, so this should not happen. If it
            // does, fail closed like a throwing check (HostConfigStore.FindUnknownKeys): an empty answer
            // would let a host-editor save delete keys nobody looked at.
            return [new UnknownConfigKey(
                "(could not check hosts.toml for unknown keys: the TOML syntax parser reported errors)", 0)];
        }

        var found = new List<UnknownConfigKey>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Visit(IReadOnlyList<string> path, int line)
        {
            if (FirstUnknownPrefix(path) is not { } unknown)
            {
                return;
            }

            var display = Display(unknown);
            if (seen.Add(display))
            {
                found.Add(new UnknownConfigKey(display, line));
            }
        }

        void VisitKeyValue(IReadOnlyList<string> prefix, KeyValueSyntax keyValue)
        {
            if (keyValue.Key is null)
            {
                return;
            }

            var path = prefix.Concat(Segments(keyValue.Key)).ToArray();
            Visit(path, LineOf(keyValue.Key));

            if (keyValue.Value is InlineTableSyntax inline)
            {
                foreach (var item in inline.Items)
                {
                    if (item.KeyValue is not null)
                    {
                        VisitKeyValue(path, item.KeyValue);
                    }
                }
            }
        }

        foreach (var keyValue in document.KeyValues)
        {
            VisitKeyValue([], keyValue);
        }

        foreach (var table in document.Tables)
        {
            if (table.Name is null)
            {
                continue;
            }

            var tablePath = Segments(table.Name);
            Visit(tablePath, LineOf(table.Name));

            foreach (var keyValue in table.Items)
            {
                VisitKeyValue(tablePath, keyValue);
            }
        }

        return found;
    }

    /// <summary>The shortest prefix of <paramref name="path"/> that ends on a segment the schema does not
    /// know, or <see langword="null"/> when every segment is known.</summary>
    private static string[]? FirstUnknownPrefix(IReadOnlyList<string> path)
    {
        var node = Schema;
        for (var i = 0; i < path.Count; i++)
        {
            switch (node)
            {
                case TableSchema table:
                    if (!table.Properties.TryGetValue(path[i], out var child))
                    {
                        return path.Take(i + 1).ToArray();
                    }

                    node = child;
                    break;

                case KeyedTablesSchema keyed:
                    // This segment is a name the user chose (a host key): never unknown.
                    node = keyed.Value;
                    break;

                default:
                    // A key below a plain value (`drive.x = 1`): the deserializer reports that as a type
                    // error, which is the loader's business, not an unknown key.
                    return null;
            }
        }

        return null;
    }

    private static string[] Segments(KeySyntax key)
    {
        var segments = new List<string>();
        if (SegmentText(key.Key) is { } first)
        {
            segments.Add(first);
        }

        foreach (var dotted in key.DotKeys)
        {
            if (SegmentText(dotted.Key) is { } next)
            {
                segments.Add(next);
            }
        }

        return [.. segments];
    }

    private static string? SegmentText(SyntaxNode? node) => node switch
    {
        BareKeySyntax bare => bare.Key?.Text,
        StringValueSyntax quoted => quoted.Value,
        _ => null,
    };

    // Tomlyn's TextPosition is zero-based; anything shown to a person is one-based.
    private static int LineOf(KeySyntax key) => key.Span.Start.Line + 1;

    private static string Display(IEnumerable<string> segments) =>
        string.Join('.', segments.Select(s => IsBareKey(s) ? s : $"\"{s}\""));

    private static bool IsBareKey(string segment) =>
        segment.Length > 0 && segment.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');

    // ------------------------------------------------------------------------------------------
    // Schema, derived from the raw model
    // ------------------------------------------------------------------------------------------

    private abstract record SchemaNode;

    /// <summary>A value (string, number, bool, list): nothing below it to check.</summary>
    private sealed record LeafSchema : SchemaNode;

    /// <summary>A table with a fixed set of keys.</summary>
    private sealed record TableSchema(IReadOnlyDictionary<string, SchemaNode> Properties) : SchemaNode;

    /// <summary>A table whose keys are chosen by the user (<c>hosts</c>); each holds a <see cref="Value"/>.</summary>
    private sealed record KeyedTablesSchema(SchemaNode Value) : SchemaNode;

    private static SchemaNode Describe(Type type)
    {
        var target = Nullable.GetUnderlyingType(type) ?? type;

        if (target.IsGenericType
            && target.GetGenericTypeDefinition() == typeof(Dictionary<,>)
            && target.GetGenericArguments()[0] == typeof(string))
        {
            return new KeyedTablesSchema(Describe(target.GetGenericArguments()[1]));
        }

        var properties = new Dictionary<string, SchemaNode>(StringComparer.Ordinal);
        foreach (var property in target.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.GetCustomAttribute<TomlPropertyNameAttribute>() is { } name)
            {
                properties[name.Name] = Describe(property.PropertyType);
            }
        }

        // A leaf, so a table or dotted keys written under the retired name are not reported either.
        foreach (var retired in target.GetCustomAttributes<RetiredTomlKeyAttribute>())
        {
            properties.Add(retired.Name, new LeafSchema());
        }

        return properties.Count == 0 ? new LeafSchema() : new TableSchema(properties);
    }
}
