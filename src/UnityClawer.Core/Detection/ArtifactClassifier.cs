using UnityClawer.Core.Models;

namespace UnityClawer.Core.Detection;

public static class ArtifactClassifier
{
    public static ArtifactKind Classify(string relativePath)
    {
        string normalized = Normalize(relativePath);
        string fileName = normalized.Split('/').LastOrDefault() ?? normalized;

        if (fileName.EndsWith(".dex", StringComparison.Ordinal))
        {
            return ArtifactKind.Dex;
        }

        if (fileName == "androidmanifest.xml")
        {
            return ArtifactKind.AndroidManifest;
        }

        if (fileName == "global-metadata.dat")
        {
            return ArtifactKind.GlobalMetadata;
        }

        if (fileName == "libil2cpp.so")
        {
            return ArtifactKind.Il2CppBinary;
        }

        if (fileName == "libunity.so")
        {
            return ArtifactKind.UnityEngineNative;
        }

        if (fileName.EndsWith(".so", StringComparison.Ordinal))
        {
            return ArtifactKind.NativeLibrary;
        }

        if (fileName.EndsWith(".dll", StringComparison.Ordinal))
        {
            return ArtifactKind.ManagedAssembly;
        }

        if (fileName.EndsWith(".pdb", StringComparison.Ordinal)
            || fileName.EndsWith(".mdb", StringComparison.Ordinal))
        {
            return ArtifactKind.ManagedSymbols;
        }

        if (fileName is "globalgamemanagers" or "globalgamemanagers.assets" or "maindata"
            || fileName.StartsWith("data.unity3d", StringComparison.Ordinal)
            || normalized.Contains("assets/bin/data/", StringComparison.Ordinal))
        {
            return ArtifactKind.UnityData;
        }

        return ArtifactKind.Other;
    }

    public static string? GetAbi(string relativePath)
    {
        string[] segments = Normalize(relativePath).Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (int index = 0; index < segments.Length - 1; index++)
        {
            if (segments[index] == "lib")
            {
                return segments[index + 1];
            }
        }

        return null;
    }

    private static string Normalize(string value) => value.Replace('\\', '/').ToLowerInvariant();
}
