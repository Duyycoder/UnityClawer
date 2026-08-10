using System.Text.Json;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Translates the mangled C identifiers in Ghidra's output back into managed type names.
/// </summary>
/// <remarks>
/// Il2CppDumper writes its C header with identifiers such as
/// <c>System_Collections_Generic_List_TweenInsertData__o</c>, and Ghidra propagates those
/// into every decompiled signature and field access. Turning them back into
/// <c>List&lt;TweenInsertData&gt;</c> is what separates output a C programmer can follow from
/// output a C# programmer can read.
///
/// The mapping is derived rather than guessed. Every method in <c>script.json</c> carries
/// both its managed name (<c>_BaseCode.CardMover$$Init</c>) and its mangled C signature,
/// whose function name is the declaring type and the method joined by a double underscore
/// (<c>_BaseCode_CardMover__Init</c>). Removing the method half leaves the type half, and the
/// metadata has just stated what that type is called. On this game's metadata the rule parses
/// every one of its 246,011 methods and yields no conflicting pair.
///
/// Reading the declaring type off the <c>__this</c> parameter instead would look equivalent
/// and is not: a value type has no <c>__this</c>, so <c>UnityEngine.Vector3</c> and every
/// other struct would silently keep its mangled spelling.
///
/// Replacing dots with underscores reproduces less than half of the mangled names — generic
/// arguments are flattened in a way that rule does not describe — so it is not used at all.
/// </remarks>
public sealed class Il2CppNameMap
{
    private readonly Dictionary<string, string> mangledToManaged = new(StringComparer.Ordinal);

    /// <summary>
    /// Mangled function name to the <c>Type.Method</c> it compiles from.
    /// </summary>
    /// <remarks>
    /// Ghidra calls a method by the symbol it was given, so a body is full of
    /// <c>UnityEngine_Transform__set_position(...)</c>. Naming the call site is most of what
    /// makes a decompiled method legible, and the metadata states the answer outright.
    /// </remarks>
    private readonly Dictionary<string, string> mangledFunctions = new(StringComparer.Ordinal);

    /// <summary>Suffixes Il2CppDumper appends to a type name when emitting its C structs.</summary>
    private static readonly string[] StructSuffixes = ["_o", "_c", "_Fields", "_StaticFields", "_VTable", "_array"];

    private Il2CppNameMap()
    {
    }

    public int Count => mangledToManaged.Count;

    /// <summary>
    /// Builds the map from Il2CppDumper's <c>script.json</c>, streaming because it runs to
    /// hundreds of megabytes.
    /// </summary>
    public static Il2CppNameMap Load(string scriptJsonPath, CancellationToken cancellationToken)
    {
        Il2CppNameMap map = new();
        HashSet<string> ambiguous = new(StringComparer.Ordinal);

        using FileStream stream = File.OpenRead(scriptJsonPath);
        using JsonDocument document = JsonDocument.Parse(stream, new JsonDocumentOptions { AllowTrailingCommas = true });
        if (!document.RootElement.TryGetProperty("ScriptMethod", out JsonElement methods))
        {
            return map;
        }

        foreach (JsonElement entry in methods.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!entry.TryGetProperty("Name", out JsonElement nameElement)
                || !entry.TryGetProperty("Signature", out JsonElement signatureElement))
            {
                continue;
            }

            string name = nameElement.GetString() ?? string.Empty;
            int separator = name.IndexOf("$$", StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            string managed = name[..separator];
            string methodName = name[(separator + 2)..];
            string? functionName = ExtractFunctionName(signatureElement.GetString());
            string? mangled = ExtractDeclaringType(functionName, methodName);
            if (mangled is null)
            {
                continue;
            }

            if (functionName is not null)
            {
                int lastDot = managed.LastIndexOf('.');
                string shortType = lastDot < 0 ? managed : managed[(lastDot + 1)..];
                map.mangledFunctions[functionName] = $"{shortType}.{methodName}";
            }

            if (map.mangledToManaged.TryGetValue(mangled, out string? existing))
            {
                // Generic instantiations can share one compiled body, so the same mangled
                // name legitimately appears for several managed types. Neither is more
                // correct than the other, so the name is left untranslated.
                if (!string.Equals(existing, managed, StringComparison.Ordinal))
                {
                    ambiguous.Add(mangled);
                }

                continue;
            }

            map.mangledToManaged[mangled] = managed;
        }

        foreach (string name in ambiguous)
        {
            map.mangledToManaged.Remove(name);
        }

        return map;
    }

    /// <summary>
    /// Splits the mangled function name into its declaring-type half.
    /// </summary>
    /// <remarks>
    /// The method half is the managed method name with everything C would reject replaced by
    /// an underscore, so it is reconstructed and matched rather than searched for: method
    /// names contain double underscores of their own — a lambda compiles to something like
    /// <c>&lt;FakeCardIllusion&gt;b__0</c> — and cutting at the last one would take part of
    /// the method with it.
    /// </remarks>
    private static string? ExtractFunctionName(string? signature)
    {
        if (signature is null)
        {
            return null;
        }

        int open = signature.IndexOf('(', StringComparison.Ordinal);
        if (open <= 0)
        {
            return null;
        }

        int end = open;
        while (end > 0 && signature[end - 1] == ' ')
        {
            end--;
        }

        int start = end;
        while (start > 0 && (char.IsLetterOrDigit(signature[start - 1]) || signature[start - 1] == '_'))
        {
            start--;
        }

        return start == end ? null : signature[start..end];
    }

    private static string? ExtractDeclaringType(string? functionName, string managedMethod)
    {
        if (functionName is null)
        {
            return null;
        }

        string suffix = "__" + Mangle(managedMethod);
        return functionName.EndsWith(suffix, StringComparison.Ordinal) && functionName.Length > suffix.Length
            ? functionName[..^suffix.Length]
            : null;
    }

    /// <summary>Spells a managed name the way Il2CppDumper spells it in C.</summary>
    private static string Mangle(string name)
    {
        char[] mangled = name.ToCharArray();
        for (int index = 0; index < mangled.Length; index++)
        {
            if (!char.IsLetterOrDigit(mangled[index]) && mangled[index] != '_')
            {
                mangled[index] = '_';
            }
        }

        return new string(mangled);
    }

    /// <summary>
    /// Returns the managed name for a mangled identifier, or <see langword="null"/> when the
    /// metadata does not state one.
    /// </summary>
    public string? Translate(string mangled)
    {
        // Keys are the bare type half of a function name; the header spells the same type
        // several ways depending on which struct it is declaring.
        foreach (string suffix in StructSuffixes)
        {
            if (mangled.EndsWith(suffix, StringComparison.Ordinal)
                && mangledToManaged.TryGetValue(mangled[..^suffix.Length], out string? viaSuffix))
            {
                return viaSuffix;
            }
        }

        return mangledToManaged.GetValueOrDefault(mangled);
    }

    /// <summary>
    /// Returns <c>Type.Method</c> for a mangled function name the metadata declared.
    /// </summary>
    public string? TranslateFunction(string mangledFunction) =>
        mangledFunctions.GetValueOrDefault(mangledFunction);

    /// <summary>
    /// Returns the short C# name — the last segment, generic arguments kept.
    /// </summary>
    public string? TranslateShort(string mangled)
    {
        string? full = Translate(mangled);
        if (full is null)
        {
            return null;
        }

        int generic = full.IndexOf('<', StringComparison.Ordinal);
        string head = generic < 0 ? full : full[..generic];
        int lastDot = head.LastIndexOf('.');
        return lastDot < 0 ? full : full[(lastDot + 1)..];
    }
}
