using System.Globalization;
using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Picks between Ghidra's and kuna's account of one method.
/// </summary>
/// <remarks>
/// kuna writes <c>if</c> and <c>return</c> where Ghidra writes <c>goto</c>, but it loses the
/// variable a call returns a struct through, which breaks most <c>foreach</c> loops. So its body
/// is taken only when it jumps less and agrees with Ghidra's on every call, name and number.
/// Which branch runs when is not compared: that is the part kuna rewrites.
/// </remarks>
internal static partial class DecompilerChoice
{
    [GeneratedRegex(@"\bgoto\b")]
    private static partial Regex Jump();

    /// <summary>A call, and whether it is a statement of its own, so nothing receives its result.</summary>
    [GeneratedRegex(@"(?<alone>(?<=[;{}:]\s*))?(?<!\w)(?:[\w<>,]+\.)*(?<name>(?!(?:if|while|for|switch|return|CONCAT\d+|SUB\d+|ZEXT\d+|SEXT\d+)\b)[A-Za-z_]\w*)(?:<[^()]*>)?\s*\(")]
    private static partial Regex Call();

    /// <summary>Fields and source variables; a capitalised one only counts after a dot, or it is a type.</summary>
    [GeneratedRegex(@"(?<name>(?<=\.)[A-Z]\w*|\b_?[a-z]\w*)\b(?!\s*[(<:])")]
    private static partial Regex Name();

    /// <summary>Names the decompilers make up, and words of the language itself.</summary>
    [GeneratedRegex(@"Var\d+$|Stack|_t$|^(?:extraout|in|unaff|method|_\d+_\d+)(?:_|$)|^(?:goto|return|if|else|do|while|break|switch|case|default|true|false|null|this|new|throw|void|u?int|u?long|u?short|s?byte|char|bool|float|double|undefined\d*)$")]
    private static partial Regex Ignored();

    [GeneratedRegex(@"(?<![\w.])(?:0x(?<hex>[0-9a-f]+)|(?<decimal>\d+(?:\.\d+)?(?:e[+-]?\d+)?))(?=[fUL]*\b)")]
    private static partial Regex Number();

    /// <summary>Metadata the runtime needs and C# does not write.</summary>
    [GeneratedRegex(@"\b(?:Type|Method)Info\((?:[^()]|\([^()]*\))*\)")]
    private static partial Regex Metadata();

    public static TranslatedBody? Choose(TranslatedBody? ghidra, TranslatedBody? kuna)
    {
        if (ghidra is null || kuna is null)
        {
            return ghidra ?? FromKuna(kuna);
        }

        string expected = Metadata().Replace(ghidra.Body, string.Empty);
        string actual = Metadata().Replace(kuna.Body, string.Empty);
        return Jump().Count(actual) < Jump().Count(expected)
            && SameCalls(Calls(expected), Calls(actual))
            && Names(expected).IsSubsetOf(Names(actual))
            && Numbers(expected).SetEquals(Numbers(actual))
                ? FromKuna(kuna)
                : ghidra;
    }

    private static TranslatedBody? FromKuna(TranslatedBody? body) => body is null ? null : body with { FromKuna = true };

    /// <summary>kuna may repeat a call to avoid a jump, but must not make one fewer times.</summary>
    private static bool SameCalls(Dictionary<string, int> expected, Dictionary<string, int> actual) =>
        expected.Count == actual.Count && expected.All(call => actual.GetValueOrDefault(call.Key) >= call.Value);

    /// <summary>How often each call is made, by name, number of arguments and use of its result.</summary>
    private static Dictionary<string, int> Calls(string body)
    {
        Dictionary<string, int> calls = new(StringComparer.Ordinal);
        foreach (Match call in Call().Matches(body))
        {
            int depth = 0;
            int commas = 0;
            int start = call.Index + call.Length;
            int index = start;
            for (; index < body.Length && depth >= 0; index++)
            {
                depth += body[index] switch { '(' or '[' or '{' => 1, ')' or ']' or '}' => -1, _ => 0 };
                commas += body[index] == ',' && depth == 0 ? 1 : 0;
            }

            bool empty = string.IsNullOrWhiteSpace(body[start..Math.Max(start, index - 1)]);
            string name = call.Groups["name"].Value;
            string key = $"{name}/{(empty ? 0 : commas + 1)}{(call.Groups["alone"].Success ? " alone" : string.Empty)}";

            // Null checks are shared or repeated freely, so how many there are means nothing.
            calls[key] = name == "NullReferenceException" ? 1 : calls.GetValueOrDefault(key) + 1;
        }

        return calls;
    }

    private static HashSet<string> Names(string body) => Name().Matches(body)
        .Select(match => match.Groups["name"].Value)
        .Where(name => !Ignored().IsMatch(name))
        .ToHashSet(StringComparer.Ordinal);

    /// <summary>Zero and one are left out: <c>0 &lt; x</c> and <c>1 &lt;= x</c> are the same test.</summary>
    private static HashSet<double> Numbers(string body) => Number().Matches(body)
        .Select(match => match.Groups["hex"].Success
            ? Convert.ToUInt64(match.Groups["hex"].Value, 16)
            : double.Parse(match.Groups["decimal"].Value, CultureInfo.InvariantCulture))
        .Where(number => number is not (0 or 1))
        .ToHashSet();
}
