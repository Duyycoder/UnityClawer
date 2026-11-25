using System.Diagnostics;
using System.Text.Json;
using UnityClawer.Core.Detection;
using UnityClawer.Core.Models;

namespace UnityClawer.Core.Backends;

/// <summary>
/// Who signed the package, what it is, what it exposes, and which native code Java reaches.
/// </summary>
/// <remarks>
/// Every fact here is read locally from the package and apktool's decoding; nothing is
/// verified or looked up. It runs after apktool so the decoded manifest is available, and
/// degrades to signature and library facts when apktool did not run.
/// </remarks>
public sealed class PackageFactsBackend : IAnalysisBackend
{
    public const string FileName = "package-facts.json";

    public string Id => "package-facts";

    public bool IsApplicable(AnalysisContext context) => context.Inventory.Modules.Any(IsApk);

    public async Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken)
    {
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;
        Stopwatch stopwatch = Stopwatch.StartNew();
        List<string> warnings = [];
        List<object> modules = [];
        Dictionary<string, long> metrics = [];

        foreach (ModuleRecord module in context.Inventory.Modules.Where(IsApk))
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApkSignature signature = ApkSignatureFacts.Read(module.SourcePackagePath!);
            warnings.AddRange(signature.Problems.Select(problem => $"{module.Id}: {problem}"));
            if (!signature.V1 && !signature.V2 && !signature.V3)
            {
                warnings.Add($"{module.Id}: no APK signature found.");
            }

            ManifestSummary? manifest = ManifestFacts.Read(Path.Combine(context.OutputDirectory, "android", "apktool", module.Id));
            modules.Add(new { Module = module.Id, Signature = signature, Manifest = manifest });
            Add(metrics, "signingCertificates", signature.Certificates.Count);
            Add(metrics, "exportedComponents", manifest?.ExportedComponents.Count ?? 0);
            Add(metrics, "permissions", manifest?.Permissions.Count ?? 0);
        }

        List<JniLibrary> libraries = JniLibraryInventory.Read(context.Inventory.Artifacts);
        warnings.AddRange(libraries.Where(library => library.Problem is not null)
            .Select(library => $"{library.Path}: not readable as ELF ({library.Problem})"));
        metrics["nativeLibraries"] = libraries.Count;
        metrics["javaExports"] = libraries.Sum(library => library.JavaExports);
        metrics["librariesWithJniOnLoad"] = libraries.Count(library => library.HasJniOnLoad);

        string path = Path.Combine(context.OutputDirectory, FileName);
        await using (FileStream stream = File.Create(path))
        {
            await JsonSerializer.SerializeAsync(stream, new { Modules = modules, NativeLibraries = libraries },
                new JsonSerializerOptions { WriteIndented = true }, cancellationToken);
        }

        stopwatch.Stop();
        return new BackendResult
        {
            Id = Id,
            Status = BackendStatus.Success,
            StartedAt = startedAt,
            Duration = stopwatch.Elapsed,
            Warnings = warnings,
            Outputs = [new OutputArtifact { Path = path, Kind = "package-facts", Count = modules.Count }],
            Metrics = metrics,
        };
    }

    private static bool IsApk(ModuleRecord module) =>
        module.SourcePackagePath?.EndsWith(".apk", StringComparison.OrdinalIgnoreCase) == true;

    private static void Add(Dictionary<string, long> metrics, string key, long value) =>
        metrics[key] = metrics.GetValueOrDefault(key) + value;
}
