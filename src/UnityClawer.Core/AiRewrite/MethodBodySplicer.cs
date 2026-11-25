using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace UnityClawer.Core.AiRewrite;

/// <summary>One method body proposed by the model.</summary>
public sealed record MethodRewrite(string Declaration, string Body, string Confidence, string Notes);

/// <summary>What happened to the proposals for one file.</summary>
public sealed record SpliceResult(string Text, int Applied, IReadOnlyList<string> Rejections);

/// <summary>
/// Puts model-written bodies into a C# file, accepting only what can be checked mechanically.
/// </summary>
/// <remarks>
/// The model is never trusted with the declaration: a proposal is matched to an existing
/// flagged declaration by its exact text, and only the block after it is swapped. Each body
/// must parse as C# on its own, and the file as a whole must not gain syntax errors; anything
/// else is rejected and the pipeline's body stays. Parsing proves the code is well-formed, not
/// that it is right — the comment written above every accepted body says so.
/// </remarks>
public static class MethodBodySplicer
{
    public static SpliceResult Apply(string csharp, string companionName, IReadOnlyList<MethodRewrite> rewrites)
    {
        List<string> lines = [.. csharp.Replace("\r\n", "\n").Split('\n')];
        List<string> rejections = [];
        int applied = 0;
        int baselineErrors = CountSyntaxErrors(csharp);

        foreach (MethodRewrite rewrite in rewrites)
        {
            string? problem = TryApplyOne(lines, rewrite, companionName);
            if (problem is null)
            {
                applied++;
            }
            else
            {
                rejections.Add($"{rewrite.Declaration}: {problem}");
            }
        }

        string text = string.Join('\n', lines);
        if (applied > 0 && CountSyntaxErrors(text) > baselineErrors)
        {
            // Each body parsed alone, so the file-level regression comes from the brace
            // matching around it; keep the file untouched rather than guess which one.
            return new SpliceResult(csharp, 0, [.. rejections, "file: spliced result added syntax errors; all rewrites dropped"]);
        }

        return new SpliceResult(text, applied, rejections);
    }

    private static string? TryApplyOne(List<string> lines, MethodRewrite rewrite, string companionName)
    {
        string declaration = rewrite.Declaration.Trim();
        int[] matches = Enumerable.Range(1, Math.Max(0, lines.Count - 1))
            .Where(candidate => lines[candidate].Trim() == declaration && AiRewriteTargets.IsMarker(lines[candidate - 1]))
            .ToArray();
        if (matches.Length == 0)
        {
            return "declaration not found among flagged methods";
        }

        // The same text flagged twice (a nested type, or identical overload text) cannot be
        // told apart from the answer, so neither is filled rather than risk the wrong one.
        if (matches.Length > 1)
        {
            return "declaration is flagged more than once in this file; ambiguous";
        }

        int index = matches[0];

        if (index + 1 >= lines.Count || !lines[index + 1].TrimStart().StartsWith('{'))
        {
            return "declaration is not followed by a body block";
        }

        int bodyEnd = FindBlockEnd(lines, index + 1);
        if (bodyEnd < 0)
        {
            return "body block in file is unbalanced";
        }

        string body = rewrite.Body.Replace("\r\n", "\n").Trim();

        // Exactly one block statement spanning the whole text: anything after its closing
        // brace (an extra member, a second block) would otherwise slip into the class.
        StatementSyntax statement = SyntaxFactory.ParseStatement(body);
        if (statement is not BlockSyntax
            || statement.FullSpan.Length != body.Length
            || statement.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
        {
            return "proposed body is not a single block that parses as C#";
        }

        string indent = lines[index][..(lines[index].Length - lines[index].TrimStart().Length)];
        List<string> replacement =
        [
            $"{indent}// AI-reconstructed from the Ghidra decompilation (confidence: {rewrite.Confidence}). Parses as C#;",
            $"{indent}// behaviour is unverified. The machine-code account is in {companionName}.",
        ];
        if (!string.IsNullOrWhiteSpace(rewrite.Notes))
        {
            replacement.Add($"{indent}// Note: {rewrite.Notes.ReplaceLineEndings(" ").Trim()}");
        }

        replacement.Add(lines[index]);
        replacement.AddRange(body.Split('\n').Select(line => line.Length == 0 ? line : indent + line.TrimEnd()));

        // The marker line(s) above the declaration describe the old body, so they go too.
        int start = index - 1;
        if (lines[start].Trim() == AiRewriteTargets.ReplacedMarker && start > 0
            && lines[start - 1].TrimStart().StartsWith("// Cpp2IL recovered no statements here", StringComparison.Ordinal))
        {
            start--;
        }

        lines.RemoveRange(start, bodyEnd - start + 1);
        lines.InsertRange(start, replacement);
        return null;
    }

    private static int CountSyntaxErrors(string text) => CSharpSyntaxTree.ParseText(text)
        .GetDiagnostics()
        .Count(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

    private static int FindBlockEnd(List<string> lines, int openLine)
    {
        int depth = 0;
        for (int index = openLine; index < lines.Count; index++)
        {
            depth += lines[index].Count(character => character == '{') - lines[index].Count(character => character == '}');
            if (depth == 0)
            {
                return index;
            }
        }

        return -1;
    }
}
