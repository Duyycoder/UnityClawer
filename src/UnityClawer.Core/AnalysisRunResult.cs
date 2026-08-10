using UnityClawer.Core.Models;

namespace UnityClawer.Core;

public sealed record AnalysisRunResult
{
    public required AnalysisStatus Status { get; init; }
    public required string OutputDirectory { get; init; }
    public required AnalysisReport Report { get; init; }
}
