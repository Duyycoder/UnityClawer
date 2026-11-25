namespace UnityClawer.Core.AiRewrite;

/// <summary>
/// Finds the methods in a merged C# file whose body still comes from machine code.
/// </summary>
/// <remarks>
/// <see cref="Il2Cpp.RecoveredBodyMerger"/> leaves a comment directly above every such
/// declaration: one for a body it replaced with Ghidra's decompilation, one for a body it
/// kept but marked as partly unrecovered. Those comments are the contract read here, so
/// only methods the pipeline itself flagged are ever offered for rewriting — a method
/// Cpp2IL recovered cleanly is never touched.
/// </remarks>
public static class AiRewriteTargets
{
    /// <summary>Second line of the comment above a body replaced by Ghidra's decompilation.</summary>
    public const string ReplacedMarker = "// machine code by Ghidra, typed from the IL2CPP metadata.";

    /// <summary>Comment above a body Cpp2IL only partly recovered.</summary>
    public const string AnnotatedMarker = "// Partly unrecovered. What the compiled method does is in";

    /// <summary>Returns the declaration lines (trimmed) of every flagged method, in file order.</summary>
    public static IReadOnlyList<string> Find(string csharp)
    {
        string[] lines = csharp.Replace("\r\n", "\n").Split('\n');
        List<string> targets = [];
        for (int index = 0; index + 1 < lines.Length; index++)
        {
            if (IsMarker(lines[index]) && lines[index + 1].Trim().Length > 0)
            {
                targets.Add(lines[index + 1].Trim());
            }
        }

        return targets;
    }

    public static bool IsMarker(string line)
    {
        string trimmed = line.Trim();
        return trimmed == ReplacedMarker || trimmed.StartsWith(AnnotatedMarker, StringComparison.Ordinal);
    }
}
