using System.Diagnostics;
using UnityClawer.Core.Backends;
using UnityClawer.Core.Detection;
using UnityClawer.Core.Ingestion;
using UnityClawer.Core.Models;
using UnityClawer.Core.Reporting;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core;

public sealed class AnalysisOrchestrator
{
    public async Task<AnalysisRunResult> AnalyzeAsync(AnalysisOptions options, CancellationToken cancellationToken = default)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        string inputPath = Path.GetFullPath(options.InputPath);
        string outputDirectory = Path.GetFullPath(options.OutputDirectory);
        ValidatePaths(inputPath, outputDirectory, options.Resume);
        Directory.CreateDirectory(outputDirectory);
        string rawDirectory = Path.Combine(outputDirectory, "raw");
        // Not a dot-directory: Ghidra rejects any path element starting with '.',
        // which silently failed every native import when this was named ".work".
        string workDirectory = Path.Combine(outputDirectory, "work");
        string logsDirectory = Path.Combine(outputDirectory, "logs");
        Directory.CreateDirectory(rawDirectory);
        Directory.CreateDirectory(workDirectory);
        Directory.CreateDirectory(logsDirectory);

        PackageInventory inventory;
        string inventoryPath = Path.Combine(outputDirectory, "inventory.json");
        if (options.Resume && File.Exists(inventoryPath))
        {
            inventory = await ReportWriter.ReadInventoryAsync(outputDirectory, cancellationToken);
            string currentHash = Directory.Exists(inputPath)
                ? await Hashing.Sha256DirectoryAsync(inputPath, cancellationToken)
                : await Hashing.Sha256FileAsync(inputPath, cancellationToken);
            if (!string.Equals(currentHash, inventory.Input.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The input changed since inventory.json was created; resume was refused.");
            }
        }
        else
        {
            ContainerIngestor ingestor = new(options.ExtractionLimits);
            inventory = await ingestor.IngestAsync(inputPath, rawDirectory, cancellationToken);
            await ReportWriter.WriteInventoryAsync(outputDirectory, inventory, cancellationToken);
        }
        DetectionResult detection = await GameDetector.DetectAsync(inventory, cancellationToken);
        ToolRegistry tools = await ToolRegistry.CreateAsync(options.ToolManifestPath, cancellationToken);
        AnalysisReport? previousReport = options.Resume && File.Exists(Path.Combine(outputDirectory, "report.json"))
            ? await ReportWriter.ReadReportAsync(outputDirectory, cancellationToken)
            : null;
        AnalysisReport report = new()
        {
            StartedAt = startedAt,
            Profile = options.Profile,
            Inventory = inventory,
            Detection = detection,
            Tools = tools.ToAvailabilityReport(),
            Backends = previousReport is null ? [] : [.. previousReport.Backends],
            Warnings = [.. inventory.Warnings],
        };

        AnalysisContext context = new()
        {
            Options = options,
            Inventory = inventory,
            Detection = detection,
            Tools = tools,
            ProcessRunner = new ProcessRunner(),
            OutputDirectory = outputDirectory,
            WorkDirectory = workDirectory,
            LogsDirectory = logsDirectory,
            GhidraScriptDirectory = Path.Combine(AppContext.BaseDirectory, "ghidra_scripts"),
        };

        IAnalysisBackend[] backends =
        [
            new ApktoolBackend(),
            // Reads apktool's decoded manifest, so it follows it.
            new PackageFactsBackend(),
            new JadxBackend(),
            new JvmFallbackBackend(),
            new IlSpyBackend(),
            new Cpp2IlBackend(),
            new Il2CppDumperBackend(),
            // Consumes the output of the two backends above, so it must follow both.
            new Il2CppMetadataMapBackend(),
            new GhidraBackend(),
            // Joins the two IL2CPP recoveries, so it needs both to have run.
            new GhidraMergeBackend(),
            // Assembles every other stage into the deliverable, so it runs last.
            new ProjectEmitBackend(),
        ];

        try
        {
            foreach (IAnalysisBackend backend in backends)
            {
                cancellationToken.ThrowIfCancellationRequested();
                BackendResult? previousSuccess = previousReport?.Backends.FirstOrDefault(result =>
                    result.Id == backend.Id
                    && (result.Status == BackendStatus.Success ||
                        (result.Id == "jadx" && result.Status == BackendStatus.Partial &&
                         result.Outputs.All(output => output.Count > 0)))
                    && result.Outputs.Count > 0
                    && (result.Id != "jvm-fallback" || result.Outputs.Any(output => output.Kind == "backend-format-v2"))
                    && result.Outputs.All(output => File.Exists(output.Path) || Directory.Exists(output.Path)));
                report.Backends.RemoveAll(result => result.Id == backend.Id);
                if (previousSuccess is not null)
                {
                    report.Backends.Add(previousSuccess);
                    continue;
                }

                if (!backend.IsApplicable(context))
                {
                    report.Backends.Add(new BackendResult
                    {
                        Id = backend.Id,
                        Status = BackendStatus.Skipped,
                        StartedAt = DateTimeOffset.UtcNow,
                        Duration = TimeSpan.Zero,
                    });
                    continue;
                }

                try
                {
                    report.Backends.Add(await backend.ExecuteAsync(context, cancellationToken));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    report.Backends.Add(new BackendResult
                    {
                        Id = backend.Id,
                        Status = BackendStatus.Failed,
                        StartedAt = DateTimeOffset.UtcNow,
                        Duration = TimeSpan.Zero,
                        Error = exception.ToString(),
                    });
                }

                report.Status = CalculateStatus(report.Backends);
                report.CompletedAt = DateTimeOffset.UtcNow;
                await ReportWriter.WriteReportAsync(outputDirectory, report, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            report.Status = AnalysisStatus.Partial;
            report.CompletedAt = DateTimeOffset.UtcNow;
            report.Warnings.Add("Analysis was cancelled. Completed backend outputs were preserved.");
            await ReportWriter.WriteReportAsync(outputDirectory, report, CancellationToken.None);
            throw;
        }

        report.Status = CalculateStatus(report.Backends);
        report.CompletedAt = DateTimeOffset.UtcNow;
        await ReportWriter.WriteReportAsync(outputDirectory, report, cancellationToken);
        return new AnalysisRunResult
        {
            Status = report.Status,
            OutputDirectory = outputDirectory,
            Report = report,
        };
    }

    private static void ValidatePaths(string inputPath, string outputDirectory, bool resume)
    {
        if (!File.Exists(inputPath) && !Directory.Exists(inputPath))
        {
            throw new FileNotFoundException($"Input does not exist: {inputPath}");
        }

        if (Directory.Exists(inputPath) && SafePaths.IsSubPathOf(outputDirectory, inputPath))
        {
            throw new ArgumentException("Output directory cannot be inside a directory input.");
        }

        if (!resume && Directory.Exists(outputDirectory) && Directory.EnumerateFileSystemEntries(outputDirectory).Any())
        {
            throw new IOException($"Output directory is not empty. Choose another directory or use --resume: {outputDirectory}");
        }
    }

    private static AnalysisStatus CalculateStatus(IEnumerable<BackendResult> backends)
    {
        BackendResult[] applicable = backends.Where(backend => backend.Status != BackendStatus.Skipped).ToArray();
        if (applicable.Length == 0)
        {
            return AnalysisStatus.Success;
        }

        bool hasProblem = applicable.Any(backend => backend.Status != BackendStatus.Success);
        bool hasSuccess = applicable.Any(backend => backend.Status is BackendStatus.Success or BackendStatus.Partial);
        return (hasSuccess, hasProblem) switch
        {
            (true, true) => AnalysisStatus.Partial,
            (true, false) => AnalysisStatus.Success,
            _ => AnalysisStatus.Partial,
        };
    }
}
