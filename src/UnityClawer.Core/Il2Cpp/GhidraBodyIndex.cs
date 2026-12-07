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

    /// <summary>Bodies taken from kuna because they read better and say the same.</summary>
    public int FromKuna { get; private set; }

    /// <summary>What the export adds to Ghidra's output folder to name kuna's.</summary>
    private const string KunaSuffix = "-kuna";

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

        // The export names both decompilers' files alike, so a method is one relative path.
        string kunaDirectory = ghidraOutputDirectory + KunaSuffix;
        string[] files = FindFunctions(ghidraOutputDirectory).Union(FindFunctions(kunaDirectory)).ToArray();
        Il2CppBoilerplate boilerplate = Il2CppBoilerplate.Learn(files
            .Select(file => Path.Combine(ghidraOutputDirectory, file)).Where(File.Exists).Select(File.ReadAllText));
        foreach (string file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? ghidra = ReadIfExists(Path.Combine(ghidraOutputDirectory, file));
            string? kuna = ReadIfExists(Path.Combine(kunaDirectory, file));
            string text = ghidra ?? kuna!;
            TranslatedBody? translated = DecompilerChoice.Choose(
                ghidra is null ? null : translator.Translate(ghidra, boilerplate),
                kuna is null ? null : translator.Translate(KunaDialect.ToGhidra(kuna), boilerplate));
            if (translated is null)
            {
                continue;
            }

            index.FromKuna += translated.FromKuna ? 1 : 0;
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

    private static IEnumerable<string> FindFunctions(string directory) => Directory.Exists(directory)
        ? Directory.EnumerateFiles(directory, "*.c", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(directory, file))
        : [];

    private static string? ReadIfExists(string path) => File.Exists(path) ? File.ReadAllText(path) : null;

    /// <summary>
    /// Returns the body for a method, or <see langword="null"/> when there is none or the
    /// name does not identify one method.
    /// </summary>
    /// <remarks>
    /// The body is taken from the address the metadata gives the method, because Ghidra cannot
    /// hold names such as <c>&lt;&gt;c__DisplayClass0_0</c> and rewrites them. When several
    /// compiled methods share the name, the C# parameter list picks one by its C signature; this
    /// also stops one overload's body being given to a sibling Ghidra did not export.
    /// </remarks>
    public TranslatedBody? Find(string declaringType, string methodName, string? parameters = null)
    {
        string key = Key(declaringType, methodName);
        if (overloads is not null
            && overloads.Candidates.TryGetValue(key, out List<(ulong Address, string Signature)>? candidates))
        {
            ulong? rva = candidates.Count == 1
                ? parameters is null || SignatureParameterMatcher.SameCount(parameters, candidates[0].Signature)
                    ? candidates[0].Address
                    : null
                : parameters is null ? null
                : SignatureParameterMatcher.Match(parameters, candidates);
            if (rva is null || !byAddress.TryGetValue(overloads.ImageBase + rva.Value, out TranslatedBody? body))
            {
                return null;
            }

            if (candidates.Count > 1)
            {
                OverloadsResolved++;
            }

            return body;
        }

        return bodies.GetValueOrDefault(key);
    }

    /// <summary>
    /// The spelling C# and the metadata share: type arguments reduced to their number, and an
    /// explicitly implemented interface without its namespace.
    /// </summary>
    internal static string Key(string declaringType, string methodName)
    {
        IEnumerable<string> type = SplitName(declaringType).Select(MarkGeneric);
        IEnumerable<string> method = SplitName(methodName).TakeLast(2).Select(MarkGeneric);
        return $"{string.Join('.', type)}$${string.Join('.', method)}";
    }

    /// <summary>Type arguments at the end of a name, as opposed to the brackets of <c>&lt;Run&gt;d__5</c>.</summary>
    [GeneratedRegex(@"^(?<name>.*?\w)<(?<arguments>.*)>$")]
    private static partial Regex TypeArguments();

    /// <summary>Writes <c>Pool&lt;A, B&gt;</c> as <c>Pool&lt;,&gt;</c>.</summary>
    internal static string MarkGeneric(string name) => TypeArguments().Replace(name, match =>
    {
        int depth = 0;
        int commas = 0;
        foreach (char character in match.Groups["arguments"].Value)
        {
            depth += character switch { '<' => 1, '>' => -1, _ => 0 };
            commas += character == ',' && depth == 0 ? 1 : 0;
        }

        return $"{match.Groups["name"].Value}<{new string(',', commas)}>";
    });

    /// <summary>Splits on the dots that are not inside angle brackets.</summary>
    private static List<string> SplitName(string name)
    {
        List<string> parts = [];
        int depth = 0;
        int start = 0;
        for (int index = 0; index < name.Length; index++)
        {
            depth += name[index] switch { '<' => 1, '>' => -1, _ => 0 };
            if (name[index] == '.' && depth == 0)
            {
                parts.Add(name[start..index]);
                start = index + 1;
            }
        }

        parts.Add(name[start..]);
        return parts;
    }
}

/// <summary>Every compiled method under each metadata name, and where Ghidra put the image.</summary>
public sealed record OverloadSource(Dictionary<string, List<(ulong Address, string Signature)>> Candidates, ulong ImageBase)
{
    public static OverloadSource From(Il2CppScriptIndex script, ulong imageBase)
    {
        Dictionary<string, List<(ulong Address, string Signature)>> candidates = new(StringComparer.Ordinal);
        foreach ((ulong address, string signature) in script.MethodSignatures)
        {
            // A fully shared body handles every type argument at run time through sizes and
            // copies; the instantiation compiled beside it is the readable one.
            if (!script.Methods.TryGetValue(address, out string? name)
                || name.Contains("__Il2CppFullyShared", StringComparison.Ordinal))
            {
                continue;
            }

            int separator = name.IndexOf("$$", StringComparison.Ordinal);
            if (separator < 0)
            {
                continue;
            }

            name = GhidraBodyIndex.Key(name[..separator], name[(separator + 2)..]);
            if (!candidates.TryGetValue(name, out List<(ulong Address, string Signature)>? list))
            {
                candidates[name] = list = [];
            }

            list.Add((address, signature));
        }

        return new OverloadSource(candidates, imageBase);
    }
}
