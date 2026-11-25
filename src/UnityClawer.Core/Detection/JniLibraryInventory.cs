using UnityClawer.Core.Il2Cpp;
using UnityClawer.Core.Models;

namespace UnityClawer.Core.Detection;

public sealed record JniLibrary(string Path, string? Abi, long Size, int JavaExports, bool HasJniOnLoad, string? Problem);

/// <summary>
/// Which native libraries Java can call into, and how.
/// </summary>
/// <remarks>
/// A library is reachable from Java through statically named <c>Java_pkg_Class_method</c>
/// exports, or through <c>JNI_OnLoad</c>, which registers its methods at runtime and leaves no
/// names to count. Both are read from the dynamic symbol table, so a stripped library still
/// answers: those two kinds of symbol must stay exported for the loader to find them.
/// </remarks>
public static class JniLibraryInventory
{
    public static List<JniLibrary> Read(IEnumerable<ArtifactRecord> artifacts)
    {
        List<JniLibrary> libraries = [];
        foreach (ArtifactRecord artifact in artifacts.Where(artifact => artifact.Kind is ArtifactKind.NativeLibrary
                     or ArtifactKind.UnityEngineNative or ArtifactKind.Il2CppBinary))
        {
            try
            {
                using ElfImage image = ElfImage.Load(artifact.ExtractedPath);
                IEnumerable<string> names = image.DynamicSymbols.Values;
                libraries.Add(new JniLibrary(
                    artifact.RelativePath,
                    artifact.Abi,
                    artifact.Size,
                    names.Count(name => name.StartsWith("Java_", StringComparison.Ordinal)),
                    names.Contains("JNI_OnLoad", StringComparer.Ordinal),
                    null));
            }
            catch (Exception exception) when (exception is InvalidDataException or IOException or ArgumentException)
            {
                libraries.Add(new JniLibrary(artifact.RelativePath, artifact.Abi, artifact.Size, 0, false, exception.Message));
            }
        }

        return libraries;
    }
}
