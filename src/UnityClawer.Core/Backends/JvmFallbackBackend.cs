using System.Diagnostics;
using System.IO.Compression;
using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

public sealed class JvmFallbackBackend : IAnalysisBackend
{
    public string Id => "jvm-fallback";

    public bool IsApplicable(AnalysisContext context) =>
        context.Options.ExhaustiveDexRecovery
        && context.Options.Profile == AnalysisProfile.Max
        && context.Detection.DexCount > 0;

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        ResolvedTool dex2Jar = context.Tools.Get("dex2jar");
        ResolvedTool vineflower = context.Tools.Get("vineflower");
        ResolvedTool cfr = context.Tools.Get("cfr");
        if (!dex2Jar.Available)
        {
            return BackendUtilities.MissingTool(Id, dex2Jar, startedAt, stopwatch);
        }

        if (!vineflower.Available && !cfr.Available)
        {
            stopwatch.Stop();
            return new BackendResult
            {
                Id = Id,
                Status = BackendStatus.MissingDependency,
                StartedAt = startedAt,
                Duration = stopwatch.Elapsed,
                ToolPath = dex2Jar.ResolvedPath,
                Error = "dex2jar is available, but neither Vineflower nor CFR is available.",
            };
        }

        List<OutputArtifact> outputs = [];
        List<string> warnings = [];
        int successes = 0;
        int failures = 0;
        bool anyTimeout = false;
        int? lastExitCode = null;

        foreach (IGrouping<string, ArtifactRecord> moduleDexFiles in context.Inventory.Artifacts
                     .Where(artifact => artifact.Kind == ArtifactKind.Dex)
                     .GroupBy(artifact => artifact.ModuleId, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string jarDirectory = Path.Combine(context.WorkDirectory, "dex2jar");
            Directory.CreateDirectory(jarDirectory);
            ArtifactRecord[] dexFiles = moduleDexFiles.OrderBy(artifact => artifact.RelativePath).ToArray();
            string moduleHash = Hashing.ShortStableId(string.Join('|', dexFiles.Select(dex => dex.Sha256)));
            string artifactId = $"{SafePaths.SanitizeSegment(moduleDexFiles.Key)}-{moduleHash}";
            string dexBundlePath = Path.Combine(jarDirectory, $"{artifactId}-multidex.zip");
            await BuildDexBundleAsync(dexFiles, dexBundlePath, cancellationToken);
            string jarPath = Path.Combine(jarDirectory, $"{artifactId}.jar");
            string dex2JarLog = $"dex2jar-{artifactId}.log";
            ProcessResult convert = await BackendUtilities.RunToolAsync(
                context,
                dex2Jar,
                ["-f", "-o", jarPath, dexBundlePath],
                context.WorkDirectory,
                dex2JarLog,
                cancellationToken);
            lastExitCode = convert.ExitCode;
            anyTimeout |= convert.TimedOut;
            if (convert.TimedOut || convert.ExitCode != 0 || !File.Exists(jarPath))
            {
                failures++;
                warnings.Add($"dex2jar failed for module {moduleDexFiles.Key}; inspect {dex2JarLog}.");
                continue;
            }

            if (vineflower.Available)
            {
                bool ok = await RunDecompilerAsync(
                    context,
                    vineflower,
                    "vineflower",
                    artifactId,
                    [jarPath],
                    outputs,
                    warnings,
                    cancellationToken);
                successes += ok ? 1 : 0;
                failures += ok ? 0 : 1;
            }

            if (cfr.Available)
            {
                string outputDirectory = Path.Combine(context.OutputDirectory, "android", "variants", "cfr", artifactId);
                bool ok = await RunDecompilerAsync(
                    context,
                    cfr,
                    "cfr",
                    artifactId,
                    [jarPath, "--outputdir", outputDirectory],
                    outputs,
                    warnings,
                    cancellationToken,
                    outputDirectory);
                successes += ok ? 1 : 0;
                failures += ok ? 0 : 1;
            }
        }

        string formatMarker = Path.Combine(
            context.OutputDirectory,
            "android",
            "variants",
            ".jvm-fallback-expanded-v2");
        Directory.CreateDirectory(Path.GetDirectoryName(formatMarker)!);
        await File.WriteAllTextAsync(
            formatMarker,
            "Vineflower source archives are safely expanded into regular code files.",
            cancellationToken);
        outputs.Add(new OutputArtifact { Path = formatMarker, Kind = "backend-format-v2", Count = 1 });

        stopwatch.Stop();
        return new BackendResult
        {
            Id = Id,
            Status = BackendUtilities.AggregateStatus(successes, failures, anyTimeout),
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            ToolPath = dex2Jar.ResolvedPath,
            ExitCode = lastExitCode,
            Warnings = warnings,
            Outputs = outputs,
        };
    }

