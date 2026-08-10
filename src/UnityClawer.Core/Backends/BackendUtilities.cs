using System.Diagnostics;
using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

internal static class BackendUtilities
{
    public static BackendResult MissingTool(string backendId, ResolvedTool tool, DateTimeOffset startedAt, Stopwatch stopwatch) =>
        new()
        {
            Id = backendId,
            Status = BackendStatus.MissingDependency,
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Error = $"Required tool is not available: {tool.Definition.Id} ({tool.Definition.Command})",
        };

    /// <param name="timeout">
    /// Overrides <see cref="AnalysisOptions.ToolTimeout"/> for a single run. Exists for the
    /// work that is known to be far heavier than a typical tool invocation, so raising its
    /// budget does not also let every other tool hang for that long.
    /// </param>
    /// <param name="environmentOverlay">
    /// Variables merged over the tool definition's own environment, for settings that depend
    /// on the input rather than on the installation.
    /// </param>
    public static async Task<ProcessResult> RunToolAsync(
        AnalysisContext context,
        ResolvedTool tool,
        IEnumerable<string> arguments,
        string workingDirectory,
        string logName,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string>? environmentOverlay = null)
    {
        if (tool.ResolvedPath is null)
        {
            throw new InvalidOperationException($"Tool is unavailable: {tool.Definition.Id}");
        }

        Dictionary<string, string> environment = new(tool.Definition.Environment, StringComparer.OrdinalIgnoreCase);
        foreach ((string key, string value) in environmentOverlay ?? new Dictionary<string, string>())
        {
            environment[key] = value;
        }

        List<string> allArguments = [.. tool.Definition.PrefixArguments, .. arguments];
        return await context.ProcessRunner.RunAsync(
            new ProcessSpec
            {
                FileName = tool.ResolvedPath,
                Arguments = allArguments,
                WorkingDirectory = workingDirectory,
                LogPath = Path.Combine(context.LogsDirectory, logName),
                Timeout = timeout ?? context.Options.ToolTimeout,
                Environment = environment,
            },
            cancellationToken);
    }

    /// <summary>
    /// Decompiles a single assembly to C#.
    /// </summary>
    /// <remarks>
    /// Prefers the bundled per-type worker. <c>ilspycmd -p</c> decompiles a whole
    /// assembly inside a parallel loop, so one method ILSpy cannot handle aborts
    /// the entire assembly — on Cpp2IL output that silently loses most types. The
    /// worker isolates each type instead. It falls back to <c>ilspycmd</c> when
    /// the worker is not present, so behaviour degrades rather than breaks.
    /// </remarks>
    public static async Task<ProcessResult> DecompileAssemblyAsync(
        AnalysisContext context,
        ResolvedTool ilSpy,
        string assemblyPath,
        string outputDirectory,
        string logName,
        CancellationToken cancellationToken)
    {
        string? worker = LocatePerTypeDecompiler();
        if (worker is not null)
        {
            List<string> arguments =
            [
                worker,
                assemblyPath,
                outputDirectory,
                "--refs", Path.GetDirectoryName(assemblyPath)!,
                "--manifest", Path.Combine(outputDirectory, "_decompile-manifest.json"),
            ];

            return await context.ProcessRunner.RunAsync(
                new ProcessSpec
                {
                    FileName = "dotnet",
                    Arguments = arguments,
                    WorkingDirectory = context.WorkDirectory,
                    LogPath = Path.Combine(context.LogsDirectory, logName),
                    Timeout = context.Options.ToolTimeout,
                },
                cancellationToken);
        }

        return await RunToolAsync(
            context,
            ilSpy,
            ["-p", "-o", outputDirectory, assemblyPath],
            context.WorkDirectory,
            logName,
            cancellationToken);
    }

    private static string? cachedWorkerPath;
    private static bool workerProbed;

    private static string? LocatePerTypeDecompiler()
    {
        if (workerProbed)
        {
            return cachedWorkerPath;
        }

        workerProbed = true;
        const string WorkerName = "UnityClawer.Decompiler.dll";

        // Copied next to the host when the host references the worker project.
        string sibling = Path.Combine(AppContext.BaseDirectory, WorkerName);
        if (File.Exists(sibling))
        {
            return cachedWorkerPath = sibling;
        }

        // Otherwise walk up to the solution root and use the worker's own output.
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "UnityClawer.slnx")))
            {
                foreach (string configuration in (string[])["Release", "Debug"])
                {
                    string candidate = Path.Combine(
                        directory.FullName, "src", "UnityClawer.Decompiler", "bin", configuration, "net10.0", WorkerName);
                    if (File.Exists(candidate))
                    {
                        return cachedWorkerPath = candidate;
                    }
                }

                break;
            }

            directory = directory.Parent;
        }

        return cachedWorkerPath = null;
    }

    public static string ArtifactOutputId(ArtifactRecord artifact) =>
        $"{SafePaths.SanitizeSegment(artifact.ModuleId)}-{SafePaths.SanitizeSegment(Path.GetFileNameWithoutExtension(artifact.RelativePath))}-{artifact.Sha256[..8]}";

    public static BackendStatus AggregateStatus(int successes, int failures, bool anyTimeout)
    {
        if (successes > 0 && failures == 0)
        {
            return BackendStatus.Success;
        }

        if (successes > 0)
        {
            return BackendStatus.Partial;
        }

        return anyTimeout ? BackendStatus.TimedOut : BackendStatus.Failed;
    }
}
