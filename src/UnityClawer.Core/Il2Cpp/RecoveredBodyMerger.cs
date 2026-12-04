using System.Text;
using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

public sealed record BodyMergeStatistics
{
    public int FilesProcessed { get; set; }
    public int FilesChanged { get; set; }
    public int MethodsExamined { get; set; }
    public int MethodsReplaced { get; set; }
    public int MethodsAnnotated { get; set; }
    public int MethodsWithoutBody { get; set; }
    public int MethodsAlreadyClean { get; set; }
    public int CompanionFilesWritten { get; set; }
}

/// <summary>What to do with one method's recovered body.</summary>
internal enum BodyDisposition
{
    /// <summary>Cpp2IL's body stands on its own.</summary>
    Keep,

    /// <summary>Cpp2IL recovered nothing, so the decompilation is all there is.</summary>
    Replace,

    /// <summary>Both accounts are partial; keep the C# and file the decompilation beside it.</summary>
    Annotate,
}

/// <summary>
/// Puts Ghidra's account of what a method does into the C# that declares it.
/// </summary>
/// <remarks>
/// The two recovery paths fail in opposite directions. Cpp2IL reconstructs the shape of the
/// code correctly — the class, the signature, the modifiers, the field declarations — but
/// cannot say what a method does with a field it could not type, so those statements arrive
/// as numbered temporaries around a comment. Ghidra, given the same metadata as type
/// information, says exactly what the method does but says it in C, about a free function
/// with a receiver parameter.
///
/// Taking the declaration from one and the body from the other gives a file that is C# all
/// the way down and describes the real program. The declaration is always Cpp2IL's: it is
/// already right, and Ghidra's mangled signature is strictly less informative than the C#
/// one it was compiled from.
///
/// Which account is better cannot be decided from the two texts, and measurement says so:
/// replacing every body that carried a marker made 38 of 110 comparable methods worse against
/// the real source and only 2 better. The reason is that the compiler inlines. Where the
/// source reads <c>ConfigProvider.Get&lt;ColorConfig&gt;().GetIdByTier(tier)</c>, Cpp2IL keeps
/// the call and loses the receiver, while the machine code has no call at all — the callee's
/// arithmetic is spliced in — so the decompilation is faithful to the binary and further from
/// what was written. Neither is wrong; they fail in different directions.
///
/// So nothing is destroyed. The C# body stays, because it is the language the reader wants,
/// and the decompilation is written beside it as a companion file the reader can open for any
/// method whose C# does not add up. A body is replaced outright only where Cpp2IL recovered
/// nothing at all — an empty body, or one holding only placeholders — since there is then no
/// account to lose.
/// </remarks>
public sealed partial class RecoveredBodyMerger
{
    private readonly GhidraBodyIndex bodies;

    public RecoveredBodyMerger(GhidraBodyIndex bodies) => this.bodies = bodies;

    /// <summary>A namespace or type declaration, which together give the declaring type.</summary>
    [GeneratedRegex(@"^\s*(?:namespace|(?:(?:public|private|protected|internal|static|sealed|abstract|partial|unsafe|readonly|ref)\s+)*(?:class|struct|interface|record))\s+(?<name>[\w<>.|]+(?:, ?\w+>?)*)")]
    private static partial Regex ScopeDeclaration();

    [GeneratedRegex(@"^\s*namespace\s+(?<name>[\w.]+)")]
    private static partial Regex NamespaceDeclaration();

    /// <summary>
    /// A method declaration: modifiers, a return type, a name, a parameter list, no
    /// semicolon and no assignment. Compiler-generated names such as <c>&lt;Run&gt;b__0</c> count.
    /// </summary>
    [GeneratedRegex(@"^(?<indent>[ \t]*)(?:\[[^\]]*\]\s*)*(?<modifiers>(?:public|private|protected|internal|static|virtual|override|sealed|abstract|extern|unsafe|async|new|partial)\s+)+(?<rest>[^=;]*?)(?<=\s)(?<name>[A-Za-z_]\w*|<[^( ]*>\w[\w|]*)\s*(?<generics><[^(]*>)?\s*\((?<parameters>[^)]*)\)(?:\s+where\s.*)?\s*$")]
    private static partial Regex MethodDeclaration();

