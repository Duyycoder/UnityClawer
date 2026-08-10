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

    public int Count => bodies.Values.Count(body => body is not null);

    public int AmbiguousCount => bodies.Values.Count(body => body is null);

    [GeneratedRegex(@"^(?<type>.+)\$\$(?<method>.+)$")]
    private static partial Regex ManagedSymbol();

    public static GhidraBodyIndex Build(
        string ghidraOutputDirectory,
        GhidraBodyTranslator translator,
        CancellationToken cancellationToken)
    {
        GhidraBodyIndex index = new();
        if (!Directory.Exists(ghidraOutputDirectory))
        {
            return index;
        }

        foreach (string file in Directory.EnumerateFiles(ghidraOutputDirectory, "*.c", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            TranslatedBody? translated = translator.Translate(File.ReadAllText(file));
            if (translated is null)
            {
                continue;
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
    public TranslatedBody? Find(string declaringType, string methodName) =>
        bodies.GetValueOrDefault(Key(declaringType, methodName));

    private static string Key(string declaringType, string methodName) => $"{declaringType}$${methodName}";
}
