using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

public sealed record Il2CppField(string Name, string DeclaredType, uint Offset, bool IsStatic);

public sealed record Il2CppTypeInfo(string FullName, string? BaseType, bool IsValueType)
{
    public List<Il2CppField> Fields { get; } = [];
}

/// <summary>
/// Field offsets per type, parsed from Il2CppDumper's <c>dump.cs</c>.
/// </summary>
/// <remarks>
/// Cpp2IL describes field access as <c>[local @ REG (Type)+OFFSET]</c> without a
/// field name, because the name only exists in metadata. This index turns that
/// pair back into a name, walking base types (runtime offsets are absolute) and
/// descending into inline value-type fields so an offset landing mid-struct
/// still resolves, e.g. <c>Vector2 size</c> at 0x1F0 makes 0x1F4 <c>size.y</c>.
/// </remarks>
public sealed partial class Il2CppTypeLayout
{
    private readonly Dictionary<string, Il2CppTypeInfo> types = new(StringComparer.Ordinal);

    /// <summary>
    /// Short name to type, for the unqualified names <c>dump.cs</c> uses in field and
    /// base-type positions. Names shared by several types map to null and are treated
    /// as unresolvable rather than guessed.
    /// </summary>
    private readonly Dictionary<string, Il2CppTypeInfo?> shortNames = new(StringComparer.Ordinal);

    private Il2CppTypeLayout()
    {
    }

    public int TypeCount => types.Count;

    [GeneratedRegex(@"^// Namespace: (?<ns>.*)$")]
    private static partial Regex NamespaceLine();

    [GeneratedRegex(@"^(?:[\w]+ )*(?<kind>class|struct|interface|enum) (?<name>[^\s:{]+)(?:\s*:\s*(?<bases>[^{]+?))?\s*(?://.*)?$")]
    private static partial Regex TypeLine();

    [GeneratedRegex(@"^\t(?<decl>[^;=]+?)\s+(?<name>\w+)(?:\s*=[^;]*)?;\s*//\s*0x(?<offset>[0-9A-Fa-f]+)\s*$")]
    private static partial Regex FieldLine();

    public static Il2CppTypeLayout Load(string dumpCsPath)
    {
        Il2CppTypeLayout layout = new();
        string currentNamespace = string.Empty;
        Il2CppTypeInfo? current = null;

        using StreamReader reader = new(dumpCsPath);
        while (reader.ReadLine() is { } line)
        {
            Match namespaceMatch = NamespaceLine().Match(line);
            if (namespaceMatch.Success)
            {
                currentNamespace = namespaceMatch.Groups["ns"].Value.Trim();
                continue;
            }

            if (line.Length > 0 && line[0] != '\t' && line[0] != '[' && line[0] != '{' && line[0] != '}')
            {
                Match typeMatch = TypeLine().Match(line);
                if (typeMatch.Success)
                {
                    string name = typeMatch.Groups["name"].Value;
                    string fullName = currentNamespace.Length == 0 ? name : $"{currentNamespace}.{name}";
                    string? baseType = null;
                    if (typeMatch.Groups["bases"].Success)
                    {
                        // The first entry is the base class; interfaces follow and are not laid out.
                        baseType = SplitTopLevel(typeMatch.Groups["bases"].Value).FirstOrDefault()?.Trim();
                    }

                    current = new Il2CppTypeInfo(fullName, baseType, typeMatch.Groups["kind"].Value == "struct");
                    string key = Normalize(fullName);
                    layout.types[key] = current;
                    layout.Register(key, current);
                    continue;
                }
            }

            if (current is null)
            {
                continue;
            }

            Match fieldMatch = FieldLine().Match(line);
            if (!fieldMatch.Success)
            {
                continue;
            }

            string declaration = fieldMatch.Groups["decl"].Value.Trim();
            bool isStatic = declaration.Contains("static ", StringComparison.Ordinal)
                || declaration.Contains("const ", StringComparison.Ordinal);
            current.Fields.Add(new Il2CppField(
                fieldMatch.Groups["name"].Value,
                StripModifiers(declaration),
                Convert.ToUInt32(fieldMatch.Groups["offset"].Value, 16),
                isStatic));
        }

        return layout;
    }

