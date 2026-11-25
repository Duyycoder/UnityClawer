using System.Text;
using System.Text.Json;

namespace UnityClawer.Core.AiRewrite;

/// <summary>The instructions and per-file message sent to the model.</summary>
public static class AiRewritePrompt
{
    /// <summary>Bumped whenever the prompt or schema changes, so cached answers are not reused.</summary>
    public const string Version = "1";

    public const string System = """
        You reconstruct C# method bodies for a Unity game recovered from an IL2CPP build that
        the user is authorized to analyze.

        For each listed method you get two accounts:
        - The C# file, recovered by Cpp2IL. Declarations, field names, types and the bodies of
          other methods are reliable. Flagged bodies are empty, partial, or full of numbered
          placeholders (obj1, obj2) and "// il2cpp:" comments.
        - The companion file: Ghidra's decompilation of the same method's machine code, typed
          from the IL2CPP metadata. It describes what the binary actually does.

        Write each flagged method's body as idiomatic C# that does what the machine code does.
        - Use the field, property, method and type names that appear in the C# file and the
          decompilation. Do not invent members, calls or constants that neither shows.
        - Drop IL2CPP runtime plumbing: il2cpp_codegen_* calls, class-init checks, null-check
          throws, MethodInfo* arguments, write barriers, and similar.
        - Field loads written as offsets (param_1 + 0x18) map to fields: use the C# file's field
          order and the decompilation's names to identify them. If unsure, keep a short
          // comment saying which offset you could not name.
        - Calls that were inlined by the compiler may appear as expanded arithmetic; when the
          C# file or names make the original call evident, prefer the call.
        - If a method cannot be reconstructed with reasonable confidence, still return it with
          confidence "low" and a body that keeps what is certain plus // comments for the rest.

        Return every listed method exactly once. "declaration" must be copied character for
        character from the list you were given. "body" is the complete block, starting with
        "{" and ending with "}", without the declaration. "notes" is one short sentence on
        anything uncertain, or empty.
        """;

    /// <summary>JSON schema for the structured response.</summary>
    public static Dictionary<string, JsonElement> Schema() => new()
    {
        ["type"] = JsonSerializer.SerializeToElement("object"),
        ["additionalProperties"] = JsonSerializer.SerializeToElement(false),
        ["required"] = JsonSerializer.SerializeToElement(new[] { "methods" }),
        ["properties"] = JsonSerializer.SerializeToElement(new Dictionary<string, object>
        {
            ["methods"] = new
            {
                type = "array",
                items = new Dictionary<string, object>
                {
                    ["type"] = "object",
                    ["additionalProperties"] = false,
                    ["required"] = new[] { "declaration", "body", "confidence", "notes" },
                    ["properties"] = new Dictionary<string, object>
                    {
                        ["declaration"] = new { type = "string" },
                        ["body"] = new { type = "string" },
                        ["confidence"] = new { type = "string", @enum = new[] { "high", "medium", "low" } },
                        ["notes"] = new { type = "string" },
                    },
                },
            },
        }),
    };

    public static string UserMessage(string relativePath, IReadOnlyList<string> targets, string csharp, string companion)
    {
        StringBuilder text = new();
        text.AppendLine($"File: {relativePath}");
        text.AppendLine();
        text.AppendLine("Flagged methods to reconstruct (copy these declarations exactly):");
        foreach (string target in targets)
        {
            text.AppendLine($"- {target}");
        }

        text.AppendLine();
        text.AppendLine("<csharp_file>");
        text.AppendLine(csharp);
        text.AppendLine("</csharp_file>");
        text.AppendLine();
        text.AppendLine("<ghidra_decompilation>");
        text.AppendLine(companion.Length == 0 ? "(none: every flagged body above was already replaced by it)" : companion);
        text.AppendLine("</ghidra_decompilation>");
        return text.ToString();
    }
}
