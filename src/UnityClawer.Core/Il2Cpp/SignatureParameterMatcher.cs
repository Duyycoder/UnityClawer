namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Picks which compiled overload a C# declaration is, from Il2CppDumper's C signatures.
/// </summary>
/// <remarks>
/// A metadata symbol like <c>Card$$Score</c> names every overload alike, so the C prototype
/// beside each address is the only thing that tells them apart. Parameters are compared by
/// count first, then by type: primitives must agree exactly, and a reference or struct type
/// must appear by its simple name in the mangled C type. Where the two spellings cannot be
/// compared — an enum, which the C side lowers to its underlying integer — the parameter is
/// neither evidence for nor against. An answer is given only when exactly one candidate has
/// no contradiction, because attaching the wrong overload's body is worse than attaching none.
/// </remarks>
public static class SignatureParameterMatcher
{
    private static readonly Dictionary<string, string> Primitives = new(StringComparer.Ordinal)
    {
        ["bool"] = "bool", ["byte"] = "uint8_t", ["sbyte"] = "int8_t", ["short"] = "int16_t",
        ["ushort"] = "uint16_t", ["int"] = "int32_t", ["uint"] = "uint32_t", ["long"] = "int64_t",
        ["ulong"] = "uint64_t", ["float"] = "float", ["double"] = "double", ["char"] = "uint16_t",
        ["IntPtr"] = "intptr_t", ["nint"] = "intptr_t",
    };

    private static readonly HashSet<string> CPrimitives = [.. Primitives.Values, "Il2CppChar", "uintptr_t"];

    /// <summary>C# keyword to the System type name Il2CppDumper uses inside array and generic names.</summary>
    private static readonly Dictionary<string, string> SystemNames = new(StringComparer.Ordinal)
    {
        ["bool"] = "Boolean", ["byte"] = "Byte", ["sbyte"] = "SByte", ["short"] = "Int16", ["ushort"] = "UInt16",
        ["int"] = "Int32", ["uint"] = "UInt32", ["long"] = "Int64", ["ulong"] = "UInt64", ["float"] = "Single",
        ["double"] = "Double", ["char"] = "Char", ["string"] = "String", ["object"] = "Object",
    };

    /// <summary>Returns the address of the single matching candidate, or null.</summary>
    public static ulong? Match(string csharpParameters, IReadOnlyList<(ulong Address, string Signature)> candidates)
    {
        List<string> wanted = JoinDecimalCommas(SplitTopLevel(csharpParameters)).Select(CSharpType).ToList();

        // A name seen anywhere as "X_o*" is a class, so it can never be an enum lowered to an int.
        HashSet<string> classes = new(StringComparer.Ordinal);
        foreach ((_, string signature) in candidates)
        {
            foreach (string type in CParameterTypes(signature) ?? [])
            {
                string bare = type.Replace("const ", string.Empty, StringComparison.Ordinal).Trim();
                if (bare.EndsWith("_o*", StringComparison.Ordinal))
                {
                    string stem = bare[..^3];
                    classes.Add(stem[(stem.LastIndexOf('_') + 1)..]);
                }
            }
        }

        ulong? found = null;
        foreach ((ulong address, string signature) in candidates)
        {
            List<string>? actual = CParameterTypes(signature);
            if (actual is null || actual.Count != wanted.Count)
            {
                continue;
            }

            bool contradicted = false;
            for (int index = 0; index < wanted.Count && !contradicted; index++)
            {
                contradicted = Contradicts(wanted[index], actual[index], classes);
            }

            if (contradicted)
            {
                continue;
            }

            if (found is not null && found != address)
            {
                return null;
            }

            found = address;
        }

        return found;
    }

    /// <summary>Whether a C# parameter list and a C prototype take the same number of arguments.</summary>
    public static bool SameCount(string csharpParameters, string signature) =>
        CParameterTypes(signature)?.Count == JoinDecimalCommas(SplitTopLevel(csharpParameters)).Count;