    /// <summary>
    /// Resolves an instance offset to a dotted field path, or null when nothing matches.
    /// </summary>
    public string? ResolveInstanceField(string typeName, uint offset)
    {
        string? path = ResolveCore(typeName, offset, depth: 0);
        return path;
    }

    /// <summary>
    /// Records a type under its short name, marking the entry ambiguous on collision.
    /// </summary>
    private void Register(string key, Il2CppTypeInfo type)
    {
        int lastDot = key.LastIndexOf('.');
        if (lastDot < 0 || lastDot == key.Length - 1)
        {
            return;
        }

        string shortName = key[(lastDot + 1)..];
        shortNames[shortName] = shortNames.ContainsKey(shortName) ? null : type;
    }

    /// <summary>
    /// Looks a type up by full name, falling back to an unambiguous short name because
    /// <c>dump.cs</c> writes field and base types unqualified.
    /// </summary>
    private Il2CppTypeInfo? Find(string typeName)
    {
        string key = Normalize(typeName);
        if (types.TryGetValue(key, out Il2CppTypeInfo? exact))
        {
            return exact;
        }

        return key.Contains('.', StringComparison.Ordinal) ? null : shortNames.GetValueOrDefault(key);
    }

    private string? ResolveCore(string typeName, uint offset, int depth)
    {
        if (depth > 4)
        {
            return null;
        }

        Il2CppTypeInfo? type = Find(typeName);
        int guard = 0;
        while (type is not null && guard++ < 32)
        {
            Il2CppField? exact = type.Fields.FirstOrDefault(field => !field.IsStatic && field.Offset == offset);
            if (exact is not null)
            {
                return exact.Name;
            }

            // An offset inside an inline value-type field: descend using the struct's own layout.
            Il2CppField? container = type.Fields
                .Where(field => !field.IsStatic && field.Offset < offset)
                .OrderByDescending(field => field.Offset)
                .FirstOrDefault();
            if (container is not null && Find(container.DeclaredType) is { IsValueType: true })
            {
                string? inner = ResolveCore(container.DeclaredType, offset - container.Offset, depth + 1);
                if (inner is not null)
                {
                    return $"{container.Name}.{inner}";
                }
            }

            type = type.BaseType is null ? null : Find(type.BaseType);
        }

        return null;
    }

    /// <summary>Drops generic arguments and arity so <c>List`1&lt;T&gt;</c> matches <c>List</c>.</summary>
    private static string Normalize(string typeName)
    {
        int cut = typeName.IndexOfAny(['<', '`']);
        string trimmed = cut < 0 ? typeName : typeName[..cut];
        return trimmed.Trim().TrimEnd('[', ']', '*', '&');
    }

    private static string StripModifiers(string declaration)
    {
        string[] parts = declaration.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        for (int index = parts.Length - 1; index >= 0; index--)
        {
            if (!IsModifier(parts[index]))
            {
                return parts[index];
            }
        }

        return declaration;
    }

    private static bool IsModifier(string token) => token is "public" or "private" or "protected" or "internal"
        or "static" or "readonly" or "const" or "volatile" or "extern" or "unsafe" or "new" or "fixed";

    private static IEnumerable<string> SplitTopLevel(string value)
    {
        int depth = 0;
        int start = 0;
        for (int index = 0; index < value.Length; index++)
        {
            char character = value[index];
            if (character is '<' or '[')
            {
                depth++;
            }
            else if (character is '>' or ']')
            {
                depth--;
            }
            else if (character == ',' && depth == 0)
            {
                yield return value[start..index];
                start = index + 1;
            }
        }

        if (start < value.Length)
        {
            yield return value[start..];
        }
    }
}
