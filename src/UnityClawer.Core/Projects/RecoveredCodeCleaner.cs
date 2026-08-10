using System.Text;
using System.Text.RegularExpressions;

namespace UnityClawer.Core.Projects;

public sealed record CleanResult(string Text, int DiagnosticsRemoved, int MarkersKept);

/// <summary>
/// Removes decompiler bookkeeping from recovered C# so the remaining lines are the code.
/// </summary>
/// <remarks>
/// ILSpy annotates recovered IL2CPP bodies with one <c>//IL_xxxx: Expected O, but got I</c>
/// line per stack-type mismatch. On this corpus that is 17% of every line in the output and
/// it says nothing a reader can act on — the same fact is already implied by the method
/// being IL2CPP-recovered. The count is preserved in a single header line instead of
/// deleting the signal outright, so a reader can still tell a heavily-mangled method from
/// a clean one.
/// </remarks>
public static partial class RecoveredCodeCleaner
{
    [GeneratedRegex(@"^[ \t]*//IL_[0-9A-Fa-f]+:.*$")]
    private static partial Regex DecompilerDiagnostic();

    [GeneratedRegex(@"^[ \t]*// il2cpp:")]
    private static partial Regex ResolvedMarker();

    public static CleanResult Clean(string text)
    {
        string[] lines = text.ReplaceLineEndings("\n").Split('\n');
        StringBuilder builder = new(text.Length);
        int removed = 0;
        int markers = 0;

        foreach (string line in lines)
        {
            if (DecompilerDiagnostic().IsMatch(line))
            {
                removed++;
                continue;
            }

            if (ResolvedMarker().IsMatch(line))
            {
                markers++;
            }

            builder.Append(Readable(line)).Append('\n');
        }

        string body = builder.ToString().TrimEnd('\n');
        return new CleanResult(WithHeader(body, removed, markers), removed, markers);
    }

    /// <summary>
    /// Rewrites Il2CppDumper's <c>Type$$Method</c> separator into normal C# so a resolved
    /// marker reads like the call it stands for.
    /// </summary>
    private static string Readable(string line) =>
        line.Contains("$$", StringComparison.Ordinal) && ResolvedMarker().IsMatch(line)
            ? line.Replace("$$", ".", StringComparison.Ordinal)
            : line;

    private static string WithHeader(string body, int removed, int markers)
    {
        if (removed == 0 && markers == 0)
        {
            return body;
        }

        StringBuilder header = new();
        header.AppendLine("// Recovered by UnityClawer from IL2CPP machine code.");
        header.AppendLine("// Names, signatures and string literals come from metadata and are reliable;");
        header.AppendLine("// method bodies are reconstructed and may differ from the original source.");
        if (markers > 0)
        {
            header.AppendLine(
                $"// {markers} '// il2cpp:' comments below name data the decompiler could not express as code.");
        }

        if (removed > 0)
        {
            header.AppendLine($"// {removed} decompiler type-inference notes were removed for readability.");
        }

        header.AppendLine();
        return header.Append(body).ToString();
    }
}
