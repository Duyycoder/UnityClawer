namespace UnityClawer.Core.Models;

public enum AnalysisProfile
{
    Max,
    Balanced,
    Fast,
}

public enum InputKind
{
    Apk,
    Apks,
    Xapk,
    Apkm,
    Aab,
    Obb,
    Zip,
    Directory,
    Unknown,
}

public enum ArtifactKind
{
    Other,
    Dex,
    AndroidManifest,
    ManagedAssembly,
    ManagedSymbols,
    Il2CppBinary,
    GlobalMetadata,
    NativeLibrary,
    UnityEngineNative,
    UnityData,
}

public enum UnityBackendKind
{
    None,
    Mono,
    Il2Cpp,
    Mixed,
    Unknown,
}

public enum BackendStatus
{
    Success,
    Partial,
    Skipped,
    MissingDependency,
    Failed,
    TimedOut,
}

public enum AnalysisStatus
{
    Success,
    Partial,
    Failed,
}
