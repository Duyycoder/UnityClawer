using System.Diagnostics;
using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

public sealed class Cpp2IlBackend : IAnalysisBackend
{
    public string Id => "cpp2il";

    public bool IsApplicable(AnalysisContext context) => Il2CppPairing.Build(context.Inventory).Count > 0;

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        ResolvedTool tool = context.Tools.Get("cpp2il");
        if (!tool.Available)
        {
            return BackendUtilities.MissingTool(Id, tool, startedAt, stopwatch);
        }

        ResolvedTool ilSpy = context.Tools.Get("ilspycmd");
        List<OutputArtifact> outputs = [];
        List<string> warnings = [];
        int successes = 0;
        int failures = 0;
        bool anyTimeout = false;
        int? lastExitCode = null;

        IReadOnlyList<Il2CppPair> pairs = Il2CppPairing.Build(context.Inventory);
        string? sourceApk = context.Inventory.Modules
            .Select(module => module.SourcePackagePath)
            .FirstOrDefault(path => path?.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) == true);
        if (sourceApk is not null)
        {
            pairs = [Il2CppPairing.PreferredPair(pairs)!];
        }

        foreach (Il2CppPair pair in pairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string pairId = Il2CppPairing.OutputId(pair.Binary);
            string outputDirectory = Path.Combine(context.OutputDirectory, "unity_il2cpp", "cpp2il", pairId);
            Directory.CreateDirectory(outputDirectory);
            string outputFormat = context.Options.Profile == AnalysisProfile.Fast ? "dummydll" : "dll_il_recovery";
            string logName = $"cpp2il-{pairId}.log";
            List<string> arguments;
            if (sourceApk is not null)
            {
                arguments = [$"--game-path={sourceApk}"];
            }
            else
            {
                string? unityVersion = TryFindUnityVersion(context.Inventory);
                if (unityVersion is null)
                {
                    failures++;
                    warnings.Add($"Cpp2IL requires a Unity version for raw binary mode ({pairId}); no version string was detected.");
                    continue;
                }

                arguments =
                [
                    $"--force-binary-path={pair.Binary.ExtractedPath}",
                    $"--force-metadata-path={pair.Metadata.ExtractedPath}",
                    $"--force-unity-version={unityVersion}",
                ];
            }
            arguments.Add($"--output-as={outputFormat}");
            arguments.Add($"--output-to={outputDirectory}");
            ProcessResult process = await BackendUtilities.RunToolAsync(
                context,
                tool,
                arguments,
                context.WorkDirectory,
                logName,
                cancellationToken);

            lastExitCode = process.ExitCode;
            anyTimeout |= process.TimedOut;
            string[] generatedDlls = Directory.Exists(outputDirectory)
                ? Directory.GetFiles(outputDirectory, "*.dll", SearchOption.AllDirectories)
                : [];
            outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = $"cpp2il-{outputFormat}", Count = generatedDlls.LongLength });

            if (!process.TimedOut && process.ExitCode == 0)
            {
                successes++;
            }
            else
            {
                failures++;
                warnings.Add($"Cpp2IL was not clean for {pairId}; inspect {logName}.");
            }

            if (outputFormat == "dll_il_recovery" && generatedDlls.Length > 0)
            {
                if (ilSpy.Available)
                {
                    await DecompileRecoveredDllsAsync(context, ilSpy, pairId, generatedDlls, outputs, warnings, cancellationToken);
                }
                else
                {
                    warnings.Add("Cpp2IL produced DLL files, but ilspycmd is unavailable; recovered C# was not emitted.");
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

    private static string? TryFindUnityVersion(PackageInventory inventory)
    {
        foreach (ArtifactRecord artifact in inventory.Artifacts.Where(artifact => artifact.Kind == ArtifactKind.UnityData))
        {
            using FileStream stream = File.OpenRead(artifact.ExtractedPath);
            int length = (int)Math.Min(stream.Length, 1024 * 1024);
            byte[] buffer = new byte[length];
            int read = stream.Read(buffer, 0, buffer.Length);
            string text = System.Text.Encoding.ASCII.GetString(buffer, 0, read);
            System.Text.RegularExpressions.Match match = System.Text.RegularExpressions.Regex.Match(
                text,
                @"(?:20\d{2}|6000)\.\d+\.\d+[abfp]\d+",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant);
            if (match.Success)
            {
                return match.Value;
            }
        }

        return null;
    }

    private static async Task DecompileRecoveredDllsAsync(
        AnalysisContext context,
        ResolvedTool ilSpy,
        string pairId,
        IEnumerable<string> dlls,
        List<OutputArtifact> outputs,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        foreach (string dll in dlls)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string assemblyName = SafePaths.SanitizeSegment(Path.GetFileNameWithoutExtension(dll));
            string outputDirectory = Path.Combine(context.OutputDirectory, "unity_il2cpp", "recovered_csharp", pairId, assemblyName);
            Directory.CreateDirectory(outputDirectory);
            string logName = $"ilspy-cpp2il-{pairId}-{assemblyName}.log";
            ProcessResult process = await BackendUtilities.DecompileAssemblyAsync(
                context,
                ilSpy,
                dll,
                outputDirectory,
                logName,
                cancellationToken);
            long count = Directory.EnumerateFiles(outputDirectory, "*.cs", SearchOption.AllDirectories).LongCount();
            outputs.Add(new OutputArtifact { Path = outputDirectory, Kind = "csharp-il2cpp-recovered", Count = count });
            if (process.TimedOut || process.ExitCode != 0)
            {
                warnings.Add($"ILSpy could not cleanly decompile recovered DLL {Path.GetFileName(dll)}; inspect {logName}.");
            }
        }
    }
}
