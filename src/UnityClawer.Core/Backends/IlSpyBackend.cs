using System.Diagnostics;
using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

public sealed class IlSpyBackend : IAnalysisBackend
{
    public string Id => "ilspy-mono";

    public bool IsApplicable(AnalysisContext context) => context.Detection.ManagedAssemblyCount > 0;

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        ResolvedTool tool = context.Tools.Get("ilspycmd");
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

        HashSet<string> usedDirectoryNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (ArtifactRecord assembly in context.Inventory.Artifacts.Where(artifact => artifact.Kind == ArtifactKind.ManagedAssembly))
        {
            cancellationToken.ThrowIfCancellationRequested();

            // The directory is named after the assembly rather than after the artifact,
            // because later stages read the assembly identity back out of this path.
            // Only a genuine collision falls back to the artifact id.
            string assemblyName = SafePaths.SanitizeSegment(Path.GetFileNameWithoutExtension(assembly.RelativePath));
            string directoryName = usedDirectoryNames.Add(assemblyName)
                ? assemblyName
                : BackendUtilities.ArtifactOutputId(assembly);
            string outputDirectory = Path.Combine(
                context.OutputDirectory,
                "unity_mono",
                "csharp",
                directoryName);
            Directory.CreateDirectory(outputDirectory);
            string logName = $"ilspy-mono-{BackendUtilities.ArtifactOutputId(assembly)}.log";
            ProcessResult process = await BackendUtilities.DecompileAssemblyAsync(
                context,
                tool,
                assembly.ExtractedPath,
                outputDirectory,
                logName,
                cancellationToken);

            lastExitCode = process.ExitCode;
            anyTimeout |= process.TimedOut;
            long sourceCount = Directory.EnumerateFiles(outputDirectory, "*.cs", SearchOption.AllDirectories).LongCount();
            outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = "csharp-mono", Count = sourceCount });
            if (!process.TimedOut && process.ExitCode == 0)
            {
                successes++;
            }
            else
            {
                failures++;
                warnings.Add($"ILSpy was not clean for {assembly.ModuleId}/{assembly.RelativePath}; inspect {logName}.");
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
