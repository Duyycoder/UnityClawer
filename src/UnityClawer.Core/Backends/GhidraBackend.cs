using System.Diagnostics;
using System.Text.RegularExpressions;
using UnityClawer.Core.Il2Cpp;
using UnityClawer.Core.Models;
using UnityClawer.Core.Projects;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

/// <summary>
/// Decompiles native libraries with Ghidra, and above all <c>libil2cpp</c>.
/// </summary>
/// <remarks>
/// For an IL2CPP build this is the only pass that can see what a method actually does with
/// its fields. Cpp2IL reconstructs IL from machine code without knowing the type of the
/// object in any given register, so a field access survives only as an offset it cannot
/// name. Ghidra, handed the struct layouts and function signatures that Il2CppDumper
/// recovered from the metadata, resolves those offsets to real field names.
///
/// That makes the metadata mandatory rather than a nicety: without it the run still
/// completes and still emits pseudocode, but the pseudocode is unnamed functions over
/// untyped pointers, which is the thing this pass exists to avoid. It is therefore treated
/// as a failure for the IL2CPP binary, not a warning.
/// </remarks>
public sealed partial class GhidraBackend : IAnalysisBackend
{
    public string Id => "ghidra-native";

    [GeneratedRegex(@"^\s*namespace\s+(?<name>[\w.]+)")]
    private static partial Regex NamespaceDeclaration();

    /// <summary>
    /// A type declaration, including the delegates and enums that share a file with a class.
    /// </summary>
    [GeneratedRegex(@"^\s*(?:(?:public|private|protected|internal|static|sealed|abstract|partial|unsafe|readonly|ref|new)\s+)*(?:class|struct|interface|enum|record|delegate)\s+(?:[\w<>,\[\]\.]+\s+)?(?<name>[A-Za-z_]\w*)")]
    private static partial Regex TypeDeclaration();

    public bool IsApplicable(AnalysisContext context) =>
        context.Options.Profile != AnalysisProfile.Fast
        && context.Detection.NativeLibraryCount > 0;

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        ResolvedTool tool = context.Tools.Get("ghidra");
        if (!tool.Available)
        {
            return BackendUtilities.MissingTool(Id, tool, startedAt, stopwatch);
        }

        string exportScript = Path.Combine(context.GhidraScriptDirectory, "ExportDecompiledFunctions.java");
        if (!File.Exists(exportScript))
        {
            stopwatch.Stop();
            return new BackendResult
            {
                Id = Id,
                Status = BackendStatus.Failed,
                StartedAt = startedAt,
                Duration = stopwatch.Elapsed,
                ToolPath = tool.ResolvedPath,
                Error = $"Ghidra export script was not found: {exportScript}",
            };
        }

        List<OutputArtifact> outputs = [];
        List<string> warnings = [];
        int successes = 0;
        int failures = 0;
        int considered = 0;
        bool anyTimeout = false;
        int? lastExitCode = null;

        Dictionary<string, string> heap = new(StringComparer.OrdinalIgnoreCase)
        {
            ["GHIDRA_HEADLESS_MAXMEM"] = context.Options.GhidraMaxHeap,
        };

