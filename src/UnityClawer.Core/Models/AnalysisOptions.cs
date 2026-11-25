namespace UnityClawer.Core.Models;

public sealed record AnalysisOptions
{
    public required string InputPath { get; init; }
    public required string OutputDirectory { get; init; }
    public AnalysisProfile Profile { get; init; } = AnalysisProfile.Max;
    public bool Resume { get; init; }
    public string? ToolManifestPath { get; init; }
    public TimeSpan ToolTimeout { get; init; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Runs Ghidra over the bundled native libraries — the ad, analytics and crash-reporting
    /// SDKs. Off for callers that only want the managed code: it costs hours and contributes
    /// nothing to the C# output, because those libraries are plugins rather than game logic.
    /// </summary>
    /// <remarks>
    /// This does not cover <c>libil2cpp</c>, which is where an IL2CPP build keeps the game's
    /// own code and is always analysed. It is the one native library the C# output depends
    /// on: its decompilation, typed from the IL2CPP metadata, is what supplies the field and
    /// call detail that Cpp2IL cannot recover from machine code on its own.
    /// </remarks>
    public bool IncludeNativeAnalysis { get; init; } = true;

    /// <summary>
    /// Budget for the Ghidra pass over <c>libil2cpp</c>, which is a different scale of work
    /// from every other tool the pipeline runs: the library is a hundred megabytes holding
    /// every managed method in the game, against the megabytes of a typical SDK.
    /// </summary>
    public TimeSpan Il2CppNativeTimeout { get; init; } = TimeSpan.FromHours(8);

    /// <summary>
    /// Maximum heap for headless Ghidra, passed as <c>GHIDRA_HEADLESS_MAXMEM</c>.
    /// </summary>
    /// <remarks>
    /// Ghidra defaults to 2 GB, which a hundred-megabyte <c>libil2cpp</c> exhausts long
    /// before analysis finishes — and the IL2CPP type header parsed alongside it is larger
    /// still. The default here assumes the 16 GB that is now ordinary on a development
    /// machine and leaves the rest to the OS.
    /// </remarks>
    public string GhidraMaxHeap { get; init; } = DefaultGhidraHeap;

    /// <summary>
    /// The heap to ask headless Ghidra for when the caller does not say.
    /// </summary>
    /// <remarks>
    /// Named so the command line can fall back to it without restating the number, which is
    /// the sort of duplicate that drifts apart the first time one of the two is changed.
    /// </remarks>
    public const string DefaultGhidraHeap = "8G";

    /// <summary>
    /// Parallel decompilers for the libil2cpp export; null lets the script choose (half the
    /// cores, at most four). Each one is a process holding the whole type archive, so fewer
    /// workers trade time for memory.
    /// </summary>
    public int? GhidraDecompileWorkers { get; init; }

    /// <summary>
    /// Ghidra's <c>-max-cpu</c>: cores auto-analysis may use. Its analyzers start one decompiler
    /// process per core, which on libil2cpp measured 10 processes and 9.6 GB together; null
    /// leaves Ghidra's default of every core.
    /// </summary>
    public int? GhidraMaxCpu { get; init; }

    /// <summary>
    /// Runs the extra DEX passes: the alternate jadx decompilation modes and the
    /// DEX-to-JVM fallback. They exist to squeeze more out of Java code, so they earn
    /// their cost on an Android app and not on a Unity game, where the DEX holds the
    /// launcher and SDK glue while the gameplay lives in the managed assemblies.
    /// </summary>
    public bool ExhaustiveDexRecovery { get; init; } = true;

    /// <summary>
    /// R8/ProGuard <c>mapping.txt</c> from the same build, used to give jadx the original
    /// Java names. Only meaningful for a package whose build output you have.
    /// </summary>
    public string? MappingPath { get; init; }

    public ExtractionLimits ExtractionLimits { get; init; } = new();
}

public sealed record ExtractionLimits
{
    public int MaxEntries { get; init; } = 200_000;
    public long MaxEntryBytes { get; init; } = 4L * 1024 * 1024 * 1024;
    public long MaxTotalBytes { get; init; } = 32L * 1024 * 1024 * 1024;
    public double MaxCompressionRatio { get; init; } = 2_000;
}
