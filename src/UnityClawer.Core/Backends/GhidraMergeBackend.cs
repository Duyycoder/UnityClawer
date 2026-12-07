using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using UnityClawer.Core.Il2Cpp;
using UnityClawer.Core.Models;

namespace UnityClawer.Core.Backends;

/// <summary>
/// Rewrites the recovered C# so each method's body is the best account available of it.
/// </summary>
/// <remarks>
/// Runs after Ghidra and before the project is assembled, and is the stage that decides what
/// a reader actually sees: Cpp2IL's declaration with Ghidra's statements underneath, wherever
/// Cpp2IL could not recover the statements itself.
/// </remarks>
public sealed partial class GhidraMergeBackend : IAnalysisBackend
{
    public string Id => "ghidra-body-merge";

    public bool IsApplicable(AnalysisContext context) =>
        Il2CppPairing.PreferredPair(Il2CppPairing.Build(context.Inventory)) is not null;

    public Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        List<string> warnings = [];
        List<OutputArtifact> outputs = [];

        Il2CppPair pair = Il2CppPairing.PreferredPair(Il2CppPairing.Build(context.Inventory))!;
        string pairId = Il2CppPairing.OutputId(pair.Binary);
        string scriptJson = Path.Combine(
            context.OutputDirectory, "unity_il2cpp", "il2cppdumper", pairId, "script.json");
        string decompiled = Path.Combine(
            context.OutputDirectory,
            "native",
            pair.Binary.ModuleId,
            pair.Binary.Abi ?? "unknown",
            BackendUtilities.ArtifactOutputId(pair.Binary));
        string mapped = Path.Combine(context.OutputDirectory, "unity_il2cpp", "mapped_csharp", pairId);
        string merged = Path.Combine(context.OutputDirectory, "unity_il2cpp", "merged_csharp", pairId);

        if (!File.Exists(scriptJson) || !Directory.Exists(decompiled) || !Directory.Exists(mapped))
        {
            stopwatch.Stop();
            return Task.FromResult(new BackendResult
            {
                Id = Id,
                Status = BackendStatus.Skipped,
                StartedAt = startedAt,
                Duration = stopwatch.Elapsed,
                Warnings =
                [
                    "Nothing to merge: the metadata, the Ghidra decompilation and the mapped C# "
                    + "must all be present, and at least one was not.",
                ],
            });
        }

        Il2CppNameMap names = Il2CppNameMap.Load(scriptJson, cancellationToken);
        Il2CppScriptIndex script = Il2CppScriptIndex.Load(scriptJson);
        ulong? imageBase = GhidraSymbolTable.MeasureImageBase(ReadExportedAddresses(decompiled), script);
        GhidraSymbolTable? symbols = imageBase is null ? null : TryBuildSymbolTable(pair, scriptJson, script, imageBase.Value, warnings);
        GhidraBodyIndex index = GhidraBodyIndex.Build(
            decompiled,
            new GhidraBodyTranslator(names, symbols),
            cancellationToken,
            imageBase is null ? null : OverloadSource.From(script, imageBase.Value));
        BodyMergeStatistics statistics = new RecoveredBodyMerger(index).MergeDirectory(mapped, merged, cancellationToken);

        outputs.Add(new OutputArtifact { Path = merged, Kind = "csharp-merged", Count = statistics.FilesProcessed });
        if (index.AmbiguousCount > 0)
        {
            warnings.Add(
                $"{index.AmbiguousCount} method names matched more than one decompiled function, "
                + "usually overloads; their bodies were left as Cpp2IL recovered them because the "
                + "metadata symbol does not say which overload is which.");
        }

        if (statistics.MethodsReplaced == 0)
        {
            warnings.Add("No method body was replaced; the recovered C# is unchanged.");
        }

        if (symbols is null)
        {
            warnings.Add(
                "Raw addresses in the decompiled bodies were left as they are: the image base "
                + "could not be measured, and resolving against a guessed base would name every "
                + "address wrongly rather than leave it unnamed.");
        }

        stopwatch.Stop();
        return Task.FromResult(new BackendResult
        {
            Id = Id,
            Status = statistics.MethodsReplaced > 0 ? BackendStatus.Success : BackendStatus.Partial,
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Warnings = warnings,
            Outputs = outputs,
            Metrics = new Dictionary<string, long>
            {
                ["methodsExamined"] = statistics.MethodsExamined,
                ["bodiesAlreadyGood"] = statistics.MethodsAlreadyClean,
                ["bodiesReplaced"] = statistics.MethodsReplaced,
                ["bodiesAnnotated"] = statistics.MethodsAnnotated,
                ["bodiesUnrecovered"] = statistics.MethodsWithoutBody,
                ["companionFiles"] = statistics.CompanionFilesWritten,
                ["decompiledMethodsAvailable"] = index.Count,
                ["overloadsResolvedBySignature"] = index.OverloadsResolved,
                ["bodiesFromKuna"] = index.FromKuna,
            },
        });
    }

    /// <summary>
    /// Builds the address-to-symbol table, or returns null when anything it rests on is
    /// missing or disagrees.
    /// </summary>
    private static GhidraSymbolTable? TryBuildSymbolTable(
        Il2CppPair pair,
        string scriptJson,
        Il2CppScriptIndex script,
        ulong imageBase,
        List<string> warnings)
    {
        string dumpCs = Path.Combine(Path.GetDirectoryName(scriptJson)!, "dump.cs");
        if (!File.Exists(dumpCs))
        {
            return null;
        }

        try
        {
            using ElfImage image = ElfImage.Load(pair.Binary.ExtractedPath);
            return new GhidraSymbolTable(
                new Il2CppMarkerResolver(image, script, Il2CppTypeLayout.Load(dumpCs)),
                imageBase);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException)
        {
            warnings.Add($"Address symbols were unavailable: {exception.Message}");
            return null;
        }
    }

    /// <summary>
    /// Reads the name and address the exporter recorded above each decompiled function.
    /// </summary>
    private static IEnumerable<(string ManagedName, ulong GhidraAddress)> ReadExportedAddresses(string decompiled)
    {
        foreach (string file in Directory.EnumerateFiles(decompiled, "*.c", SearchOption.AllDirectories))
        {
            string? banner = File.ReadLines(file).FirstOrDefault();
            if (banner is null)
            {
                continue;
            }

            Match match = ExportBanner().Match(banner);
            if (match.Success
                && ulong.TryParse(match.Groups["address"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong address))
            {
                yield return (match.Groups["name"].Value, address);
            }
        }
    }

    [GeneratedRegex(@"^/\* Function: (?<name>.+?) @ (?<address>[0-9A-Fa-f]+) \*/")]
    private static partial Regex ExportBanner();
}
