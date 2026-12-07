using System.Text;
using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// One decompiled function, rewritten from Il2CppDumper's C dialect into C# spelling.
/// </summary>
public sealed record TranslatedBody(string ManagedName, string Signature, string Body)
{
    public string Text => $"{Signature}\n{Body}";

    /// <summary>Whether kuna decompiled it rather than Ghidra.</summary>
    public bool FromKuna { get; init; }
}

/// <summary>
/// Rewrites Ghidra's decompilation of an IL2CPP method into something a C# developer reads.
/// </summary>
/// <remarks>
/// Ghidra decompiles <c>libil2cpp</c> as what it is — C over the structs Il2CppDumper
/// declared — so a one-line property setter arrives as
/// <c>(__this-&gt;fields)._attachedSlot = slot;</c> inside a function whose parameters are
/// <c>_BaseCode_CardSlot_o *</c>. Every difference from the original C# there is spelling:
/// the field is named, the assignment is the real one, only the notation is foreign.
///
/// This translates the notation and nothing else. Each rewrite below is a spelling rule with
/// no judgement in it — a field access is still that field, a null pointer constant is still
/// null. Anything requiring an inference about what the code *means* is left exactly as
/// Ghidra wrote it, because a plausible-looking guess is worse than visibly foreign syntax:
/// the reader can see the second kind and cannot see the first.
/// </remarks>
public sealed partial class GhidraBodyTranslator
{
    private readonly Il2CppNameMap names;
    private readonly GhidraSymbolTable? symbols;

    /// <param name="symbols">
    /// Names the raw addresses left in the body. Optional because the rest of the translation
    /// stands on its own, and the binary it needs is not always at hand.
    /// </param>
    public GhidraBodyTranslator(Il2CppNameMap names, GhidraSymbolTable? symbols = null)
    {
        this.names = names;
        this.symbols = symbols;
    }

    /// <summary>
    /// The managed symbol, from either the exporter's banner or Ghidra's own plate comment.
    /// </summary>
    /// <remarks>
    /// Both are present in a normal export, but only the plate comment is guaranteed: it is
    /// written by the metadata pass into the program itself, so it survives whatever wrote
    /// the file out.
    /// </remarks>
    [GeneratedRegex(@"^/\*\s*(?:Function:\s*)?(?<name>[^\s*][^*]*?\$\$[^*]*?)\s*(?:@\s*[0-9A-Fa-f]+\s*)?\*/\s*$")]
    private static partial Regex FunctionBanner();

    [GeneratedRegex(@"^/\* .*\*/\s*$")]
    private static partial Regex BlockComment();

    /// <summary>A mangled IL2CPP struct name, always suffixed by Il2CppDumper.</summary>
    [GeneratedRegex(@"\b(?<name>\w+_(?:o|c|Fields|StaticFields|VTable|array))\b")]
    private static partial Regex MangledType();

    /// <summary>Ghidra parenthesises the struct hop: <c>(x-&gt;fields).name</c>.</summary>
    [GeneratedRegex(@"\((?<target>\w+)->fields\)\.")]
    private static partial Regex ParenthesisedFieldHop();

    [GeneratedRegex(@"\b(?<target>\w+)->fields\.")]
    private static partial Regex FieldHop();

    /// <summary>
    /// The same hop on a value type, which Ghidra reaches with a dot rather than an arrow.
    /// </summary>
    [GeneratedRegex(@"\b(?<target>\w+)\.fields\.")]
    private static partial Regex ValueFieldHop();

    /// <summary>A call to a compiled method, named after its metadata symbol.</summary>
    [GeneratedRegex(@"\b(?<function>\w+__\w+)\s*\(")]
    private static partial Regex MangledCall();

    /// <summary>A call to an address Ghidra had no function for.</summary>
    [GeneratedRegex(@"\bfunc_0x(?<address>[0-9a-fA-F]+)\b")]
    private static partial Regex RawCall();

