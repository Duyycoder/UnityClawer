using UnityClawer.Core.Models;

namespace UnityClawer.Core.Detection;

public static class GameDetector
{
    private static readonly byte[] MetadataMagic = [0xAF, 0x1B, 0xB1, 0xFA];

    public static async Task<DetectionResult> DetectAsync(
        PackageInventory inventory,
        CancellationToken cancellationToken = default)
    {
        int dexCount = inventory.Artifacts.Count(artifact => artifact.Kind == ArtifactKind.Dex);
        int managedCount = inventory.Artifacts.Count(artifact => artifact.Kind == ArtifactKind.ManagedAssembly);
        int il2CppCount = inventory.Artifacts.Count(artifact => artifact.Kind == ArtifactKind.Il2CppBinary);
        int metadataCount = inventory.Artifacts.Count(artifact => artifact.Kind == ArtifactKind.GlobalMetadata);
        int nativeCount = inventory.Artifacts.Count(artifact =>
            artifact.Kind is ArtifactKind.NativeLibrary or ArtifactKind.Il2CppBinary or ArtifactKind.UnityEngineNative);
        bool hasUnityData = inventory.Artifacts.Any(artifact => artifact.Kind == ArtifactKind.UnityData);
        bool hasMono = managedCount > 0;
        bool hasIl2Cpp = il2CppCount > 0 || metadataCount > 0;
        List<string> warnings = [];

        UnityBackendKind backend = (hasMono, hasIl2Cpp) switch
        {
            (true, true) => UnityBackendKind.Mixed,
            (true, false) => UnityBackendKind.Mono,
            (false, true) when il2CppCount > 0 && metadataCount > 0 => UnityBackendKind.Il2Cpp,
            (false, true) => UnityBackendKind.Unknown,
            _ => UnityBackendKind.None,
        };

        if (il2CppCount > 0 && metadataCount == 0)
        {
            warnings.Add("libil2cpp.so was found, but global-metadata.dat was not found.");
        }

        if (metadataCount > 0 && il2CppCount == 0)
        {
            warnings.Add("global-metadata.dat was found, but libil2cpp.so was not found.");
        }

        foreach (ArtifactRecord metadata in inventory.Artifacts.Where(artifact => artifact.Kind == ArtifactKind.GlobalMetadata))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!await HasExpectedMetadataMagicAsync(metadata.ExtractedPath, cancellationToken))
            {
                warnings.Add($"Metadata header is non-standard or protected: {metadata.ModuleId}/{metadata.RelativePath}");
            }
        }

        string[] abis = inventory.Artifacts
            .Where(artifact => artifact.Abi is not null)
            .Select(artifact => artifact.Abi!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return new DetectionResult
        {
            IsUnity = hasUnityData || hasMono || hasIl2Cpp,
            UnityBackend = backend,
            DexCount = dexCount,
            ManagedAssemblyCount = managedCount,
            Il2CppBinaryCount = il2CppCount,
            GlobalMetadataCount = metadataCount,
            NativeLibraryCount = nativeCount,
            Abis = abis,
            Warnings = warnings,
        };
    }

    private static async Task<bool> HasExpectedMetadataMagicAsync(string path, CancellationToken cancellationToken)
    {
        byte[] header = new byte[MetadataMagic.Length];
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, FileOptions.Asynchronous);
        int read = await stream.ReadAsync(header, cancellationToken);
        return read == MetadataMagic.Length && header.AsSpan().SequenceEqual(MetadataMagic);
    }
}
