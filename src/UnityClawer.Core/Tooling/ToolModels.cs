namespace UnityClawer.Core.Tooling;

public sealed record ToolDefinition
{
    public required string Id { get; init; }
    public required string Command { get; init; }
    public List<string> PrefixArguments { get; init; } = [];
    public List<string> ProbeArguments { get; init; } = ["--version"];
    public string? Sha256 { get; init; }
    public List<ToolFileRequirement> RequiredFiles { get; init; } = [];
    public Dictionary<string, string> Environment { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ToolFileRequirement
{
    public required string Path { get; init; }
    public required string Sha256 { get; init; }
}

public sealed record ToolManifest
{
    public List<ToolDefinition> Tools { get; init; } = [];
}

public sealed record ResolvedTool
{
    public required ToolDefinition Definition { get; init; }
    public string? ResolvedPath { get; init; }
    public bool Available => ResolvedPath is not null;
}

public sealed record ProcessSpec
{
    public required string FileName { get; init; }
    public List<string> Arguments { get; init; } = [];
    public string? WorkingDirectory { get; init; }
    public required string LogPath { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(30);
    public Dictionary<string, string> Environment { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ProcessResult
{
    public required int? ExitCode { get; init; }
    public required bool TimedOut { get; init; }
    public required TimeSpan Duration { get; init; }
    public required string StandardOutput { get; init; }
    public required string StandardError { get; init; }
}
