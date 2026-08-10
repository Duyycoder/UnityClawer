namespace UnityClawer.Core.Models;

public sealed record OutputArtifact
{
    public required string Path { get; init; }
    public string? Kind { get; init; }
    public long? Count { get; init; }
}

public sealed record BackendResult
{
    public required string Id { get; init; }
    public BackendStatus Status { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public TimeSpan Duration { get; init; }
    public string? ToolPath { get; init; }
    public int? ExitCode { get; init; }
    public string? Error { get; init; }
    public List<string> Warnings { get; init; } = [];
    public List<OutputArtifact> Outputs { get; init; } = [];
}

public sealed record ToolAvailability
{
    public required string Id { get; init; }
    public required string RequestedCommand { get; init; }
    public string? ResolvedPath { get; init; }
    public bool Available => ResolvedPath is not null;
}

public sealed record AnalysisReport
{
    public string SchemaVersion { get; init; } = "1.0";
    public DateTimeOffset StartedAt { get; init; }
    public DateTimeOffset CompletedAt { get; set; }
    public AnalysisStatus Status { get; set; }
    public required AnalysisProfile Profile { get; init; }
    public required PackageInventory Inventory { get; init; }
    public required DetectionResult Detection { get; init; }
    public List<ToolAvailability> Tools { get; init; } = [];
    public List<BackendResult> Backends { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}
