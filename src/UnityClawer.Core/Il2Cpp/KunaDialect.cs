using System.Text;
using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Respells kuna's decompilation the way Ghidra writes it, so one translator reads both.
/// </summary>
/// <remarks>
/// kuna is a port of Ghidra's decompiler and differs in notation only: <c>v3</c> for
/// <c>uVar3</c>, <c>!x</c> for <c>x == 0</c>, single statements without braces.
/// </remarks>
public static partial class KunaDialect
{
    [GeneratedRegex(@"(?m)^/\* Kuna v[^*]*\*/\r?\n")]
    private static partial Regex Banner();

    /// <summary>kuna marks the first call to a helper that never returns, and only the first.</summary>
    [GeneratedRegex(@"\b(?<helper>FUN_\w+)\([^;\n]*\); //[^\n]*\bno-return\b")]
    private static partial Regex NonReturningCall();

    [GeneratedRegex(@"(?m)[ \t]+//[ \t].*$")]
    private static partial Regex LineComment();

    [GeneratedRegex(@"(?m)^\s+(?<type>[A-Za-z_][\w ]*?)\s*(?<pointer>\**)\s*(?<name>v\d+)(?: \[\d+\])?;")]
    private static partial Regex LocalDeclaration();

    [GeneratedRegex(@"\bv(?<number>\d+)\b")]
    private static partial Regex InventedLocal();

    /// <summary>A value read as another type: <c>((union { A from; B to; }){ .from = x }).to</c>.</summary>
    [GeneratedRegex(@"\(\(union \{ (?<from>[^;{}]+) from; (?<to>[^;{}]+) to; \}\)\{ \.from = (?<value>[^{}]*) \}\)\.to")]
    private static partial Regex Reinterpretation();

    /// <summary>Half of a register pair.</summary>
    [GeneratedRegex(@"\bSUB168\((?<name>\w+),(?<offset>[08])\)")]
    private static partial Regex RegisterHalf();

    [GeneratedRegex(@"if \(!\((?<flag>DAT_\w+) & 1\)\)")]
    private static partial Regex ClearFlagBit();

    [GeneratedRegex(@"if \(!(?<flag>DAT_\w+)\)")]
    private static partial Regex ClearFlag();

    [GeneratedRegex(@"if \(!\*\(int \*\)\((?<address>[^;{|&\n]*? \+ 0x[0-9a-f]+)\)\)")]
    private static partial Regex ClassNotInitialised();

    /// <summary>A condition or loop whose one statement follows on the next line.</summary>
    [GeneratedRegex(@"^\s*(?:\} )?(?:(?:else )?(?:if|while|for) \(.*\)|else)$")]
    private static partial Regex UnbracedHeader();

    [GeneratedRegex(@"^\s*(?:\w+|case .*):$")]
    private static partial Regex Label();

    /// <summary>Returns the text unchanged when Ghidra's own decompiler wrote it.</summary>
    public static string ToGhidra(string text)
    {
        if (!Banner().IsMatch(text))
        {
            return text;
        }

        text = Banner().Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal), string.Empty, 1);
        string[] nonReturning = [.. NonReturningCall().Matches(text).Select(match => match.Groups["helper"].Value).Distinct()];

        text = LineComment().Replace(text, string.Empty);
        text = NameLocalsByType(text);
        text = text.Replace("unsigned __int128", "undefined16", StringComparison.Ordinal)
            .Replace("unsigned long", "undefined8", StringComparison.Ordinal)
            .Replace("unsigned int", "uint", StringComparison.Ordinal)
            .Replace("unsigned char", "byte", StringComparison.Ordinal)
            .Replace("unsigned short", "ushort", StringComparison.Ordinal);
        text = Regex.Replace(text, @"\bNULL\b", "(MethodInfo *)0x0");

        // One may sit inside another, and the inner one has to go first.
        for (string previous = string.Empty; previous != text;)
        {
            previous = text;
            text = Reinterpretation().Replace(text, match =>
            {
                string from = match.Groups["from"].Value;
                string to = match.Groups["to"].Value;

                // A cast would convert the number, where this keeps its bits.
                return from is "float" or "double" || to is "float" or "double"
                    ? $"Unsafe.BitCast<{from}, {to}>({match.Groups["value"].Value})"
                    : $"({to})({match.Groups["value"].Value})";
            });
        }

        text = RegisterHalf().Replace(text, "${name}._${offset}_8_");
        text = ClearFlagBit().Replace(text, "if ((${flag} & 1) == 0)");
        text = ClearFlag().Replace(text, @"if (${flag} == '\0')");
        text = ClassNotInitialised().Replace(text, "if (*(int *)(${address}) == 0)");
        text = AddBraces(text);
        foreach (string helper in nonReturning)
        {
            text = Regex.Replace(
                text,
                $@"(?m)^([ \t]*)({helper}\([^;]*\);)",
                "$1/* WARNING: Subroutine does not return */\n$1$2");
        }

        return text;
    }

    /// <summary>Names locals as Ghidra does, so <c>0 &lt;= iVar4</c> still reads as a signed test.</summary>
    private static string NameLocalsByType(string text)
    {
        Dictionary<string, string> prefixes = new(StringComparer.Ordinal);
        foreach (Match local in LocalDeclaration().Matches(text))
        {
            prefixes[local.Groups["name"].Value] = local.Groups["pointer"].Length > 0 ? "p" : local.Groups["type"].Value switch
            {
                "float" or "double" => "f",
                "int" or "long" or "short" or "int16_t" or "int32_t" or "int64_t" => "i",
                _ => "u",
            };
        }

        return InventedLocal().Replace(text, match => $"{prefixes.GetValueOrDefault(match.Value, "u")}Var{match.Groups["number"].Value}");
    }

    /// <summary>
    /// Braces every single statement. Later steps remove whole lines, and without braces the
    /// next statement would slide under the condition.
    /// </summary>
    private static string AddBraces(string text)
    {
        StringBuilder result = new();
        Stack<string> open = new();
        List<string> labels = [];
        foreach (string line in text.Split('\n'))
        {
            // A label belongs with the statement after it, whose indentation says where it is.
            if (Label().IsMatch(line))
            {
                labels.Add(line);
                continue;
            }

            string indent = line[..^line.TrimStart().Length];
            while (line.Trim().Length > 0 && open.Count > 0 && indent.Length <= open.Peek().Length)
            {
                result.Append(open.Pop()).Append("}\n");
            }

            labels.ForEach(label => result.Append(label).Append('\n'));
            labels.Clear();
            if (UnbracedHeader().IsMatch(line))
            {
                open.Push(indent);
                result.Append(line).Append(" {\n");
            }
            else
            {
                result.Append(line).Append('\n');
            }
        }

        return result.ToString()[..^1];
    }
}