    /// <summary>A load through the global offset table.</summary>
    [GeneratedRegex(@"\b(?:PTR_)?DAT_(?<address>[0-9a-fA-F]+)\b")]
    private static partial Regex GlobalOffsetTableSlot();

    /// <summary>
    /// The <c>MethodInfo</c> every compiled method takes as its last argument.
    /// </summary>
    /// <remarks>
    /// It is how the runtime passes generic context, never written at a C# call site, and
    /// present at every single one here.
    /// </remarks>
    [GeneratedRegex(@",\s*(?:\((?:struct\s+)?MethodInfo\s*\*+\)\s*0x0|\(?MethodInfo\s*\*+\)?\s*\w*|method(?:_\d+)?)\s*\)")]
    private static partial Regex TrailingMethodInfoArgument();

    /// <summary>A cast of the null pointer constant, which is just <c>null</c> in C#.</summary>
    [GeneratedRegex(@"\((?:struct\s+)?\w+\s*\*+\)\s*0x0\b")]
    private static partial Regex NullPointerCast();

    /// <summary>
    /// A local Ghidra invented, as opposed to one that stands for a variable in the source.
    /// </summary>
    /// <remarks>
    /// The decompiler names what it cannot attribute to a source variable after a scheme of
    /// its own — <c>uVar3</c>, <c>pPVar1</c>, <c>UVar25</c> for values it had to invent, and
    /// <c>extraout_</c>, <c>in_</c>, <c>unaff_</c> for registers it could not account for.
    /// Dozens of such declarations open a typical method and none says anything about the
    /// program.
    ///
    /// The tell is the name, not the type: <c>CardSlot *p_Var8</c> is as invented as
    /// <c>undefined8 uVar11</c>, and matching on type alone would keep the first. A
    /// declaration whose name does not fit the scheme is kept, because it came from the
    /// metadata and therefore stands for something the source declared.
    ///
    /// <c>MethodInfo</c> locals go too. They hold the runtime descriptor that IL2CPP threads
    /// through every call, which has no counterpart in the C# being reconstructed.
    /// </remarks>
    [GeneratedRegex(@"^\s*(?<type>(?!return\b|goto\b)\w+)(?:\s+\*{0,3}|\*{1,3})\s*(?<name>\w+)\s*(?:\[\s*\d*\s*\])?\s*;\s*$")]
    private static partial Regex LocalDeclaration();

    [GeneratedRegex(@"^(?:[A-Za-z_]{0,4}Var\d+|(?:extraout|in|unaff)_\w*|[A-Za-z_]{0,5}Stack[A-Za-z]?_\w+|\w+_\d{2})$")]
    private static partial Regex InventedLocalName();

    /// <summary>
    /// A pointer cast, which in C# is a plain cast because every reference already is one.
    /// </summary>
    [GeneratedRegex(@"\((?<type>[A-Za-z_][\w.<>,]*)\s*\*+\)")]
    private static partial Regex PointerCast();

    /// <summary>
    /// The constructor, which the metadata spells <c>.ctor</c> and which reads as one call
    /// too many once the type name is already in front of it.
    /// </summary>
    [GeneratedRegex(@"\b(?<type>[\w.<>,]+)\.\.ctor\(")]
    private static partial Regex ConstructorCall();

    /// <summary>
    /// A virtual call, made through the slot in the type's method table.
    /// </summary>
    /// <remarks>
    /// The slot carries the method's own name — <c>_11_SetActive</c> — so the call can be
    /// written the way it was in C#. The receiver is rewritten only when it is literally the
    /// first argument, which is what an instance call compiles to; anything else is left as
    /// the indirect call it is, rather than assumed to be one.
    /// </remarks>
    [GeneratedRegex(@"\(\*\((?:\(\(\w+ \*\)(?<target>\w+)->klass\)|(?<target>\w+)->klass)->vtable\)\._\d+_(?<method>\w+)\.methodPtr\)\s*\(\k<target>\s*(?<separator>[,)])\s*")]
    private static partial Regex VirtualCall();

