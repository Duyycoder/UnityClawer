using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

public sealed record Il2CppMapStatistics
{
    public int FilesProcessed { get; set; }
    public int FilesChanged { get; set; }
    public int MarkersTotal { get; set; }
    public int MarkersResolved { get; set; }
    public int StringLiteralsInlined { get; set; }
    public Dictionary<string, int> ResolvedByKind { get; } = [];
    public Dictionary<string, int> UnresolvedByKind { get; } = [];

    public void CountResolved(string kind) =>
        ResolvedByKind[kind] = ResolvedByKind.GetValueOrDefault(kind) + 1;

    public void CountUnresolved(string kind) =>
        UnresolvedByKind[kind] = UnresolvedByKind.GetValueOrDefault(kind) + 1;
}

/// <summary>
/// Replaces Cpp2IL decompiler markers in recovered C# with the metadata they stand for.
/// </summary>
/// <remarks>
/// Every marker becomes a comment carrying whatever the address resolved to, so the
/// <c>Cpp2ILHelpers</c> calls that make the output unreadable disappear without losing
/// provenance. String literals go further and are written back into the assignment they
/// belong to, because that assignment is provably the load the marker describes. Nothing
/// else is rewritten as code: a type or method token has no faithful C# expression, and
/// guessing one would be indistinguishable from invention.
///
/// Markers appearing in expression position, such as inside a <c>for</c> increment list,
/// are left untouched — a comment cannot stand in for an expression.
/// </remarks>
public sealed partial class Il2CppMarkerRewriter
{
    private readonly Il2CppMarkerResolver resolver;

    public Il2CppMarkerRewriter(Il2CppMarkerResolver resolver) => this.resolver = resolver;

    [GeneratedRegex(@"^(?<indent>[ \t]*)Cpp2ILHelpers\.NoteDecompilerIssue\(""(?<message>.*)""\);[ \t]*$")]
    private static partial Regex MarkerLine();

    [GeneratedRegex(@"^Unmanaged memory load: \[(?<address>[0-9A-Fa-f]+)\]$")]
    private static partial Regex DataLoadMarker();

    [GeneratedRegex(@"^Unmanaged memory load: \[(?<local>[^@\]]+?) @ (?<register>[A-Za-z0-9_]+)(?: \((?<type>.+)\))?\+(?<offset>[0-9A-Fa-f]+)\]$")]
    private static partial Regex FieldLoadMarker();

    [GeneratedRegex(@"^Method not found @(?<address>[0-9A-Fa-f]+)$")]
    private static partial Regex CallMarker();

    [GeneratedRegex(@"^(?<indent>[ \t]*)(?<type>object|string)\s+(?<name>\w+)\s*=\s*0;[ \t]*$")]
    private static partial Regex ObjectAssignedZero();

    [GeneratedRegex(@"^(?<indent>[ \t]*)return \((?:string|object)\)0;[ \t]*$")]
    private static partial Regex ReturnCastZero();

    /// <summary>
    /// A trailing colon means the previous line is a label or a switch case, both of
    /// which require a statement to follow. Scope resolution is the only other C#
    /// construct ending in a colon and it never ends a line on its own.
    /// </summary>
    private static bool IsLabel(string trimmedLine) =>
        trimmedLine.EndsWith(':') && !trimmedLine.EndsWith("::", StringComparison.Ordinal);

    public Il2CppMapStatistics RewriteDirectory(string sourceDirectory, string targetDirectory, CancellationToken cancellationToken)
    {
        Il2CppMapStatistics statistics = new();
        foreach (string file in Directory.EnumerateFiles(sourceDirectory, "*.cs", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(sourceDirectory, file);
            string destination = Path.Combine(targetDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            string[] lines = File.ReadAllLines(file);
            bool changed = RewriteLines(lines, statistics);
            File.WriteAllLines(destination, lines);
            statistics.FilesProcessed++;
            if (changed)
            {
                statistics.FilesChanged++;
            }
        }

        return statistics;
    }

    private bool RewriteLines(string[] lines, Il2CppMapStatistics statistics)
    {
        bool changed = false;
        string previousCode = string.Empty;

        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index];
            Match marker = MarkerLine().Match(line);
            if (!marker.Success)
            {
                string trimmed = line.Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    previousCode = trimmed;
                }

                continue;
            }

            statistics.MarkersTotal++;
            string message = marker.Groups["message"].Value;
            string indent = marker.Groups["indent"].Value;

            // A label needs a statement after it, so an empty one stands in for the marker.
            string prefix = IsLabel(previousCode) ? "; " : string.Empty;
            (string comment, MarkerResolution resolution, string kind) = Describe(message);

            if (resolution.Ok)
            {
                statistics.MarkersResolved++;
                statistics.CountResolved(kind);
            }
            else
            {
                statistics.CountUnresolved(kind);
            }

            lines[index] = $"{indent}{prefix}// il2cpp: {comment}";
            changed = true;
            previousCode = string.Empty;

            if (resolution.Kind == MarkerResolutionKind.StringLiteral
                && TryInlineLiteral(lines, index, resolution.Value))
            {
                statistics.StringLiteralsInlined++;
            }
        }

