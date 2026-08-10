namespace UnityClawer.Core.Models;

public sealed record InputDescriptor
{
    public required string Path { get; init; }
    public required InputKind Kind { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
}

public sealed record ModuleRecord
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public required string ExtractedRoot { get; init; }
    public string? SourcePackagePath { get; init; }
    public required string SourceDescription { get; init; }
}

public sealed record ArtifactRecord
{
    public required string Id { get; init; }
    public required string ModuleId { get; init; }
    public required string RelativePath { get; init; }
    public required string ExtractedPath { get; init; }
    public required ArtifactKind Kind { get; init; }
    public required string Sha256 { get; init; }
    public long Size { get; init; }
    public string? Abi { get; init; }
}

public sealed record PackageInventory
{
    public required InputDescriptor Input { get; init; }
    public List<ModuleRecord> Modules { get; init; } = [];
    public List<ArtifactRecord> Artifacts { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
}

public sealed record DetectionResult
{
    public bool IsUnity { get; init; }
    public UnityBackendKind UnityBackend { get; init; }
    public int DexCount { get; init; }
    public int ManagedAssemblyCount { get; init; }
    public int Il2CppBinaryCount { get; init; }
    public int GlobalMetadataCount { get; init; }
    public int NativeLibraryCount { get; init; }
    public IReadOnlyList<string> Abis { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
