namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Names the addresses Ghidra left as raw numbers, using the same metadata the C# came from.
/// </summary>
/// <remarks>
/// Two kinds survive a fully seeded run. A call to an address the metadata does not cover
/// prints as <c>func_0x0290a820</c>: most are IL2CPP's own runtime helpers, which live in
/// <c>.text</c> and are named nowhere, though some are managed methods reached through a
/// thunk. A load from the global offset table prints as <c>PTR_DAT_05ebd090</c>, and behind
/// it is a string, a type or a method the metadata names exactly.
///
/// Addresses arrive in Ghidra's space, which places the image at a base of its own choosing.
/// The base is measured rather than assumed — see <see cref="MeasureImageBase"/> — because
/// getting it wrong resolves every address to the wrong symbol rather than to none, and wrong
/// names are far worse than missing ones.
/// </remarks>
public sealed class GhidraSymbolTable
{
    private readonly Il2CppMarkerResolver resolver;
    private readonly ulong imageBase;

    public GhidraSymbolTable(Il2CppMarkerResolver resolver, ulong imageBase)
    {
        this.resolver = resolver;
        this.imageBase = imageBase;
    }

    public ulong ImageBase => imageBase;

    /// <summary>
    /// Recovers Ghidra's image base by pairing one decompiled function with its metadata.
    /// </summary>
    /// <remarks>
    /// Both sides name the same method, so their addresses differ by exactly the base. A
    /// single agreeing pair would be enough; several are checked and the value is accepted
    /// only if they all agree, which turns a coincidence into a contradiction instead of a
    /// silent wrong answer.
    ///
    /// Only names belonging to exactly one address are used. A generic method compiled once
    /// and shared by several instantiations appears under one name at several addresses, and
    /// pairing such a name with whichever address happened to be seen first yields a
    /// difference that is not the base — which, under the agreement rule, would reject a
    /// perfectly measurable base rather than mismeasure it, but reject it every time.
    /// </remarks>
    public static ulong? MeasureImageBase(IEnumerable<(string ManagedName, ulong GhidraAddress)> functions, Il2CppScriptIndex script)
    {
        Dictionary<string, ulong> byName = new(StringComparer.Ordinal);
        HashSet<string> repeated = new(StringComparer.Ordinal);
        foreach ((ulong address, string name) in script.Methods)
        {
            if (!byName.TryAdd(name, address) && byName[name] != address)
            {
                repeated.Add(name);
            }
        }

        foreach (string name in repeated)
        {
            byName.Remove(name);
        }

        ulong? agreed = null;
        int confirmations = 0;
        foreach ((string managedName, ulong ghidraAddress) in functions)
        {
            if (!byName.TryGetValue(managedName, out ulong metadataAddress) || ghidraAddress < metadataAddress)
            {
                continue;
            }

            ulong candidate = ghidraAddress - metadataAddress;
            if (agreed is null)
            {
                agreed = candidate;
                confirmations = 1;
            }
            else if (agreed == candidate)
            {
                confirmations++;
            }
            else
            {
                return null;
            }

            if (confirmations >= 8)
            {
                break;
            }
        }

        return agreed;
    }

    /// <summary>Names a call target, or returns null when the metadata does not cover it.</summary>
    public string? ResolveCall(ulong ghidraAddress)
    {
        if (ghidraAddress < imageBase)
        {
            return null;
        }

        MarkerResolution resolution = resolver.ResolveCallTarget(ghidraAddress - imageBase);
        return resolution.Kind switch
        {
            MarkerResolutionKind.ManagedMethod => ToCallExpression(resolution.Value),
            MarkerResolutionKind.RuntimeSymbol => resolution.Value,
            _ => null,
        };
    }

    /// <summary>
    /// Describes what a global-offset-table slot holds.
    /// </summary>
    /// <remarks>
    /// A string is returned as a C# literal because that is provably the value loaded. A type
    /// or method is returned as <c>TypeInfo(...)</c> or <c>MethodInfo(...)</c>: the slot holds
    /// a runtime descriptor, not the type itself, and spelling it <c>typeof(...)</c> would
    /// read as C# that was never written.
    /// </remarks>
    public string? ResolveData(ulong ghidraAddress)
    {
        if (ghidraAddress < imageBase)
        {
            return null;
        }

        MarkerResolution resolution = resolver.ResolveDataSlot(ghidraAddress - imageBase);
        return resolution.Kind switch
        {
            MarkerResolutionKind.StringLiteral => Il2CppMarkerResolver.ToCSharpLiteral(resolution.Value),
            MarkerResolutionKind.TypeMetadata => $"TypeInfo({TrimSuffix(resolution.Value, "_TypeInfo")})",
            MarkerResolutionKind.MethodMetadata => $"MethodInfo({resolution.Value})",
            MarkerResolutionKind.ManagedMethod => ToCallExpression(resolution.Value),
            _ => null,
        };
    }

    /// <summary>Turns <c>Type$$Method</c> into the <c>Type.Method</c> a reader expects.</summary>
    private static string ToCallExpression(string managedName)
    {
        int separator = managedName.IndexOf("$$", StringComparison.Ordinal);
        if (separator <= 0)
        {
            return managedName;
        }

        string declaringType = managedName[..separator];
        int lastDot = declaringType.LastIndexOf('.');
        string shortType = lastDot < 0 ? declaringType : declaringType[(lastDot + 1)..];
        return $"{shortType}.{managedName[(separator + 2)..]}";
    }

    private static string TrimSuffix(string value, string suffix) =>
        value.EndsWith(suffix, StringComparison.Ordinal) ? value[..^suffix.Length] : value;
}
