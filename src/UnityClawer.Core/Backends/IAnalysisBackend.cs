using UnityClawer.Core.Models;
using UnityClawer.Core.Tooling;

namespace UnityClawer.Core.Backends;

public interface IAnalysisBackend
{
    string Id { get; }
    bool IsApplicable(AnalysisContext context);
    Task<BackendResult> ExecuteAsync(AnalysisContext context, CancellationToken cancellationToken);
}

public sealed record AnalysisContext
{
    public required AnalysisOptions Options { get; init; }
    public required PackageInventory Inventory { get; init; }
    public required DetectionResult Detection { get; init; }
    public required ToolRegistry Tools { get; init; }
    public required ProcessRunner ProcessRunner { get; init; }
    public required string OutputDirectory { get; init; }
    public required string WorkDirectory { get; init; }
    public required string LogsDirectory { get; init; }
    public required string GhidraScriptDirectory { get; init; }
}
