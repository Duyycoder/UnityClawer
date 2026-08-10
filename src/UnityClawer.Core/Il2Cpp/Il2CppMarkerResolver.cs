using System.Text;

namespace UnityClawer.Core.Il2Cpp;

public enum MarkerResolutionKind
{
    Unresolved,
    StringLiteral,
    TypeMetadata,
    MethodMetadata,
    ManagedMethod,
    RuntimeSymbol,
    Field,
    RuntimeStruct,
}

public sealed record MarkerResolution(MarkerResolutionKind Kind, string Value)
{
    public static readonly MarkerResolution Unresolved = new(MarkerResolutionKind.Unresolved, string.Empty);

    public bool Ok => Kind != MarkerResolutionKind.Unresolved;
}

/// <summary>
/// Turns the addresses Cpp2IL leaves behind into names, literals and field paths.
/// </summary>
/// <remarks>
/// A data address in Cpp2IL output is the address of a GOT slot, not of the data.
/// Resolution therefore runs the loader's step first — apply the relative
/// relocation — and only then looks the resulting address up in Il2CppDumper's
/// tables. Call addresses are already final and are matched directly.
/// </remarks>
public sealed class Il2CppMarkerResolver
{
    private readonly ElfImage image;
    private readonly Il2CppScriptIndex script;
    private readonly Il2CppTypeLayout layout;

    public Il2CppMarkerResolver(ElfImage image, Il2CppScriptIndex script, Il2CppTypeLayout layout)
    {
        this.image = image;
        this.script = script;
        this.layout = layout;
    }

    /// <summary>Resolves a data load through the relocation table.</summary>
    public MarkerResolution ResolveDataSlot(ulong slotAddress)
    {
        // Some loads already point at the data; try both, relocated first.
        foreach (ulong candidate in Candidates(slotAddress))
        {
            if (script.Strings.TryGetValue(candidate, out string? literal))
            {
                return new MarkerResolution(MarkerResolutionKind.StringLiteral, literal);
            }

            if (script.Metadata.TryGetValue(candidate, out string? metadata))
            {
                return new MarkerResolution(MarkerResolutionKind.TypeMetadata, metadata);
            }

            if (script.MetadataMethods.TryGetValue(candidate, out string? metadataMethod))
            {
                return new MarkerResolution(MarkerResolutionKind.MethodMetadata, TrimMethodPrefix(metadataMethod));
            }

            if (script.Methods.TryGetValue(candidate, out string? method))
            {
                return new MarkerResolution(MarkerResolutionKind.ManagedMethod, method);
            }
        }

        return MarkerResolution.Unresolved;
    }

    /// <summary>Resolves a call target address to a managed method or an exported runtime symbol.</summary>
    public MarkerResolution ResolveCallTarget(ulong address)
    {
        if (script.Methods.TryGetValue(address, out string? method))
        {
            return new MarkerResolution(MarkerResolutionKind.ManagedMethod, method);
        }

        if (image.DynamicSymbols.TryGetValue(address, out string? symbol))
        {
            return new MarkerResolution(MarkerResolutionKind.RuntimeSymbol, symbol);
        }

        // A call through the PLT lands on a stub; follow its relocation to the real target.
        if (image.TryResolveSlot(address, out ulong indirect)
            && script.Methods.TryGetValue(indirect, out string? indirectMethod))
        {
            return new MarkerResolution(MarkerResolutionKind.ManagedMethod, indirectMethod);
        }

        return MarkerResolution.Unresolved;
    }

    /// <summary>Resolves an instance field access described as a type plus a byte offset.</summary>
    public MarkerResolution ResolveField(string? typeName, uint offset)
    {
        if (string.IsNullOrWhiteSpace(typeName))
        {
            return MarkerResolution.Unresolved;
        }

        MarkerResolution runtime = ResolveRuntimeStruct(typeName, offset);
        if (runtime.Ok)
        {
            return runtime;
        }

        string? path = layout.ResolveInstanceField(typeName, offset);
        return path is null
            ? MarkerResolution.Unresolved
            : new MarkerResolution(MarkerResolutionKind.Field, $"{typeName}.{path}");
    }

    /// <summary>
    /// Names offsets that belong to the IL2CPP runtime object headers rather than to
    /// managed fields.
    /// </summary>
    /// <remarks>
    /// Cpp2IL types these accesses as <c>System.Object</c>, <c>System.Array</c> or
    /// <c>Il2CppClass&lt;T&gt;</c>, none of which have the field being read in metadata:
    /// the offsets are fixed by the runtime ABI, so they come from the ABI instead. The
    /// layout differs between 32-bit and 64-bit because every header slot is pointer-sized.
    /// </remarks>
    private MarkerResolution ResolveRuntimeStruct(string typeName, uint offset)
    {
        if (typeName.StartsWith("Il2CppClass<", StringComparison.Ordinal) && typeName.EndsWith('>'))
        {
            string inner = typeName["Il2CppClass<".Length..^1];
            return new MarkerResolution(
                MarkerResolutionKind.RuntimeStruct,
                $"Il2CppClass of {inner} (+0x{offset:X}: vtable/static storage)");
        }

        uint pointer = image.Is64Bit ? 8u : 4u;
        uint header = pointer * 2;
        string? member = typeName switch
        {
            "System.Object" when offset == 0 => "klass",
            "System.Object" when offset == pointer => "monitor",
            "System.Array" when offset == header => "bounds",
            "System.Array" when offset == header + pointer => "Length",
            "System.Array" when offset >= header + (pointer * 2) =>
                $"element storage (+0x{offset - header - (pointer * 2):X})",
            "System.String" when offset == header => "Length",
            "System.String" when offset >= header + 4 => $"chars (+0x{offset - header - 4:X})",
            _ => null,
        };

        return member is null
            ? MarkerResolution.Unresolved
            : new MarkerResolution(MarkerResolutionKind.RuntimeStruct, $"{typeName}.{member}");
    }

    private IEnumerable<ulong> Candidates(ulong slotAddress)
    {
        if (image.TryResolveSlot(slotAddress, out ulong relocated))
        {
            yield return relocated;
        }

        yield return slotAddress;
    }

    private static string TrimMethodPrefix(string name) =>
        name.StartsWith("Method$", StringComparison.Ordinal) ? name["Method$".Length..] : name;

    /// <summary>Renders a value as a C# string literal.</summary>
    public static string ToCSharpLiteral(string value)
    {
        StringBuilder builder = new(value.Length + 2);
        builder.Append('"');
        foreach (char character in value)
        {
            switch (character)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '\0':
                    builder.Append("\\0");
                    break;
                case '\a':
                    builder.Append("\\a");
                    break;
                case '\b':
                    builder.Append("\\b");
                    break;
                case '\f':
                    builder.Append("\\f");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                case '\v':
                    builder.Append("\\v");
                    break;
                default:
                    if (char.IsControl(character) || char.IsSurrogate(character))
                    {
                        builder.Append("\\u").Append(((int)character).ToString("X4"));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>Collapses a value to one readable line for use inside a comment.</summary>
    public static string ToCommentText(string value, int maximumLength = 160)
    {
        string flattened = value
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal)
            .Replace("\t", "\\t", StringComparison.Ordinal);
        StringBuilder builder = new(flattened.Length);
        foreach (char character in flattened)
        {
            builder.Append(char.IsControl(character) ? '.' : character);
        }

        string text = builder.ToString();
        return text.Length <= maximumLength ? text : string.Concat(text.AsSpan(0, maximumLength), "…");
    }
}