    /// <summary>An explicitly implemented interface method, which has no modifiers.</summary>
    [GeneratedRegex(@"^(?<indent>[ \t]*)[\w<>,.\[\]]+ (?<name>\w+(?:<[^(]*>)?\.\w+)\((?<parameters>[^)]*)\)\s*$")]
    private static partial Regex ExplicitMethodDeclaration();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?:(?:public|private|protected|internal)\s+)*(?<accessor>get|set|add|remove)\s*$")]
    private static partial Regex AccessorDeclaration();

    public BodyMergeStatistics MergeDirectory(
        string sourceDirectory,
        string targetDirectory,
        CancellationToken cancellationToken)
    {
        BodyMergeStatistics statistics = new();
        foreach (string file in Directory.EnumerateFiles(sourceDirectory, "*.cs", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(sourceDirectory, file);
            string destination = Path.Combine(targetDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            string[] lines = File.ReadAllText(file).Replace("\r\n", "\n").Split('\n');
            List<TranslatedBody> companions = [];

            // The companion is named after the file, not the type: one file often declares
            // several types — an enum or a helper beside the main class — and naming the
            // pointer after the declaring type sent 46 of this game's 1,447 pointers to a
            // file that was never written.
            string companionName = Path.GetFileNameWithoutExtension(relative) + ".decompiled.txt";
            bool changed = MergeLines(lines, statistics, companions, companionName, out string merged);
            File.WriteAllText(destination, merged);
            statistics.FilesProcessed++;
            if (changed)
            {
                statistics.FilesChanged++;
            }

            if (companions.Count > 0)
            {
                WriteCompanion(destination, companions);
                statistics.CompanionFilesWritten++;
            }
        }

        return statistics;
    }

    /// <summary>
    /// Writes the decompiled bodies for one type beside its C#.
    /// </summary>
    /// <remarks>
    /// A text file rather than more C#: it is not compilable, and giving it a <c>.cs</c>
    /// extension would put it in front of a compiler and an IDE as if it were.
    /// </remarks>
    private static void WriteCompanion(string csharpPath, List<TranslatedBody> bodies)
    {
        string path = Path.ChangeExtension(csharpPath, ".decompiled.txt");
        StringBuilder text = new();
        text.AppendLine("Decompiled from machine code by Ghidra, typed from the IL2CPP metadata.");
        text.AppendLine();
        text.AppendLine("This is what the compiled method does. The C# beside it is what Cpp2IL could");
        text.AppendLine("reconstruct of what was written; where the two disagree, this one describes the");
        text.AppendLine("binary and that one describes the source, and inlining is the usual reason.");
        text.AppendLine();
        foreach (TranslatedBody body in bodies)
        {
            text.AppendLine(new string('─', 78));
            text.AppendLine(body.ManagedName);
            text.AppendLine(new string('─', 78));
            text.AppendLine(body.Text);
            text.AppendLine();
        }

        File.WriteAllText(path, text.ToString());
    }

    private bool MergeLines(
        string[] lines,
        BodyMergeStatistics statistics,
        List<TranslatedBody> companions,
        string companionName,
        out string merged)
    {
        StringBuilder output = new();
        List<string> scope = [];
        string namespaceName = string.Empty;

        // A type's scope opens at its brace, not at its declaration: the two are on separate
        // lines in this output, and treating the declaration as the opening closes the scope
        // again immediately, because the brace depth has not moved yet.
        Stack<int> scopeDepths = new();
        string? pendingScope = null;
        int depth = 0;
        bool changed = false;

        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];

            if (TryMergeMethod(lines, ref index, namespaceName, scope, statistics, companions, companionName, output))
            {
                changed = true;
                continue;
            }

            Match namespaceMatch = NamespaceDeclaration().Match(line);
            if (namespaceMatch.Success)
            {
                namespaceName = namespaceMatch.Groups["name"].Value;
            }
            else
            {
                Match scopeMatch = ScopeDeclaration().Match(line);
                if (scopeMatch.Success)
                {
                    pendingScope = scopeMatch.Groups["name"].Value;
                }
            }

            output.Append(line).Append('\n');
            int previousDepth = depth;
            depth += line.Count(character => character == '{') - line.Count(character => character == '}');

            if (pendingScope is not null && depth > previousDepth)
            {
                scope.Add(pendingScope);
                scopeDepths.Push(previousDepth);
                pendingScope = null;
            }

            while (scopeDepths.Count > 0 && depth <= scopeDepths.Peek())
            {
                scopeDepths.Pop();
                if (scope.Count > 0)
                {
                    scope.RemoveAt(scope.Count - 1);
                }
            }
        }

        merged = output.ToString();
        return changed;
    }

    /// <summary>
    /// Decides what to do with one method, and writes the result.
    /// </summary>
    private bool TryMergeMethod(
        string[] lines,
        ref int index,
        string namespaceName,
        List<string> scope,
        BodyMergeStatistics statistics,
        List<TranslatedBody> companions,
        string companionName,
        StringBuilder output)
    {
        if (index + 1 >= lines.Length || lines[index + 1].Trim() != "{"
            || ReadDeclaration(lines, index, scope) is not { } declaration)
        {
            return false;
        }

        int bodyEnd = FindBlockEnd(lines, index + 1);
        if (bodyEnd < 0)
        {
            return false;
        }

        statistics.MethodsExamined++;
        string body = string.Join('\n', lines[(index + 1)..(bodyEnd + 1)]);

        string declaringType = string.Join('.', scope);
        if (namespaceName.Length > 0)
        {
            declaringType = $"{namespaceName}.{declaringType}";
        }

        TranslatedBody? translated = bodies.Find(declaringType, declaration.Name, declaration.Parameters);
        BodyDisposition disposition = Classify(body, translated);
        if (disposition == BodyDisposition.Keep)
        {
            statistics.MethodsAlreadyClean++;

            // The C# stands, but the decompilation is still the only account of what the
            // machine does, and it is often the only place a call Cpp2IL dropped is named.
            // Measurement put that at a fifth of the calls still missing, so it is filed
            // rather than discarded: keeping it costs a file, discarding it costs the answer.
            if (translated is not null)
            {
                companions.Add(translated);
            }

            return false;
        }

        if (translated is null)
        {
            statistics.MethodsWithoutBody++;
            return false;
        }

        string indent = declaration.Indent;
        if (disposition == BodyDisposition.Replace)
        {
            output.Append(indent)
                .Append("// Cpp2IL recovered no statements here; the body below is decompiled from\n")
                .Append(indent)
                .Append("// machine code by Ghidra, typed from the IL2CPP metadata.\n")
                .Append(lines[index]).Append('\n');
            output.Append(Reindent(translated.Body, indent)).Append('\n');
            index = bodyEnd;
            statistics.MethodsReplaced++;
            return true;
        }

        // Both accounts are partial, and which one is closer to the source varies by method,
        // so the C# is kept and the decompilation is filed beside it rather than swapped in.
        companions.Add(translated);
        output.Append(indent)
            .Append("// Partly unrecovered. What the compiled method does is in ")
            .Append(companionName)
            .Append('\n')
            .Append(lines[index]).Append('\n');

        // Only the declaration line has been consumed. The caller's loop advances past it,
        // so the brace and body that follow are emitted by the normal path — advancing here
        // as well would swallow the opening brace and leave the file unparseable.
        statistics.MethodsAnnotated++;
        return true;
    }

    /// <summary>
    /// Reads the declaration on a line and names it as the metadata does: <c>.ctor</c> for a
    /// constructor, <c>get_Save</c> for a getter. Accessors carry no parameter list.
    /// </summary>
    private static (string Indent, string Name, string? Parameters)? ReadDeclaration(
        string[] lines, int index, List<string> scope)
    {
        Match accessor = AccessorDeclaration().Match(lines[index]);
        if (accessor.Success)
        {
            string indent = accessor.Groups["indent"].Value;
            string? member = FindEnclosingMember(lines, index, indent.Length);
            if (member is null)
            {
                return null;
            }

            int nameStart = member.LastIndexOf('.') + 1;
            return (indent, $"{member[..nameStart]}{accessor.Groups["accessor"].Value}_{member[nameStart..]}", null);
        }

        Match method = MethodDeclaration().Match(lines[index]);
        if (!method.Success)
        {
            method = ExplicitMethodDeclaration().Match(lines[index]);
            return method.Success
                ? (method.Groups["indent"].Value, method.Groups["name"].Value, method.Groups["parameters"].Value)
                : null;
        }

        string name = method.Groups["name"].Value;
        if (scope.Count > 0 && method.Groups["rest"].Value.Trim().Length == 0
            && GhidraBodyIndex.MarkGeneric(scope[^1]) is var type && (type == name || type.StartsWith(name + "<", StringComparison.Ordinal)))
        {
            name = method.Groups["modifiers"].Value.Trim() == "static" ? ".cctor" : ".ctor";
        }
        else if (method.Groups["generics"].Success)
        {
            name += method.Groups["generics"].Value;
        }

        return (method.Groups["indent"].Value, name, method.Groups["parameters"].Value);
    }

    /// <summary>The property or event an accessor belongs to: the nearest line indented less.</summary>
    private static string? FindEnclosingMember(string[] lines, int index, int accessorIndent)
    {
        for (int line = index - 1; line >= 0; line--)
        {
            string trimmed = lines[line].Trim();
            if (trimmed.Length > 0 && trimmed != "{"
                && lines[line].Length - lines[line].TrimStart().Length < accessorIndent)
            {
                return trimmed[(trimmed.LastIndexOf(' ') + 1)..];
            }
        }

        return null;
    }

    /// <summary>An unrecovered value, which Cpp2IL numbers rather than names.</summary>
    [GeneratedRegex(@"\bobj\d+\b")]
    private static partial Regex UnrecoveredValue();

    /// <summary>
    /// ILSpy reporting that the IL it was given does not typecheck.
    /// </summary>
    /// <remarks>
    /// Emitted where the stack held one type and the instruction wanted another, which on
    /// reconstructed IL means the reconstruction was wrong. It is a statement by the
    /// decompiler that it could not follow the code, not a note about the code.
    /// </remarks>
    [GeneratedRegex(@"^\s*//IL_[0-9A-Fa-f]+: Expected ")]
    private static partial Regex DecompilerTypeComplaint();

    /// <summary>A local Cpp2IL emitted because it had no value to put in it.</summary>
    [GeneratedRegex(@"^\s*(?:\w[\w<>,.\[\]]*\s+)?\w+\s*=\s*(?:0|null|default\([^)]*\))\s*;\s*$")]
    private static partial Regex PlaceholderAssignment();

    /// <summary>
    /// Decides what should happen to one method's body.
    /// </summary>
    /// <remarks>
    /// Signals of failure are read off the text — the marker Cpp2IL leaves, the numbered
    /// placeholders it invents, ILSpy's complaint that the IL does not typecheck — and never
    /// an opinion about whether the code looks good. A body with none of them is Cpp2IL's
    /// best work and is left alone.
    ///
    /// Where there are signals, whether the decompilation is an improvement depends on the
    /// method, so the choice is not made: the C# is kept and the decompilation is filed
    /// beside it. Replacing outright is reserved for a body holding no statement that says
    /// anything — empty, or nothing but placeholders and complaints — where there is nothing
    /// to weigh it against.
    /// </remarks>
    private static BodyDisposition Classify(string body, TranslatedBody? translated)
    {
        bool marked = body.Contains("// il2cpp:", StringComparison.Ordinal) || UnrecoveredValue().IsMatch(body);

        string[] statements = body.Split('\n')
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && line != "{" && line != "}")
            .ToArray();

        // Cpp2IL builds that emit no method bodies leave "throw null;" in every one. That is a
        // stub, not a recovered statement, so it counts as nothing recovered.
        bool anyMeaning = statements.Any(statement =>
            !statement.StartsWith("//", StringComparison.Ordinal)
            && statement != "throw null;"
            && !PlaceholderAssignment().IsMatch(statement));

        if (statements.Length == 0)
        {
            // An empty method is ordinary in source, so emptiness alone decides nothing; the
            // body is only taken over when code was compiled at that address after all.
            return translated is not null && CountStatements(translated.Body) > 2
                ? BodyDisposition.Replace
                : BodyDisposition.Keep;
        }

        if (!anyMeaning)
        {
            // Statements that say nothing — placeholders and the decompiler's own complaints.
            // Whatever the decompilation holds, it cannot be worse than this.
            return translated is null ? BodyDisposition.Annotate : BodyDisposition.Replace;
        }

        return marked || statements.All(DecompilerTypeComplaint().IsMatch)
            ? BodyDisposition.Annotate
            : BodyDisposition.Keep;
    }

    private static int CountStatements(string body) => body.Split('\n')
        .Count(line => line.Trim().EndsWith(';') || line.Trim().EndsWith('{'));

    private static int FindBlockEnd(string[] lines, int openLine)
    {
        int depth = 0;
        for (int index = openLine; index < lines.Length; index++)
        {
            depth += lines[index].Count(character => character == '{')
                - lines[index].Count(character => character == '}');
            if (depth == 0)
            {
                return index;
            }
        }

        return -1;
    }

    private static string Reindent(string body, string indent)
    {
        StringBuilder result = new();
        string[] lines = body.Replace("\r\n", "\n").TrimEnd().Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            if (index > 0)
            {
                result.Append('\n');
            }

            result.Append(indent).Append(lines[index].TrimEnd());
        }

        return result.ToString();
    }
}