        foreach (ArtifactRecord binary in SelectBinaries(context))
        {
            cancellationToken.ThrowIfCancellationRequested();
            considered++;
            bool isIl2Cpp = binary.Kind == ArtifactKind.Il2CppBinary;
            string artifactId = BackendUtilities.ArtifactOutputId(binary);
            string projectDirectory = Path.Combine(context.WorkDirectory, "ghidra-projects", artifactId);
            string outputDirectory = Path.Combine(context.OutputDirectory, "native", binary.ModuleId, binary.Abi ?? "unknown", artifactId);
            Directory.CreateDirectory(projectDirectory);
            Directory.CreateDirectory(outputDirectory);
            string logName = $"ghidra-{artifactId}.log";
            string projectName = $"UnityClawer-{Hashing.ShortStableId(binary.Id)}";
            bool reusable = CanReuseProject(context, projectDirectory, projectName, outputDirectory);
            List<string> arguments = [projectDirectory, projectName];
            if (context.Options.GhidraMaxCpu is int maxCpu)
            {
                // Auto-analysis runs one decompiler process per core, each up to several GB on
                // libil2cpp; capping the cores is what keeps the analysis inside the machine.
                arguments.AddRange(["-max-cpu", maxCpu.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
            }

            if (reusable)
            {
                // The saved program already carries the names, signatures and types from the
                // last run, so re-importing would spend half an hour recomputing them.
                arguments.AddRange(["-process", Path.GetFileName(binary.ExtractedPath), "-noanalysis"]);
                arguments.AddRange(["-scriptPath", context.GhidraScriptDirectory]);
                warnings.Add(
                    $"Reusing the analysed Ghidra project for {binary.ModuleId}/{binary.RelativePath}; "
                    + "delete its folder under work/ghidra-projects to start from the binary again.");
            }
            else
            {
                arguments.AddRange(["-import", binary.ExtractedPath, "-overwrite"]);
                arguments.AddRange(["-scriptPath", context.GhidraScriptDirectory]);
                if (isIl2Cpp && !TryAddMetadataScript(context, binary, arguments, warnings, cancellationToken))
                {
                    // Analysing the game's own library without its metadata burns the whole
                    // budget to produce output nothing downstream can use, so it is skipped
                    // rather than run blind.
                    failures++;
                    outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = "native-pseudocode", Count = 0 });
                    continue;
                }
            }

            arguments.AddRange(["-postScript", "ExportDecompiledFunctions.java", outputDirectory]);
            if (isIl2Cpp)
            {
                // Decompiling one method against the whole game's type archive was measured
                // at about two seconds, so the quarter of a million methods the metadata
                // names would take days. The export is restricted to the types the game
                // declares — the ones a reader opened the output for — which on a typical
                // title is under a tenth of that.
                string? ownedTypes = TryWriteOwnedTypeList(context, binary, warnings);
                arguments.Add(ownedTypes ?? "managed-only");
                if (context.Options.GhidraDecompileWorkers is int workers)
                {
                    arguments.Add($"workers:{workers}");
                }

                // Optional: a second account of every method, for the merge to choose from.
                if (context.Tools.Get("kuna").ResolvedPath is string kuna)
                {
                    arguments.Add($"kuna:{kuna}");
                }
            }
            ProcessResult process = await BackendUtilities.RunToolAsync(
                context,
                tool,
                arguments,
                context.WorkDirectory,
                logName,
                cancellationToken,
                timeout: isIl2Cpp ? context.Options.Il2CppNativeTimeout : null,
                environmentOverlay: heap);

            lastExitCode = process.ExitCode;
            anyTimeout |= process.TimedOut;
            long pseudoCodeCount = Directory.EnumerateFiles(outputDirectory, "*.c", SearchOption.AllDirectories).LongCount();
            outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = "native-pseudocode", Count = pseudoCodeCount });
            if (!process.TimedOut && process.ExitCode == 0)
            {
                successes++;
            }
            else
            {
                failures++;
                warnings.Add($"Ghidra was not clean for {binary.ModuleId}/{binary.RelativePath}; inspect {logName}.");
            }
        }

        stopwatch.Stop();

        // A Mono game has no libil2cpp, and without --deep there are no SDK libraries to
        // disassemble either, so the loop above never runs. That is this pass having nothing
        // to do, which is what every other backend in that position reports; calling it a
        // failure puts a red mark on a clean run and hides the real ones.
        return new BackendResult
        {
            Id = Id,
            Status = considered == 0
                ? BackendStatus.Skipped
                : BackendUtilities.AggregateStatus(successes, failures, anyTimeout),
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            ToolPath = tool.ResolvedPath,
            ExitCode = lastExitCode,
            Warnings = warnings,
            Outputs = outputs,
        };
    }

    /// <summary>
    /// Chooses which native libraries are worth Ghidra's time.
    /// </summary>
    /// <remarks>
    /// Every ABI in the package is a build of the same source, so only the preferred one is
    /// analysed; decompiling the rest repeats hours of work to produce the same answer.
    /// </remarks>
    private static IEnumerable<ArtifactRecord> SelectBinaries(AnalysisContext context)
    {
        Il2CppPair? preferred = Il2CppPairing.PreferredPair(Il2CppPairing.Build(context.Inventory));
        if (preferred is not null)
        {
            yield return preferred.Binary;
        }

        if (!context.Options.IncludeNativeAnalysis)
        {
            yield break;
        }

        foreach (ArtifactRecord artifact in context.Inventory.Artifacts)
        {
            if (artifact.Kind is not (ArtifactKind.NativeLibrary or ArtifactKind.UnityEngineNative))
            {
                continue;
            }

            if (context.Options.Profile == AnalysisProfile.Balanced && artifact.Kind == ArtifactKind.UnityEngineNative)
            {
                continue;
            }

            if (preferred is not null && !string.Equals(artifact.Abi, preferred.Binary.Abi, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            yield return artifact;
        }
    }

    /// <summary>
    /// Whether the previous run left a project worth picking up rather than rebuilding.
    /// </summary>
    /// <remarks>
    /// Ghidra saves the program with everything applied to it, so a project that has already
    /// been through the metadata pass can be reopened and exported again without repeating
    /// the twenty-odd minutes that pass costs on libil2cpp.
    ///
    /// Existing decompiled output is what makes it safe to assume the pass finished. A
    /// project whose import died halfway also leaves a <c>.gpr</c> behind, and reopening that
    /// one would export a program with no names in it — plausible-looking output that is
    /// silently worthless. Having written functions before is the evidence that it got past
    /// the metadata; without that evidence the binary is imported again.
    /// </remarks>
    private static bool CanReuseProject(
        AnalysisContext context,
        string projectDirectory,
        string projectName,
        string outputDirectory)
    {
        if (!context.Options.Resume)
        {
            return false;
        }

        if (!File.Exists(Path.Combine(projectDirectory, $"{projectName}.gpr")))
        {
            return false;
        }

        return Directory.Exists(outputDirectory)
            && Directory.EnumerateFiles(outputDirectory, "*.c", SearchOption.AllDirectories).Any();
    }

    /// <summary>
    /// Writes the list of types the game itself declares, and returns its path.
    /// </summary>
    /// <remarks>
    /// Taken from the assemblies the earlier stages already classified as the game's own, so
    /// the definition of "the game's code" is the one the rest of the pipeline uses rather
    /// than a second one invented here.
    ///
    /// The declarations are read rather than inferred from the file names. A file is named
    /// after one type but often declares several — an enum or a delegate beside the class it
    /// serves — and on this game naming from the path alone missed 297 of 2,156 types, whose
    /// methods would then never have been exported.
    ///
    /// Returns <see langword="null"/> when no such tree exists yet, leaving the caller to
    /// fall back to exporting every managed method: slower by a long way, but the alternative
    /// would be exporting nothing.
    /// </remarks>
    private static string? TryWriteOwnedTypeList(AnalysisContext context, ArtifactRecord binary, List<string> warnings)
    {
        string mapped = Path.Combine(
            context.OutputDirectory, "unity_il2cpp", "mapped_csharp", Il2CppPairing.OutputId(binary));
        if (!Directory.Exists(mapped))
        {
            warnings.Add(
                "No mapped C# was available to say which types the game declares, so every managed "
                + "method will be exported; expect the Ghidra pass to take far longer.");
            return null;
        }

        SortedSet<string> types = new(StringComparer.Ordinal);
        foreach (string assembly in Directory.EnumerateDirectories(mapped))
        {
            if (CodeOwnership.ClassifyAssembly(Path.GetFileName(assembly)) != CodeOwner.Game)
            {
                continue;
            }

            foreach (string file in Directory.EnumerateFiles(assembly, "*.cs", SearchOption.AllDirectories))
            {
                string namespaceName = string.Empty;
                foreach (string line in File.ReadLines(file))
                {
                    Match namespaceMatch = NamespaceDeclaration().Match(line);
                    if (namespaceMatch.Success)
                    {
                        namespaceName = namespaceMatch.Groups["name"].Value;
                        continue;
                    }

                    // SDKs shipped as source are compiled into the game's own assembly.
                    if (CodeOwnership.ClassifyNamespace(namespaceName) != CodeOwner.Game)
                    {
                        continue;
                    }

                    Match typeMatch = TypeDeclaration().Match(line);
                    if (typeMatch.Success)
                    {
                        string name = typeMatch.Groups["name"].Value;
                        types.Add(namespaceName.Length == 0 ? name : $"{namespaceName}.{name}");
                    }
                }
            }
        }

        if (types.Count == 0)
        {
            return null;
        }

        string path = Path.Combine(context.WorkDirectory, "il2cpp-headers", $"{Il2CppPairing.OutputId(binary)}-owned-types.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllLines(path, types);
        return path;
    }

    /// <summary>
    /// Adds the pre-analysis script that names and types the IL2CPP binary, reporting
    /// whether the metadata it needs was there.
    /// </summary>
    private static bool TryAddMetadataScript(
        AnalysisContext context,
        ArtifactRecord binary,
        List<string> arguments,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        string dumperDirectory = Path.Combine(
            context.OutputDirectory, "unity_il2cpp", "il2cppdumper", Il2CppPairing.OutputId(binary));
        string scriptJson = Path.Combine(dumperDirectory, "script.json");
        if (!File.Exists(scriptJson))
        {
            warnings.Add(
                $"Il2CppDumper produced no script.json for {binary.ModuleId}/{binary.RelativePath} "
                + $"(looked in {dumperDirectory}); the Ghidra pass over the game's own library was skipped, "
                + "because without names and types its output cannot be attributed to any managed method.");
            return false;
        }

        arguments.AddRange(["-preScript", "ApplyIl2CppMetadata.java", scriptJson]);

        // The header is what resolves a field offset to a field name. It is worth having but
        // not worth failing over: names and signatures alone already beat an unannotated run.
        string convertedHeader = Il2CppHeaderConverter.Convert(
            Path.Combine(dumperDirectory, "il2cpp.h"),
            Path.Combine(context.WorkDirectory, "il2cpp-headers", $"{Il2CppPairing.OutputId(binary)}.h"),
            cancellationToken)
            ?? string.Empty;

        if (convertedHeader.Length > 0)
        {
            arguments.Add(convertedHeader);
        }
        else
        {
            warnings.Add(
                $"No il2cpp.h accompanied {binary.ModuleId}/{binary.RelativePath}; "
                + "methods will be named but their field accesses stay as raw offsets.");
        }

        return true;
    }
}
