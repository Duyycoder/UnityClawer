using System.Text.RegularExpressions;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Rewrites the <c>il2cpp.h</c> Il2CppDumper emits into a dialect Ghidra's C parser accepts.
/// </summary>
/// <remarks>
/// Two things stop Ghidra parsing the header as written. It declares no fixed-width integer
/// types, because it expects a <c>stdint.h</c> that a bare parser has no include path for;
/// and it spells inheritance the C++ way, <c>struct Derived : Base {</c>, which the C parser
/// has no production for. Both are mechanical to fix, and fixing them is what turns a field
/// access at <c>+0xB8</c> into <c>_attachedSlot</c> in the decompiled output.
///
/// The rewrite is the one Il2CppDumper's own <c>il2cpp_header_to_ghidra.py</c> performs. It
/// is reimplemented here rather than invoked because that script assumes a working directory
/// holding <c>il2cpp.h</c>, writes its output beside it, and would add a Python dependency to
/// a pipeline that otherwise has none.
///
/// Conversion streams a line at a time: the headers run past 100 MB, and reading one into a
/// single string to hand to <see cref="Regex.Replace(string, string)"/> costs several times
/// that in peak allocation for no gain, since every rewrite is contained in one line.
/// </remarks>
public static partial class Il2CppHeaderConverter
{
    /// <summary>
    /// Fixed-width types the header uses but never defines.
    /// </summary>
    /// <remarks>
    /// Spelled as plain C rather than the <c>__int8</c> family the upstream script uses:
    /// those are an MSVC extension, and the binaries reaching this path are ELF. IL2CPP
    /// stores a managed <c>bool</c> in one byte, so <c>unsigned char</c> matches the layout
    /// while <c>_Bool</c> would depend on the parser modelling C99.
    /// </remarks>
    private const string PrimitivePrelude =
        """
        typedef unsigned char uint8_t;
        typedef unsigned short uint16_t;
        typedef unsigned int uint32_t;
        typedef unsigned long long uint64_t;
        typedef signed char int8_t;
        typedef short int16_t;
        typedef int int32_t;
        typedef long long int64_t;
        typedef long long intptr_t;
        typedef unsigned long long uintptr_t;
        typedef unsigned long long size_t;
        typedef unsigned char bool;

        """;

    /// <summary>
    /// Matches a C++ base clause on a struct declaration.
    /// </summary>
    /// <remarks>
    /// The trailing brace is what keeps this off bit-field members such as
    /// <c>int32_t flags : 3;</c>, which end in a semicolon and never in a brace.
    /// </remarks>
    [GeneratedRegex(@":\s*(?<base>\w+)\s*\{\s*$")]
    private static partial Regex BaseClause();

    /// <summary>
    /// Writes a Ghidra-parseable copy of <paramref name="headerPath"/> and returns its path,
    /// or <see langword="null"/> when the source header is absent.
    /// </summary>
    public static string? Convert(string headerPath, string outputPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(headerPath))
        {
            return null;
        }

        // Converting is minutes of I/O on a 100 MB header, and the result is a pure function
        // of the input, so a copy that is already newer than its source is reused as-is.
        if (File.Exists(outputPath)
            && File.GetLastWriteTimeUtc(outputPath) > File.GetLastWriteTimeUtc(headerPath))
        {
            return outputPath;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        string temporaryPath = outputPath + ".partial";

        using (StreamReader reader = new(headerPath))
        using (StreamWriter writer = new(temporaryPath))
        {
            writer.Write(PrimitivePrelude);
            while (reader.ReadLine() is { } line)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Match match = BaseClause().Match(line);
                if (match.Success)
                {
                    // "struct Derived : Base {" becomes "struct Derived {" followed by the
                    // base laid out first, which is where the C++ ABI puts it, so every
                    // inherited field keeps the offset the binary actually uses.
                    writer.WriteLine(string.Concat(line.AsSpan(0, match.Index), "{"));
                    writer.WriteLine($"    {match.Groups["base"].Value} super;");
                }
                else
                {
                    writer.WriteLine(line);
                }
            }
        }

        // Renaming last means an interrupted run cannot leave a truncated header that the
        // freshness check above would then hand to Ghidra as if it were complete.
        File.Move(temporaryPath, outputPath, overwrite: true);
        return outputPath;
    }
}
