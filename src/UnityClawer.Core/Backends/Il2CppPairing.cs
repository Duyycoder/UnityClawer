using UnityClawer.Core.Models;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Backends;

internal sealed record Il2CppPair(ArtifactRecord Binary, ArtifactRecord Metadata);

internal static class Il2CppPairing
{
    /// <summary>
    /// Names the per-binary output directory shared by every IL2CPP backend.
    /// </summary>
    /// <remarks>
    /// Cpp2IL, Il2CppDumper and the Ghidra pass all have to agree on this, because Ghidra
    /// reads the <c>script.json</c> and <c>il2cpp.h</c> that Il2CppDumper wrote. It used to
    /// be spelled out at each call site, and Ghidra spelled it differently
    /// (<c>BackendUtilities.ArtifactOutputId</c>, which is keyed on module and file name);
    /// the lookup then missed, and the run silently continued without any metadata, so every
    /// recovered function came out as <c>FUN_0123abcd</c> with untyped arguments.
    /// </remarks>
    public static string OutputId(ArtifactRecord binary) =>
        $"{SafePaths.SanitizeSegment(binary.Abi ?? "unknown")}-{binary.Sha256[..8]}";

    /// <summary>
    /// Picks the binary worth analysing when several ABIs ship in one package.
    /// </summary>
    /// <remarks>
    /// The ABIs are builds of the same managed code, so analysing more than one repeats the
    /// work and produces the same C#. arm64-v8a is preferred because every current device
    /// ships it and its decompilation is the better of the two.
    /// </remarks>
    public static Il2CppPair? PreferredPair(IReadOnlyList<Il2CppPair> pairs) =>
        pairs.FirstOrDefault(pair => string.Equals(pair.Binary.Abi, "arm64-v8a", StringComparison.OrdinalIgnoreCase))
        ?? pairs.FirstOrDefault();

    public static IReadOnlyList<Il2CppPair> Build(PackageInventory inventory)
    {
        ArtifactRecord[] metadataFiles = inventory.Artifacts
            .Where(artifact => artifact.Kind == ArtifactKind.GlobalMetadata)
            .ToArray();
        if (metadataFiles.Length == 0)
        {
            return [];
        }

        List<Il2CppPair> result = [];
        foreach (ArtifactRecord binary in inventory.Artifacts.Where(artifact => artifact.Kind == ArtifactKind.Il2CppBinary))
        {
            ArtifactRecord metadata = metadataFiles.FirstOrDefault(candidate => candidate.ModuleId == binary.ModuleId)
                ?? metadataFiles[0];
            result.Add(new Il2CppPair(binary, metadata));
        }

        return result;
    }
}