    private static async Task BuildDexBundleAsync(
        IReadOnlyList<ArtifactRecord> dexFiles,
        string bundlePath,
        CancellationToken cancellationToken)
    {
        await using FileStream output = new(bundlePath, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        using ZipArchive archive = new(output, ZipArchiveMode.Create, leaveOpen: true);
        HashSet<string> usedNames = new(StringComparer.OrdinalIgnoreCase);
        for (int index = 0; index < dexFiles.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArtifactRecord dex = dexFiles[index];
            string entryName = SafePaths.SanitizeSegment(Path.GetFileName(dex.RelativePath));
            if (!usedNames.Add(entryName))
            {
                entryName = $"module{index + 1}-{entryName}";
                usedNames.Add(entryName);
            }

            ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.NoCompression);
            await using Stream destination = entry.Open();
            await using FileStream input = File.OpenRead(dex.ExtractedPath);
            await input.CopyToAsync(destination, cancellationToken);
        }
    }

    private static async Task<bool> RunDecompilerAsync(
        AnalysisContext context,
        ResolvedTool tool,
        string toolId,
        string artifactId,
        IReadOnlyList<string> baseArguments,
        List<OutputArtifact> outputs,
        List<string> warnings,
        CancellationToken cancellationToken,
        string? explicitOutputDirectory = null)
    {
        string outputDirectory = explicitOutputDirectory
            ?? Path.Combine(context.OutputDirectory, "android", "variants", toolId, artifactId);
        Directory.CreateDirectory(outputDirectory);
        List<string> arguments = [.. baseArguments];
        if (toolId == "vineflower")
        {
            arguments.Add(outputDirectory);
        }

        string logName = $"{toolId}-{artifactId}.log";
        ProcessResult process = await BackendUtilities.RunToolAsync(
            context,
            tool,
            arguments,
            context.WorkDirectory,
            logName,
            cancellationToken);
        if (toolId == "vineflower" && !process.TimedOut && process.ExitCode == 0)
        {
            await ExpandVineflowerSourcesAsync(context, outputDirectory, cancellationToken);
        }

        long sourceCount = Directory.EnumerateFiles(outputDirectory, "*.*", SearchOption.AllDirectories)
            .LongCount(path => Path.GetExtension(path) is ".java" or ".kt");
        outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = $"jvm-{toolId}", Count = sourceCount });
        if (process.TimedOut || process.ExitCode != 0)
        {
            warnings.Add($"{toolId} was not clean for {artifactId}; inspect {logName}.");
            return false;
        }

        return true;
    }

    private static async Task ExpandVineflowerSourcesAsync(
        AnalysisContext context,
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        string sourceDirectory = Path.Combine(outputDirectory, "sources");
        Directory.CreateDirectory(sourceDirectory);
        int entryCount = 0;
        long totalBytes = 0;

        foreach (string jarPath in Directory.EnumerateFiles(outputDirectory, "*.jar", SearchOption.TopDirectoryOnly))
        {
            using ZipArchive archive = ZipFile.OpenRead(jarPath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string extension = Path.GetExtension(entry.FullName);
                if (extension is not ".java" and not ".kt")
                {
                    continue;
                }

                entryCount++;
                totalBytes += entry.Length;
                if (entryCount > context.Options.ExtractionLimits.MaxEntries ||
                    entry.Length > context.Options.ExtractionLimits.MaxEntryBytes ||
                    totalBytes > context.Options.ExtractionLimits.MaxTotalBytes)
                {
                    throw new InvalidDataException("Vineflower source archive exceeded configured extraction limits.");
                }

                string targetPath = SafePaths.ResolveArchiveEntry(sourceDirectory, entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(targetPath)!);
                await using Stream input = entry.Open();
                await using FileStream output = new(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, cancellationToken);
            }
        }
    }
}
