using System.Text.Json;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// Holds the address maps for one IL2CPP binary while several assemblies are rewritten.
/// </summary>
/// <remarks>
/// Loading the maps costs a multi-hundred-megabyte read of <c>script.json</c> and
/// <c>dump.cs</c>, so the session is opened once per binary and reused across every
/// assembly recovered from it rather than reloaded per assembly.
/// </remarks>
public sealed class Il2CppMappingSession : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ElfImage image;

    private Il2CppMappingSession(ElfImage image, Il2CppMarkerRewriter rewriter, Il2CppScriptIndex script, Il2CppTypeLayout layout)
    {
        this.image = image;
        Rewriter = rewriter;
        SymbolCount = script.Count;
        TypeCount = layout.TypeCount;
        RelocationCount = image.RelativeRelocations.Count;
    }

    public Il2CppMarkerRewriter Rewriter { get; }

    public int SymbolCount { get; }

    public int TypeCount { get; }

    public int RelocationCount { get; }

    /// <summary>Opens a session from an IL2CPP binary and the matching Il2CppDumper output directory.</summary>
    public static Il2CppMappingSession Open(string binaryPath, string dumperDirectory)
    {
        string scriptJson = Path.Combine(dumperDirectory, "script.json");
        string dumpCs = Path.Combine(dumperDirectory, "dump.cs");
        if (!File.Exists(scriptJson))
        {
            throw new FileNotFoundException($"Il2CppDumper script.json is missing: {scriptJson}");
        }

        if (!File.Exists(dumpCs))
        {
            throw new FileNotFoundException($"Il2CppDumper dump.cs is missing: {dumpCs}");
        }

        ElfImage image = ElfImage.Load(binaryPath);
        try
        {
            Il2CppScriptIndex script = Il2CppScriptIndex.Load(scriptJson);
            Il2CppTypeLayout layout = Il2CppTypeLayout.Load(dumpCs);
            Il2CppMarkerRewriter rewriter = new(new Il2CppMarkerResolver(image, script, layout));
            return new Il2CppMappingSession(image, rewriter, script, layout);
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>Rewrites one assembly's recovered C# into <paramref name="targetDirectory"/>.</summary>
    public Il2CppMapStatistics Map(string sourceDirectory, string targetDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(targetDirectory);
        Il2CppMapStatistics statistics = Rewriter.RewriteDirectory(sourceDirectory, targetDirectory, cancellationToken);
        File.WriteAllText(
            Path.Combine(targetDirectory, "_il2cpp-map.json"),
            JsonSerializer.Serialize(
                new
                {
                    source = sourceDirectory,
                    relocations = RelocationCount,
                    symbols = SymbolCount,
                    types = TypeCount,
                    statistics.FilesProcessed,
                    statistics.FilesChanged,
                    statistics.MarkersTotal,
                    statistics.MarkersResolved,
                    statistics.StringLiteralsInlined,
                    resolvedByKind = statistics.ResolvedByKind,
                    unresolvedByKind = statistics.UnresolvedByKind,
                },
                JsonOptions));
        return statistics;
    }

    public void Dispose() => image.Dispose();
}
