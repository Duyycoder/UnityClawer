using System.Text;
using System.Text.RegularExpressions;

namespace UnityClawer.Core.Android;

/// <summary>
/// Converts an R8/ProGuard <c>mapping.txt</c> into Tiny v2, the format jadx reads.
/// </summary>
/// <remarks>
/// jadx's <c>--mappings-path</c> accepts Tiny and Enigma, not ProGuard. Tiny keys every
/// member by its descriptor in the obfuscated namespace, so the conversion runs in two
/// passes: the first collects the class renames, the second writes descriptors with each
/// original type replaced by its obfuscated name. Inlining makes R8 repeat a method once per
/// inlined frame; only the first line for an obfuscated name and descriptor is kept.
/// </remarks>
public static partial class ProguardMappingConverter
{
    [GeneratedRegex(@"^(?<original>\S+) -> (?<obfuscated>\S+):$")]
    private static partial Regex ClassLine();

    [GeneratedRegex(@"^\s+(?<range>\d+:\d+:)?(?<type>\S+) (?<name>[^\s(]+)(?:\((?<args>[^)]*)\))?(?::\d+(?::\d+)?)? -> (?<obfuscated>\S+)$")]
    private static partial Regex MemberLine();

    /// <summary>Returns the number of classes written.</summary>
    public static int Convert(string mappingPath, string tinyPath)
    {
        string[] lines = File.ReadAllLines(mappingPath);
        Dictionary<string, string> classes = new(StringComparer.Ordinal);
        foreach (string line in lines)
        {
            Match match = ClassLine().Match(line);
            if (match.Success)
            {
                classes[match.Groups["original"].Value] = match.Groups["obfuscated"].Value;
            }
        }

        StringBuilder tiny = new("tiny\t2\t0\tofficial\tnamed\n");
        HashSet<string> written = new(StringComparer.Ordinal);
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            if (line.StartsWith('#'))
            {
                continue;
            }

            Match type = ClassLine().Match(line);
            if (type.Success)
            {
                written.Clear();
                tiny.Append($"c\t{Internal(type.Groups["obfuscated"].Value)}\t{Internal(type.Groups["original"].Value)}\n");
                continue;
            }

            Match member = MemberLine().Match(line);
            string name = member.Groups["name"].Value;
            string obfuscated = member.Groups["obfuscated"].Value;

            // R8 lists an inlined callee before the method it was inlined into, all under one
            // line range; the last line of the range is the method that exists in the DEX.
            if (member.Success && member.Groups["range"].Success && index + 1 < lines.Length)
            {
                Match next = MemberLine().Match(lines[index + 1]);
                if (next.Success && next.Groups["range"].Value == member.Groups["range"].Value
                    && next.Groups["obfuscated"].Value == obfuscated)
                {
                    continue;
                }
            }
            if (!member.Success || name.StartsWith('<') || name.Contains('.', StringComparison.Ordinal))
            {
                // Constructors keep their names; a dotted name is an inlined frame from another class.
                continue;
            }

            bool method = member.Groups["args"].Success;
            string descriptor = method
                ? "(" + string.Concat(member.Groups["args"].Value.Split(',', StringSplitOptions.RemoveEmptyEntries)
                    .Select(argument => Descriptor(argument.Trim(), classes))) + ")" + Descriptor(member.Groups["type"].Value, classes)
                : Descriptor(member.Groups["type"].Value, classes);
            if (obfuscated != name && written.Add($"{obfuscated}{descriptor}"))
            {
                tiny.Append($"\t{(method ? 'm' : 'f')}\t{descriptor}\t{obfuscated}\t{name}\n");
            }
        }

        File.WriteAllText(tinyPath, tiny.ToString());
        return classes.Count;
    }

    private static string Internal(string javaName) => javaName.Replace('.', '/');

    /// <summary>A Java source type, such as <c>java.lang.String[]</c>, as an obfuscated-namespace descriptor.</summary>
    private static string Descriptor(string javaType, Dictionary<string, string> classes)
    {
        int dimensions = 0;
        while (javaType.EndsWith("[]", StringComparison.Ordinal))
        {
            dimensions++;
            javaType = javaType[..^2];
        }

        string element = javaType switch
        {
            "void" => "V",
            "boolean" => "Z",
            "byte" => "B",
            "char" => "C",
            "short" => "S",
            "int" => "I",
            "long" => "J",
            "float" => "F",
            "double" => "D",
            _ => $"L{Internal(classes.GetValueOrDefault(javaType, javaType))};",
        };
        return new string('[', dimensions) + element;
    }
}
