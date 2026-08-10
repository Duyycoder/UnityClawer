using System.Diagnostics;
using UnityClawer.Core.Il2Cpp;
using UnityClawer.Core.Models;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

/// <summary>
/// Joins Il2CppDumper's address maps back into the C# recovered from Cpp2IL.
/// </summary>
/// <remarks>
/// Cpp2IL and Il2CppDumper read the same binary but keep what they learn apart:
/// Cpp2IL produces method bodies with unresolved addresses, Il2CppDumper produces
/// names for those addresses without bodies. Neither is complete alone. This stage
/// runs after both and joins them, which is why it needs no external tool of its own.
/// Output goes to a separate tree so the raw Cpp2IL result stays intact.
/// </remarks>
public sealed class Il2CppMetadataMapBackend : IAnalysisBackend
{
    public string Id => "il2cpp-metadata-map";

    public bool IsApplicable(AnalysisContext context) =>
        Il2CppPairing.Build(context.Inventory).Count > 0
        && Directory.Exists(Path.Combine(context.OutputDirectory, "unity_il2cpp", "recovered_csharp"));

    public Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        List<OutputArtifact> outputs = [];
        List<string> warnings = [];
        Dictionary<string, long> metrics = [];
        int successes = 0;
        int failures = 0;

        string recoveredRoot = Path.Combine(context.OutputDirectory, "unity_il2cpp", "recovered_csharp");
        string dumperRoot = Path.Combine(context.OutputDirectory, "unity_il2cpp", "il2cppdumper");

        foreach (Il2CppPair pair in Il2CppPairing.Build(context.Inventory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string pairId = $"{SafePaths.SanitizeSegment(pair.Binary.Abi ?? "unknown")}-{pair.Binary.Sha256[..8]}";
            string recovered = Path.Combine(recoveredRoot, pairId);
            string dumper = Path.Combine(dumperRoot, pairId);
            if (!Directory.Exists(recovered))
            {
                continue;
            }

            if (!Directory.Exists(dumper))
            {
                failures++;
                warnings.Add($"No Il2CppDumper output for {pairId}; recovered C# was left unmapped.");
                continue;
            }

            try
            {
                using Il2CppMappingSession session = Il2CppMappingSession.Open(pair.Binary.ExtractedPath, dumper);
                foreach (string assemblyDirectory in Directory.GetDirectories(recovered))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string assemblyName = Path.GetFileName(assemblyDirectory);
                    string target = Path.Combine(
                        context.OutputDirectory, "unity_il2cpp", "mapped_csharp", pairId, assemblyName);
                    Il2CppMapStatistics statistics = session.Map(assemblyDirectory, target, cancellationToken);
                    outputs.Add(new OutputArtifact
                    {
                        Path = target,
                        Kind = "csharp-il2cpp-mapped",
                        Count = statistics.FilesProcessed,
                    });

                    // Summed across assemblies: the run as a whole is what a reader judges,
                    // and a per-assembly breakdown would bury that in dozens of rows.
                    metrics["markersTotal"] = metrics.GetValueOrDefault("markersTotal") + statistics.MarkersTotal;
                    metrics["markersResolved"] = metrics.GetValueOrDefault("markersResolved") + statistics.MarkersResolved;
                    metrics["stringLiteralsInlined"] =
                        metrics.GetValueOrDefault("stringLiteralsInlined") + statistics.StringLiteralsInlined;

                    if (statistics.MarkersTotal > 0 && statistics.MarkersResolved == 0)
                    {
                        warnings.Add(
                            $"No marker in {assemblyName} resolved against {pairId}; the binary and metadata may not match.");
                    }
                }

                successes++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failures++;
                warnings.Add($"Metadata mapping failed for {pairId}: {exception.Message}");
            }
        }

        stopwatch.Stop();
        return Task.FromResult(new BackendResult
        {
            Id = Id,
            Status = successes == 0 && failures == 0
                ? BackendStatus.Skipped
                : BackendUtilities.AggregateStatus(successes, failures, anyTimeout: false),
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Warnings = warnings,
            Outputs = outputs,
            Metrics = metrics,
        });
    }
}