    private static bool Contradicts(string csharp, string c, HashSet<string> classes)
    {
        string bare = c.Replace("const ", string.Empty, StringComparison.Ordinal).TrimEnd('*', ' ');

        // "T?" is Nullable<T>, a struct of its own; never the bare T it wraps.
        if (csharp.StartsWith('?'))
        {
            return !bare.Contains("Nullable_", StringComparison.Ordinal);
        }

        // A multidimensional array has no element-typed C name worth trusting; it is at least an array.
        if (csharp == "[,]")
        {
            return !bare.Contains("array", StringComparison.OrdinalIgnoreCase);
        }

        if (Primitives.TryGetValue(csharp, out string? primitive))
        {
            return bare != primitive && !(csharp == "char" && bare == "Il2CppChar");
        }

        if (csharp.EndsWith("[]", StringComparison.Ordinal))
        {
            string element = csharp[..^2];
            element = SystemNames.GetValueOrDefault(element, element);
            return !bare.EndsWith("_array", StringComparison.Ordinal)
                || !("_" + bare).Contains("_" + element + "_array", StringComparison.Ordinal);
        }

        if (csharp == "object")
        {
            return !bare.EndsWith("Object", StringComparison.Ordinal) && !bare.EndsWith("Object_o", StringComparison.Ordinal);
        }

        if (CPrimitives.Contains(bare))
        {
            // Only an enum is lowered to an integer, and an enum is never a known class.
            return csharp == "string" || classes.Contains(csharp);
        }

        string simple = csharp == "string" ? "String" : csharp;
        return !("_" + bare + "_").Contains("_" + simple + "_", StringComparison.Ordinal);
    }

    /// <summary>The C# parameter's type reduced to a simple name: modifiers, generics, defaults and namespace dropped.</summary>
    private static string CSharpType(string parameter)
    {
        string text = parameter.Split('=')[0].Trim();
        foreach (string modifier in new[] { "ref ", "out ", "in ", "params ", "this ", "scoped " })
        {
            if (text.StartsWith(modifier, StringComparison.Ordinal))
            {
                text = text[modifier.Length..].TrimStart();
            }
        }

        while (text.StartsWith('['))
        {
            text = text[(text.IndexOf(']') + 1)..].TrimStart();
        }

        int nameStart = text.LastIndexOf(' ');
        string type = nameStart < 0 ? text : text[..nameStart].Trim();
        if (type.Contains("[,", StringComparison.Ordinal))
        {
            return "[,]";
        }

        bool nullable = type.EndsWith('?');
        bool array = type.EndsWith("[]", StringComparison.Ordinal);
        int generic = type.IndexOf('<');
        if (generic >= 0)
        {
            type = type[..generic];
        }

        type = type.TrimEnd('?', '[', ']', '*');
        type = type[(type.LastIndexOf('.') + 1)..];
        return nullable ? "?" + type : array ? type + "[]" : type;
    }

    /// <summary>Parameter types of a C prototype, without the receiver and the trailing MethodInfo.</summary>
    private static List<string>? CParameterTypes(string signature)
    {
        int open = signature.IndexOf('(');
        int close = signature.LastIndexOf(')');
        if (open < 0 || close < open)
        {
            return null;
        }

        List<string> types = [];
        foreach (string parameter in SplitTopLevel(signature[(open + 1)..close]))
        {
            int nameStart = parameter.LastIndexOfAny([' ', '*']);
            string name = parameter[(nameStart + 1)..];
            string type = parameter[..(nameStart + 1)].Trim();
            if (name == "__this" || (type.StartsWith("const MethodInfo", StringComparison.Ordinal) && name == "method"))
            {
                continue;
            }

            types.Add(type);
        }

        return types;
    }

    /// <summary>
    /// Rejoins a default value written with a decimal comma (<c>float d = 0,05</c>), which the
    /// split tore in two. Every real parameter is "Type name", so a piece with no space is a tail.
    /// </summary>
    private static List<string> JoinDecimalCommas(List<string> parts)
    {
        List<string> joined = [];
        foreach (string part in parts)
        {
            if (joined.Count > 0 && !part.Contains(' ', StringComparison.Ordinal))
            {
                joined[^1] += "," + part;
            }
            else
            {
                joined.Add(part);
            }
        }

        return joined;
    }

    private static List<string> SplitTopLevel(string text)
    {
        List<string> parts = [];
        int depth = 0;
        int start = 0;
        for (int index = 0; index < text.Length; index++)
        {
            depth += text[index] switch { '<' or '(' or '[' => 1, '>' or ')' or ']' => -1, _ => 0 };
            if (text[index] == ',' && depth == 0)
            {
                parts.Add(text[start..index].Trim());
                start = index + 1;
            }
        }

        string last = text[start..].Trim();
        if (last.Length > 0)
        {
            parts.Add(last);
        }

        return parts;
    }
}
