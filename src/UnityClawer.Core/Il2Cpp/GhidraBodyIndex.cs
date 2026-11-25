using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// The translated Ghidra bodies, keyed by the managed method they belong to.
/// </summary>
/// <remarks>
/// Ghidra names a function after the metadata symbol, <c>_BaseCode.CardMover$$AttachToSlot</c>,
/// which is exactly the pair the recovered C# is organised by. Overloads collapse onto the
/// same key: the symbol carries no parameter types, so two methods differing only in their
/// arguments are indistinguishable here. Rather than pick one, the key is marked ambiguous
/// and neither is offered, because attaching one overload's body to the other would be a
/// silent, plausible-looking lie.
/// </remarks>
public sealed partial class GhidraBodyIndex
{
    private readonly Dictionary<string, TranslatedBody?> bodies = new(StringComparer.Ordinal);

    /// <summary>Bodies by the address Ghidra placed them at, for telling overloads apart.</summary>
    private readonly Dictionary<ulong, TranslatedBody> byAddress = [];

    private OverloadSource? overloads;

    /// <summary>Overloads resolved by parameter types where the name alone was ambiguous.</summary>
    public int OverloadsResolved { get; private set; }

    public int Count => bodies.Values.Count(body => body is not null);

    public int AmbiguousCount => bodies.Values.Count(body => body is null);

    [GeneratedRegex(@"^(?<type>.+)\$\$(?<method>.+)$")]
    private static partial Regex ManagedSymbol();

    [GeneratedRegex(@"^/\* Function: .+? @ (?<address>[0-9A-Fa-f]+) \*/")]
    private static partial Regex ExportBanner();

    public static GhidraBodyIndex Build(
        string ghidraOutputDirectory,
        GhidraBodyTranslator translator,
        CancellationToken cancellationToken,
        OverloadSource? overloads = null)
    {
        GhidraBodyIndex index = new() { overloads = overloads };
        if (!Directory.Exists(ghidraOutputDirectory))
        {
            return index;
        }

        foreach (string file in Directory.EnumerateFiles(ghidraOutputDirectory, "*.c", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string text = File.ReadAllText(file);
            TranslatedBody? translated = translator.Translate(text);
            if (translated is null)
            {
                continue;
            }

            Match banner = ExportBanner().Match(text);
            if (banner.Success && ulong.TryParse(banner.Groups["address"].Value, System.Globalization.NumberStyles.HexNumber,
                    System.Globalization.CultureInfo.InvariantCulture, out ulong address))
            {
                index.byAddress[address] = translated;
            }

            Match symbol = ManagedSymbol().Match(translated.ManagedName);
            if (!symbol.Success)
            {
                continue;
            }

            string key = Key(symbol.Groups["type"].Value, symbol.Groups["method"].Value);
            index.bodies[key] = index.bodies.ContainsKey(key) ? null : translated;
        }

        return index;
    }

    /// <summary>
    /// Returns the body for a method, or <see langword="null"/> when there is none or the
    /// name does not identify one method.
    /// </summary>
    /// <remarks>
    /// When the metadata lists several compiled methods under the name, the C# parameter list
    /// picks one by its C signature and the body is taken from that method's address; this
    /// also stops one overload's body being given to a sibling Ghidra did not export.
    /// </remarks>
    public TranslatedBody? Find(string declaringType, string methodName, string? parameters = null)
    {
        string key = Key(declaringType, methodName);
        if (parameters is not null && overloads is not null
            && overloads.Candidates.TryGetValue(key, out List<(ulong Address, string Signature)>? candidates)
            && candidates.Count > 1)
        {
            ulong? rva = SignatureParameterMatcher.Match(parameters, candidates);
            if (rva is null || !byAddress.TryGetValue(overloads.ImageBase + rva.Value, out TranslatedBody? body))
            {
                return null;
            }

            OverloadsResolved++;
            return body;
        }

        return bodies.GetValueOrDefault(key);
    }

    private static string Key(string declaringType, string methodName) => $"{declaringType}$${methodName}";
}

/// <summary>Every compiled method under each metadata name, and where Ghidra put the image.</summary>
public sealed record OverloadSource(Dictionary<string, List<(ulong Address, string Signature)>> Candidates, ulong ImageBase)
{
    public static OverloadSource From(Il2CppScriptIndex script, ulong imageBase)
    {
        Dictionary<string, List<(ulong Address, string Signature)>> candidates = new(StringComparer.Ordinal);
        foreach ((ulong address, string signature) in script.MethodSignatures)
        {
            if (!script.Methods.TryGetValue(address, out string? name))
            {
                continue;
            }

            if (!candidates.TryGetValue(name, out List<(ulong Address, string Signature)>? list))
            {
                candidates[name] = list = [];
            }

            list.Add((address, signature));
        }

        return new OverloadSource(candidates, imageBase);
    }
}
