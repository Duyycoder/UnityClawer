using System.Diagnostics;
using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

public sealed class Il2CppDumperBackend : IAnalysisBackend
{
    public string Id => "il2cppdumper";

    public bool IsApplicable(AnalysisContext context) => Il2CppPairing.Build(context.Inventory).Count > 0;

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        ResolvedTool tool = context.Tools.Get("il2cppdumper");
        if (!tool.Available)
        {
            return BackendUtilities.MissingTool(Id, tool, startedAt, stopwatch);
        }

        List<OutputArtifact> outputs = [];
        List<string> warnings = [];
        int successes = 0;
        int failures = 0;
        bool anyTimeout = false;
        int? lastExitCode = null;

        foreach (Il2CppPair pair in Il2CppPairing.Build(context.Inventory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string pairId = Il2CppPairing.OutputId(pair.Binary);
            string outputDirectory = Path.Combine(context.OutputDirectory, "unity_il2cpp", "il2cppdumper", pairId);
            Directory.CreateDirectory(outputDirectory);

            // Success is judged partly by these files existing, so a previous run's copies
            // must not be able to vouch for this one.
            foreach (string stale in new[] { "script.json", "dump.cs", "il2cpp.h", "stringliteral.json" })
            {
                File.Delete(Path.Combine(outputDirectory, stale));
            }

            string logName = $"il2cppdumper-{pairId}.log";
            ProcessResult process = await BackendUtilities.RunToolAsync(
                context,
                tool,
                [pair.Binary.ExtractedPath, pair.Metadata.ExtractedPath, outputDirectory],
                context.WorkDirectory,
                logName,
                cancellationToken);

            lastExitCode = process.ExitCode;
            anyTimeout |= process.TimedOut;
            long fileCount = Directory.EnumerateFiles(outputDirectory, "*", SearchOption.AllDirectories).LongCount();
            outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = "il2cpp-metadata-symbols", Count = fileCount });
            if (!process.TimedOut && process.ExitCode == 0)
            {
                successes++;
            }
            else if (!process.TimedOut
                && File.Exists(Path.Combine(outputDirectory, "script.json"))
                && File.Exists(Path.Combine(outputDirectory, "dump.cs")))
            {
                // A stock install has "RequireAnyKey": true, so the tool finishes the dump and
                // then crashes waiting for a key on redirected input. The files it wrote are
                // complete; the exit code describes the pause, not the dump.
                successes++;
                warnings.Add($"Il2CppDumper exited {process.ExitCode} for {pairId} after writing its output; "
                    + "set RequireAnyKey to false in its config.json to silence this.");
            }
            else
            {
                failures++;
                warnings.Add($"Il2CppDumper was not clean for {pairId}; inspect {logName}.");
            }
        }

        stopwatch.Stop();
        return new BackendResult
        {
            Id = Id,
            Status = BackendUtilities.AggregateStatus(successes, failures, anyTimeout),
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            ToolPath = tool.ResolvedPath,
            ExitCode = lastExitCode,
            Warnings = warnings,
            Outputs = outputs,
        };
    }
}
