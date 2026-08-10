using System.Diagnostics;
using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;

namespace UnityClawer.Core.Backends;

public sealed class ApktoolBackend : IAnalysisBackend
{
    public string Id => "apktool";

    public bool IsApplicable(AnalysisContext context) => context.Inventory.Modules.Any(module =>
        module.SourcePackagePath?.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) == true);

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        ResolvedTool tool = context.Tools.Get("apktool");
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

        foreach (ModuleRecord module in context.Inventory.Modules.Where(module =>
                     module.SourcePackagePath?.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) == true))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string outputDirectory = Path.Combine(context.OutputDirectory, "android", "apktool", module.Id);
            string logName = $"apktool-{module.Id}.log";
            ProcessResult process = await BackendUtilities.RunToolAsync(
                context,
                tool,
                ["d", "-f", "-o", outputDirectory, module.SourcePackagePath!],
                context.WorkDirectory,
                logName,
                cancellationToken);

            lastExitCode = process.ExitCode;
            anyTimeout |= process.TimedOut;
            long smaliCount = Directory.Exists(outputDirectory)
                ? Directory.EnumerateFiles(outputDirectory, "*.smali", SearchOption.AllDirectories).LongCount()
                : 0;
            outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = "smali-resources", Count = smaliCount });
            if (!process.TimedOut && process.ExitCode == 0)
            {
                successes++;
            }
            else
            {
                failures++;
                warnings.Add($"apktool was not clean for module {module.Id}; inspect {logName}.");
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
