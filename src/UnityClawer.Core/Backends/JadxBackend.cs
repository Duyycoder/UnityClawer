using System.Diagnostics;
using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

public sealed class JadxBackend : IAnalysisBackend
{
    public string Id => "jadx";

    public bool IsApplicable(AnalysisContext context) => context.Detection.DexCount > 0;

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        ResolvedTool tool = context.Tools.Get("jadx");
        if (!tool.Available)
        {
            return BackendUtilities.MissingTool(Id, tool, startedAt, stopwatch);
        }

        string[] modes = (context.Options.ExhaustiveDexRecovery, context.Options.Profile) switch
        {
            (false, _) => ["auto"],
            (_, AnalysisProfile.Fast) => ["auto"],
            (_, AnalysisProfile.Balanced) => ["auto", "simple"],
            _ => ["auto", "simple", "fallback"],
        };
        List<OutputArtifact> outputs = [];
        List<string> warnings = [];
        string? tinyMapping = null;
        if (context.Options.MappingPath is { } mapping)
        {
            tinyMapping = Path.Combine(context.WorkDirectory, "proguard-mapping.tiny");
            int classes = Android.ProguardMappingConverter.Convert(mapping, tinyMapping);
            warnings.Add($"Applied {classes:N0} class renames from {mapping}.");
        }

        int successes = 0;
        int failures = 0;
        bool anyTimeout = false;
        int? lastExitCode = null;

        foreach (IGrouping<string, ArtifactRecord> moduleDexFiles in context.Inventory.Artifacts
                     .Where(artifact => artifact.Kind == ArtifactKind.Dex)
                     .GroupBy(artifact => artifact.ModuleId, StringComparer.OrdinalIgnoreCase))
        {
            foreach (string mode in modes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string moduleHash = Hashing.ShortStableId(string.Join('|', moduleDexFiles.Select(dex => dex.Sha256)));
                string artifactId = $"{SafePaths.SanitizeSegment(moduleDexFiles.Key)}-{moduleHash}";
                string outputDirectory = Path.Combine(
                    context.OutputDirectory,
                    "android",
                    "variants",
                    $"jadx-{mode}",
                    artifactId);
                Directory.CreateDirectory(outputDirectory);
                string logName = $"jadx-{mode}-{artifactId}.log";
                List<string> arguments =
                [
                    "-d", outputDirectory,
                    "-r",
                    "--decompilation-mode", mode,
                    "--comments-level", "debug",
                    "--show-bad-code",
                    .. (tinyMapping is null ? [] : new[] { "--mappings-path", tinyMapping }),
                    .. moduleDexFiles.Select(dex => dex.ExtractedPath),
                ];
                ProcessResult process = await BackendUtilities.RunToolAsync(
                    context,
                    tool,
                    arguments,
                    context.WorkDirectory,
                    logName,
                    cancellationToken);

                lastExitCode = process.ExitCode;
                anyTimeout |= process.TimedOut;
                long javaCount = Directory.Exists(outputDirectory)
                    ? Directory.EnumerateFiles(outputDirectory, "*.java", SearchOption.AllDirectories).LongCount()
                    : 0;
                outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = $"java-{mode}", Count = javaCount });

                // jadx exits non-zero whenever any class fails, which is the normal
                // outcome on a real app: it still decompiled everything else. Treating
                // that as failure would report a run that produced tens of thousands of
                // files as having produced nothing.
                if (!process.TimedOut && javaCount > 0)
                {
                    successes++;
                    if (process.ExitCode != 0)
                    {
                        warnings.Add($"jadx {mode} could not decompile every class in module {moduleDexFiles.Key}; inspect {logName}.");
                    }
                }
                else
                {
                    failures++;
                    warnings.Add($"jadx {mode} produced no source for module {moduleDexFiles.Key}; inspect {logName}.");
                }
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
