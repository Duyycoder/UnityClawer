using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Removes the runtime calls IL2CPP adds to every method, and restores the C# they stand for.
/// </summary>
/// <remarks>
/// The helpers have no names and their addresses change with every build, so each is learned
/// from how it is used across the whole export: the one called behind a "class not initialised"
/// test, the one that never returns, the one whose result goes straight to a constructor.
/// </remarks>
public sealed partial class Il2CppBoilerplate
{
    /// <summary>Fewer uses than this is too little evidence to name a helper.</summary>
    private const int MinimumUses = 20;

    private readonly string? classInit;
    private readonly string? nullThrow;
    private readonly string? allocate;

    private Il2CppBoilerplate(string? classInit, string? nullThrow, string? allocate)
    {
        this.classInit = classInit;
        this.nullThrow = nullThrow;
        this.allocate = allocate;
    }

    [GeneratedRegex(@"if \(\*\(int \*\)\([^;{]* \+ 0x[0-9a-f]+\) == 0\) \{\s*(?<helper>(?:thunk_)?FUN_\w+)\([^;]*\);\s*\}")]
    private static partial Regex ClassInitUse();

    [GeneratedRegex(@"/\* WARNING: Subroutine does not return \*/\s*(?<helper>(?:thunk_)?FUN_\w+)\(\);")]
    private static partial Regex NullThrowUse();

    [GeneratedRegex(@"=\s*\(\w+ \*\)\s*(?<helper>(?:thunk_)?FUN_\w+)\(\*\(undefined8 \*\)\w+\);\s*(?:\w+ = [^;]*;\s*)?\w+_ctor\s*\(")]
    private static partial Regex AllocateUse();

    /// <summary>A local set to a metadata slot, or to what the slot holds; neither ever changes.</summary>
    [GeneratedRegex(@"^\s*(?<name>\w+) = (?<value>(?:\*\((?:undefined8|long) \*\))?PTR_DAT_[0-9a-f]+);\s*$")]
    private static partial Regex SlotAssignment();

    [GeneratedRegex(@"\b(?<name>[A-Za-z_]+\d+)\b(?<assigned>\s*=(?!=))?")]
    private static partial Regex LocalUse();

    /// <summary>A line other code can jump to, so what was known before it may not hold.</summary>
    [GeneratedRegex(@"^\s*(?:case |default:|\w+:)")]
    private static partial Regex JumpTarget();

    [GeneratedRegex(@"^\s*(?:do \{|while ?\(|for ?\()")]
    private static partial Regex LoopStart();

    public static Il2CppBoilerplate Learn(IEnumerable<string> decompiledFunctions)
    {
        Dictionary<string, int> inits = [], throws = [], allocations = [];
        foreach (string text in decompiledFunctions)
        {
            Count(ClassInitUse(), text, inits);
            Count(NullThrowUse(), text, throws);
            Count(AllocateUse(), text, allocations);
        }

        return new Il2CppBoilerplate(MostUsed(inits), MostUsed(throws), MostUsed(allocations));
    }

    /// <param name="dataAt">What a metadata slot holds, as <c>TypeInfo(...)</c> or <c>MethodInfo(...)</c>.</param>
    public string Strip(string body, Func<string, string?> dataAt)
    {
        body = PropagateSlots(body);
        if (classInit is not null)
        {
            body = Regex.Replace(body, $@"(?m)^[ \t]*if \(\*\(int \*\)\([^;{{,]* \+ 0x[0-9a-f]+\) == 0\) \{{\s*{classInit}\([^;]*\);\s*\}}\n", string.Empty);
            body = Regex.Replace(body, $@"(?m)^[ \t]*{classInit}\([^;]*\);\n", string.Empty);
        }

        if (nullThrow is not null)
        {
            body = Regex.Replace(
                body,
                $@"(?m)^[ \t]*/\* WARNING: Subroutine does not return \*/\n([ \t]*){nullThrow}\([^;]*\);",
                "$1throw new NullReferenceException();");
        }

        return allocate is null ? body : RestoreNew(body, dataAt);
    }