        return changed;
    }

    private (string Comment, MarkerResolution Resolution, string Kind) Describe(string message)
    {
        Match dataLoad = DataLoadMarker().Match(message);
        if (dataLoad.Success)
        {
            ulong address = ParseHex(dataLoad.Groups["address"].Value);
            MarkerResolution resolution = resolver.ResolveDataSlot(address);
            string comment = resolution.Kind switch
            {
                MarkerResolutionKind.StringLiteral =>
                    $"string literal \"{Il2CppMarkerResolver.ToCommentText(resolution.Value)}\"",
                MarkerResolutionKind.TypeMetadata => $"type token {resolution.Value}",
                MarkerResolutionKind.MethodMetadata => $"MethodInfo {resolution.Value}",
                MarkerResolutionKind.ManagedMethod => $"method pointer {resolution.Value}",
                _ => $"unresolved data load [0x{address:X}]",
            };

            return (comment, resolution, "data-load");
        }

        Match fieldLoad = FieldLoadMarker().Match(message);
        if (fieldLoad.Success)
        {
            string? type = fieldLoad.Groups["type"].Success ? fieldLoad.Groups["type"].Value : null;
            uint offset = (uint)ParseHex(fieldLoad.Groups["offset"].Value);
            MarkerResolution resolution = resolver.ResolveField(type, offset);
            string local = fieldLoad.Groups["local"].Value;
            string comment = resolution.Kind switch
            {
                MarkerResolutionKind.Field => $"field {resolution.Value} (via {local}, +0x{offset:X})",
                MarkerResolutionKind.RuntimeStruct => $"runtime {resolution.Value} (via {local})",
                _ => type is null
                    ? $"unresolved field load on {local} (+0x{offset:X}, type unknown)"
                    : $"unresolved field load {type}+0x{offset:X} (via {local})",
            };

            return (comment, resolution, "field-load");
        }

        Match call = CallMarker().Match(message);
        if (call.Success)
        {
            ulong address = ParseHex(call.Groups["address"].Value);
            MarkerResolution resolution = resolver.ResolveCallTarget(address);
            string comment = resolution.Kind switch
            {
                MarkerResolutionKind.ManagedMethod => $"call {resolution.Value}",
                MarkerResolutionKind.RuntimeSymbol => $"call runtime {resolution.Value}",
                _ => $"unresolved call target 0x{address:X}",
            };

            return (comment, resolution, "call");
        }

        return ($"cpp2il: {Il2CppMarkerResolver.ToCommentText(message)}", MarkerResolution.Unresolved, "other");
    }

    /// <summary>
    /// Writes a resolved literal into the assignment the load feeds, when the shape is unambiguous.
    /// </summary>
    private static bool TryInlineLiteral(string[] lines, int markerIndex, string value)
    {
        int target = markerIndex + 1;
        while (target < lines.Length && lines[target].Trim().Length == 0)
        {
            target++;
        }

        if (target >= lines.Length)
        {
            return false;
        }

        string literal = Il2CppMarkerResolver.ToCSharpLiteral(value);
        Match assignment = ObjectAssignedZero().Match(lines[target]);
        if (assignment.Success)
        {
            // The declared type is kept: narrowing it to string would break any later
            // assignment Cpp2IL made to the same local.
            lines[target] = string.Concat(
                assignment.Groups["indent"].Value,
                assignment.Groups["type"].Value,
                " ",
                assignment.Groups["name"].Value,
                " = ",
                literal,
                ";");
            return true;
        }

        Match returned = ReturnCastZero().Match(lines[target]);
        if (returned.Success)
        {
            lines[target] = $"{returned.Groups["indent"].Value}return {literal};";
            return true;
        }

        return false;
    }

    private static ulong ParseHex(string text) => Convert.ToUInt64(text, 16);
}