    /// <summary>The <c>MethodInfo</c> a virtual call takes from its own slot.</summary>
    [GeneratedRegex(@"(?:,\s*|(?<=\())\((?:\(\(\w+ \*\)\w+->klass\)|\w+->klass)->vtable\)\._\w+\.method\s*\)")]
    private static partial Regex VirtualMethodInfoArgument();

    /// <summary>
    /// A statement that only moves a value between locals the decompiler invented.
    /// </summary>
    /// <remarks>
    /// These come from register allocation, not from the source: <c>CONCAT44</c> and its
    /// siblings are Ghidra's notation for reading half a register, and an assignment between
    /// two invented names carries nothing across. Both are dropped only when the destination
    /// is itself invented and nothing reads it, so a value the method goes on to use survives.
    /// </remarks>
    [GeneratedRegex(@"^\s*(?<destination>\w+)\s*=\s*(?<source>(?:CONCAT|SUB|ZEXT|SEXT|CARRY|SBORROW)\d*\(.*\)|\w+|\*\(undefined8 \*\)PTR_DAT_\w+|\(\w+\)\s*\w+|.*->klass->vtable\)\.[\w.]+)\s*;\s*$")]
    private static partial Regex RegisterShuffle();

    [GeneratedRegex(@"\b[A-Za-z_]\w*")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"&\w*Stack\w*")]
    private static partial Regex StackAddress();

    /// <summary>
    /// A run-once guard on an untyped global: the block tests a flag and sets that same flag.
    /// </summary>
    /// <remarks>
    /// IL2CPP opens compiled methods by preparing the type's static state behind a flag, so
    /// this shape appears in method after method and describes the runtime rather than the
    /// game. It is removed on the strength of its structure, not on a guess about which
    /// runtime field is involved: the block assigns the very flag its condition tests, so it
    /// provably runs at most once, and something that runs at most once per process is
    /// initialisation. <c>bRam</c> and <c>DAT_</c> are Ghidra's spellings for memory belonging to no
    /// declared variable, which a field of the game's own would not be.
    ///
    /// Guards whose flag is not assigned inside the block are left alone — the shape alone
    /// would not establish anything, and deleting a block one cannot account for is
    /// indistinguishable from inventing the code that remains.
    /// </remarks>
    [GeneratedRegex(@"(?m)^(?<indent>[ \t]*)if \((?:\((?<flag>(?:bRam|DAT_)[0-9a-fA-F]+) & 1\) == 0|(?<flag>(?:bRam|DAT_)[0-9a-fA-F]+) == '\\0')\) \{\r?\n(?<body>(?:.*\r?\n)*?)\k<indent>\}\r?\n")]
    private static partial Regex RunOnceGuard();

    /// <summary>
    /// Translates one exported function. Returns <see langword="null"/> when the text is not
    /// a managed method, so runtime helpers are skipped rather than half-translated.
    /// </summary>
    /// <param name="boilerplate">The runtime helpers of this build, when there was enough code to learn them from.</param>
    public TranslatedBody? Translate(string decompiledC, Il2CppBoilerplate? boilerplate = null)
    {
        string[] lines = decompiledC.Replace("\r\n", "\n").Split('\n');
        string? managedName = null;
        int index = 0;

        for (; index < lines.Length; index++)
        {
            Match banner = FunctionBanner().Match(lines[index]);
            if (banner.Success)
            {
                managedName ??= banner.Groups["name"].Value;
                continue;
            }

            // Ghidra's warnings and the repeated name comment carry nothing the reader needs.
            if (lines[index].Trim().Length == 0 || BlockComment().IsMatch(lines[index]))
            {
                continue;
            }

            break;
        }

        if (managedName is null || !managedName.Contains("$$", StringComparison.Ordinal) || index >= lines.Length)
        {
            return null;
        }

        int bodyStart = Array.FindIndex(lines, index, line => line.TrimStart().StartsWith('{'));
        if (bodyStart < 0)
        {
            return null;
        }

        string signature = string.Join(' ', lines[index..bodyStart].Select(line => line.Trim()))
            .Replace("  ", " ", StringComparison.Ordinal)
            .Trim();

        StringBuilder body = new();
        for (int line = bodyStart; line < lines.Length; line++)
        {
            body.AppendLine(lines[line]);
        }

        return new TranslatedBody(
            managedName,
            TranslateSignature(signature, managedName),
            TranslateBody(body.ToString(), boilerplate));
    }

    /// <summary>
    /// Rewrites the C signature as the managed one, dropping the two parameters that exist
    /// only because IL2CPP compiles methods as free functions.
    /// </summary>
    private string TranslateSignature(string signature, string managedName)
    {
        int open = signature.IndexOf('(', StringComparison.Ordinal);
        int close = signature.LastIndexOf(')');
        if (open < 0 || close <= open)
        {
            return Demangle(signature);
        }

        string returnType = Demangle(signature[..open].Trim());
        int lastSpace = returnType.LastIndexOf(' ');
        returnType = lastSpace < 0 ? returnType : returnType[..lastSpace].Trim();

        List<string> parameters = [];
        foreach (string parameter in SplitParameters(signature[(open + 1)..close]))
        {
            string trimmed = parameter.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            // "__this" is the receiver and "method" is IL2CPP's MethodInfo; both are an
            // artefact of the calling convention rather than part of the C# signature.
            if (trimmed.EndsWith("__this", StringComparison.Ordinal)
                || trimmed.EndsWith("*method", StringComparison.Ordinal)
                || trimmed.EndsWith("* method", StringComparison.Ordinal))
            {
                continue;
            }

            parameters.Add(Demangle(trimmed).Replace("*", string.Empty, StringComparison.Ordinal).Trim());
        }

        string method = managedName[(managedName.IndexOf("$$", StringComparison.Ordinal) + 2)..];
        return $"{returnType} {method}({string.Join(", ", parameters)})";
    }

    private string TranslateBody(string body, Il2CppBoilerplate? boilerplate)
    {
        string result = StripRunOnceGuards(body.Replace("\r\n", "\n", StringComparison.Ordinal));
        result = boilerplate?.Strip(result, DataAt) ?? result;
        result = StripGhidraTemporaries(result);

        // Virtual calls go before the direct ones: the slot expression contains an arrow hop
        // that the field rewrites below would otherwise take apart first.
        result = VirtualCall().Replace(result, match => match.Groups["separator"].Value == ")"
            ? $"{match.Groups["target"].Value}.{match.Groups["method"].Value}()"
            : $"{match.Groups["target"].Value}.{match.Groups["method"].Value}(");
        result = VirtualMethodInfoArgument().Replace(result, ")");

        // Naming the call sites means the field rewrites below do not have to reason about
        // identifiers that are about to change.
        result = MangledCall().Replace(result, match =>
        {
            string function = match.Groups["function"].Value;
            return $"{names.TranslateFunction(function) ?? function}(";
        });
        result = TrailingMethodInfoArgument().Replace(result, ")");

        if (symbols is not null)
        {
            result = RawCall().Replace(result, match =>
            {
                ulong address = Convert.ToUInt64(match.Groups["address"].Value, 16);
                return symbols.ResolveCall(address) ?? match.Value;
            });

            result = GlobalOffsetTableSlot().Replace(result, match =>
            {
                ulong address = Convert.ToUInt64(match.Groups["address"].Value, 16);
                return symbols.ResolveData(address) ?? match.Value;
            });
        }

        result = ParenthesisedFieldHop().Replace(result, "${target}.");
        result = FieldHop().Replace(result, "${target}.");
        result = ValueFieldHop().Replace(result, "${target}.");

        // With the hop rewritten, an access on the receiver reads as a bare field, which is
        // how it was written in the source.
        result = result.Replace("__this.", string.Empty, StringComparison.Ordinal);
        result = Regex.Replace(result, @"\b__this\b", "this");

        result = NullPointerCast().Replace(result, "null");
        result = Demangle(result);

        // Casts and constructor spelling come last: both match on the demangled type name.
        result = ConstructorCall().Replace(result, "${type}.ctor(");
        result = PointerCast().Replace(result, "(${type})");

        // A void method ends with an explicit return that C# does not need.
        result = Regex.Replace(result, @"\n\s*return;\s*\n\}", "\n}");
        return result.TrimEnd();
    }

    private string? DataAt(string slot) =>
        symbols?.ResolveData(Convert.ToUInt64(slot[(slot.LastIndexOf('_') + 1)..], 16));

    /// <summary>
    /// Removes run-once initialisation guards, keeping any whose flag it cannot account for.
    /// </summary>
    private static string StripRunOnceGuards(string body) => RunOnceGuard().Replace(body, match =>
    {
        string flag = match.Groups["flag"].Value;
        string guarded = match.Groups["body"].Value;
        bool setsItsOwnFlag = guarded.Contains($"{flag} = 1", StringComparison.Ordinal)
            || guarded.Contains($"{flag} = '\\x01'", StringComparison.Ordinal);
        return setsItsOwnFlag ? string.Empty : match.Value;
    });

    private static string StripGhidraTemporaries(string body)
    {
        List<string> kept = [];
        foreach (string line in body.Split('\n'))
        {
            Match declaration = LocalDeclaration().Match(line);
            if (declaration.Success
                && (InventedLocalName().IsMatch(declaration.Groups["name"].Value)
                    || declaration.Groups["type"].Value == "MethodInfo"))
            {
                continue;
            }

            kept.Add(line);
        }

        // A name is read when it appears anywhere but as the target of a plain assignment.
        HashSet<string> read = new(StringComparer.Ordinal);
        foreach (string line in kept)
        {
            Match shuffle = RegisterShuffle().Match(line);
            read.UnionWith(Identifier().Matches(shuffle.Success ? shuffle.Groups["source"].Value : line)
                .Select(match => match.Value));
        }

        // Where Ghidra lost a delegate constructor's arguments, an unread slot names its method.
        bool argumentsLost = body.Contains("_ctor();", StringComparison.Ordinal);

        // Ghidra splits a struct on the stack into neighbouring locals and passes the address of
        // the first, so the others are read without being named.
        bool stackPassedByAddress = StackAddress().IsMatch(body);
        kept.RemoveAll(line => RegisterShuffle().Match(line) is { Success: true } shuffle
            && !(stackPassedByAddress && shuffle.Groups["destination"].Value.Contains("Stack", StringComparison.Ordinal))
            && !(argumentsLost && shuffle.Groups["source"].Value.StartsWith("*(", StringComparison.Ordinal))
            && InventedLocalName().IsMatch(shuffle.Groups["destination"].Value)
            && !read.Contains(shuffle.Groups["destination"].Value));

        // Two blank lines where a declaration block used to be reads as a gap, not as tidy.
        return CollapseBlankRuns(string.Join('\n', kept));
    }

    private static string CollapseBlankRuns(string text)
    {
        StringBuilder result = new();
        bool previousBlank = false;
        foreach (string line in text.Split('\n'))
        {
            bool blank = line.Trim().Length == 0;
            if (blank && previousBlank)
            {
                continue;
            }

            result.Append(line).Append('\n');
            previousBlank = blank;
        }

        return result.ToString();
    }

    /// <summary>Replaces every mangled type name the metadata can account for.</summary>
    private string Demangle(string text) => MangledType().Replace(text, match =>
    {
        string mangled = match.Groups["name"].Value;
        return names.TranslateShort(mangled) ?? mangled;
    });

    private static IEnumerable<string> SplitParameters(string parameters)
    {
        int depth = 0;
        int start = 0;
        for (int index = 0; index < parameters.Length; index++)
        {
            char character = parameters[index];
            if (character is '(' or '<' or '[')
            {
                depth++;
            }
            else if (character is ')' or '>' or ']')
            {
                depth--;
            }
            else if (character == ',' && depth == 0)
            {
                yield return parameters[start..index];
                start = index + 1;
            }
        }

        if (start < parameters.Length)
        {
            yield return parameters[start..];
        }
    }
}