    /// <summary>
    /// Joins an allocation and the constructor call after it into <c>new T(...)</c>.
    /// </summary>
    /// <remarks>
    /// Ghidra drops a delegate constructor's arguments, but the method it points at is loaded
    /// on the line between, so the delegate is written as that method's name, as C# does.
    /// </remarks>
    private string RestoreNew(string body, Func<string, string?> dataAt) => Regex.Replace(
        body,
        $@"(?<target>\b(?<name>\w+) =\s*)\(\w+ \*\)\s*{allocate}\(\*\(undefined8 \*\)(?<slot>PTR_DAT_\w+)(?:,[^;()]*)?\)\s*;\s*"
        + @"(?<between>(?:\w+ = (?:\*\(undefined8 \*\)(?<method>PTR_DAT_\w+)|(?:\(\w+ \*\))?\w+);\s*)*)"
        + @"\w+_ctor\s*\((?:\s*(?:\(\w+ \*\))?\k<name>\b,?(?<arguments>[^;]*))?\);",
        match =>
        {
            string target = match.Groups["between"].Value + match.Groups["target"].Value;
            if (!match.Groups["arguments"].Success)
            {
                string? method = match.Groups["method"].Success
                    ? Unwrap(dataAt(match.Groups["method"].Value), "MethodInfo(")
                    : null;
                return method is null ? match.Value : $"{target}{method[..method.LastIndexOf('(')]};";
            }

            // The last argument of a compiled call is always the runtime's MethodInfo.
            string? type = Unwrap(dataAt(match.Groups["slot"].Value), "TypeInfo(");
            string arguments = TrailingMethodInfo().Replace(match.Groups["arguments"].Value.Trim(), string.Empty);
            return type is null ? match.Value : $"{target}new {type}({arguments});";
        });

    private static string? Unwrap(string? data, string wrapper) =>
        data is not null && data.StartsWith(wrapper, StringComparison.Ordinal) ? data[wrapper.Length..^1] : null;

    [GeneratedRegex(@",?\s*(?:\(MethodInfo\w* \*+\)0x0|\*\(MethodInfo\w* \*\*\)\w+|method\w*)$")]
    private static partial Regex TrailingMethodInfo();

    /// <summary>
    /// Writes the slot where the local holding it was used, as far as the value is certain:
    /// until the local is set again, its block closes, or another path can join. A loop joins
    /// its own start, so only a local that nothing further down sets is certain inside one.
    /// </summary>
    private static string PropagateSlots(string body)
    {
        Dictionary<string, (string Value, int Depth)> known = new(StringComparer.Ordinal);
        string[] lines = body.Split('\n');
        Dictionary<string, int> lastSet = new(StringComparer.Ordinal);
        for (int index = 0; index < lines.Length; index++)
        {
            foreach (Match use in LocalUse().Matches(lines[index]).Where(use => IsSet(use, lines[index])))
            {
                lastSet[use.Groups["name"].Value] = index;
            }
        }

        int depth = 0;
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            if (JumpTarget().IsMatch(line))
            {
                known.Clear();
            }
            else if (LoopStart().IsMatch(line))
            {
                foreach (string changing in known.Keys.Where(name => lastSet.GetValueOrDefault(name, int.MaxValue) >= index).ToList())
                {
                    known.Remove(changing);
                }
            }

            foreach (char character in line)
            {
                depth += character switch { '{' => 1, '}' => -1, _ => 0 };
                if (character == '}')
                {
                    foreach (string ended in known.Where(entry => entry.Value.Depth > depth).Select(entry => entry.Key).ToList())
                    {
                        known.Remove(ended);
                    }
                }
            }

            foreach (Match use in LocalUse().Matches(line).Where(use => IsSet(use, line)))
            {
                known.Remove(use.Groups["name"].Value);
            }

            lines[index] = line = LocalUse().Replace(line, use =>
                !use.Groups["assigned"].Success && known.TryGetValue(use.Groups["name"].Value, out (string Value, int Depth) slot)
                    ? slot.Value
                    : use.Value);

            Match assignment = SlotAssignment().Match(line);
            if (assignment.Success)
            {
                known[assignment.Groups["name"].Value] = (assignment.Groups["value"].Value, depth);
            }
        }

        return string.Join('\n', lines);
    }

    /// <summary>Assigned here, or passed by address to something that may assign it.</summary>
    private static bool IsSet(Match use, string line) => use.Groups["assigned"].Success
        || line.Contains("&" + use.Groups["name"].Value, StringComparison.Ordinal);

    private static void Count(Regex pattern, string text, Dictionary<string, int> counts)
    {
        foreach (Match match in pattern.Matches(text))
        {
            string helper = match.Groups["helper"].Value;
            counts[helper] = counts.GetValueOrDefault(helper) + 1;
        }
    }

    private static string? MostUsed(Dictionary<string, int> counts) =>
        counts.Where(entry => entry.Value >= MinimumUses).OrderByDescending(entry => entry.Value).Select(entry => entry.Key).FirstOrDefault();
}
