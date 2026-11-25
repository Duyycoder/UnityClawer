using UnityClawer.Core;
using UnityClawer.Core.Il2Cpp;
using UnityClawer.Core.Models;

namespace UnityClawer.Cli;

internal static class Program
{
    private const string Version = "0.1.0";

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintHelp();
            return 0;
        }

        if (args[0] is "-v" or "--version")
        {
            Console.WriteLine(Version);
            return 0;
        }

        if (string.Equals(args[0], "map-il2cpp", StringComparison.OrdinalIgnoreCase))
        {
            return RunMapIl2Cpp(args[1..]);
        }

        if (string.Equals(args[0], "ai-rewrite", StringComparison.OrdinalIgnoreCase))
        {
            return await AiRewriteCommand.RunAsync(args[1..]);
        }

        if (string.Equals(args[0], "rip", StringComparison.OrdinalIgnoreCase))
        {
            return await RunRipAsync(args[1..]);
        }

        if (!string.Equals(args[0], "analyze", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine($"Unknown command: {args[0]}");
            PrintHelp();
            return 64;
        }

        try
        {
            AnalysisOptions options = ParseAnalyzeOptions(args[1..]);
            using CancellationTokenSource cancellation = new();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };

            Console.WriteLine($"Input   : {Path.GetFullPath(options.InputPath)}");
            Console.WriteLine($"Output  : {Path.GetFullPath(options.OutputDirectory)}");
            Console.WriteLine($"Profile : {options.Profile}");
            Console.WriteLine("Starting clean-room analysis. Existing AssetRipper/AssetStudio projects are not used.");

            AnalysisRunResult result = await new AnalysisOrchestrator().AnalyzeAsync(options, cancellation.Token);
            Console.WriteLine($"Analysis status: {result.Status}");
            Console.WriteLine($"Report: {Path.Combine(result.OutputDirectory, "report.html")}");
            foreach (BackendResult backend in result.Report.Backends.Where(backend => backend.Status != BackendStatus.Skipped))
            {
                Console.WriteLine($"  {backend.Id,-18} {backend.Status}");
            }

            return result.Status switch
            {
                AnalysisStatus.Success => 0,
                AnalysisStatus.Partial => 2,
                _ => 1,
            };
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Analysis cancelled. Partial outputs were preserved.");
            return 130;
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 64;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    /// <summary>
    /// Runs the whole pipeline with one argument and reports where the code ended up.
    /// </summary>
    /// <remarks>
    /// <c>analyze</c> exposes every knob and prints backend status, which is the right
    /// surface when tuning the pipeline. This command is for the other case: drop a
    /// package in, get a folder of code out. It picks the output location, continues an
    /// interrupted run instead of refusing to start, and ends on the folder to open
    /// rather than on a backend table.
    /// </remarks>
    private static async Task<int> RunRipAsync(string[] args)
    {
        string? input = null;
        string? output = null;
        string? toolManifest = null;
        bool deep = false;
        string? mapping = null;

        try
        {
            for (int index = 0; index < args.Length; index++)
            {
                string argument = args[index];
                switch (argument)
                {
                    case "-o":
                    case "--output":
                        output = RequireValue(args, ref index, argument);
                        break;
                    case "--tools":
                        toolManifest = RequireValue(args, ref index, argument);
                        break;
                    case "--mapping":
                        mapping = RequireExistingFile(RequireValue(args, ref index, argument), argument);
                        break;
                    case "--deep":
                        deep = true;
                        break;
                    case "-h":
                    case "--help":
                        PrintHelp();
                        return 0;
                    default:
                        if (argument.StartsWith('-'))
                        {
                            throw new ArgumentException($"Unknown option: {argument}");
                        }

                        input = input is null ? argument : throw new ArgumentException("rip takes a single input.");
                        break;
                }
            }

            if (input is null)
            {
                throw new ArgumentException("rip requires an input APK/AAB/APKS/XAPK/OBB/folder.");
            }
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 64;
        }

        string inputPath = Path.GetFullPath(input);
        output ??= DefaultOutputFor(inputPath);
        string outputPath = Path.GetFullPath(output);

        // Re-running over an existing directory is the normal case for a pipeline this
        // slow, so continue rather than making the caller pass a flag to be allowed to.
        bool resume = File.Exists(Path.Combine(outputPath, "inventory.json"));

        AnalysisOptions options = new()
        {
            InputPath = inputPath,
            OutputDirectory = outputPath,
            Profile = AnalysisProfile.Max,
            Resume = resume,
            ToolManifestPath = toolManifest,
            IncludeNativeAnalysis = deep,
            ExhaustiveDexRecovery = deep,
            MappingPath = mapping,
        };

        try
        {
            using CancellationTokenSource cancellation = new();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };

            Console.WriteLine($"Input : {inputPath}");
            Console.WriteLine($"Output: {outputPath}");
            if (resume)
            {
                Console.WriteLine("Continuing the previous run in this directory.");
            }

            Console.WriteLine();
            AnalysisRunResult result = await new AnalysisOrchestrator().AnalyzeAsync(options, cancellation.Token);
            PrintRipSummary(result, outputPath);
            return result.Status == AnalysisStatus.Failed ? 1 : 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled. Everything produced so far was kept; run the same command to continue.");
            return 130;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static string DefaultOutputFor(string inputPath)
    {
        string name = Directory.Exists(inputPath)
            ? new DirectoryInfo(inputPath).Name
            : Path.GetFileNameWithoutExtension(inputPath);
        string parent = Path.GetDirectoryName(inputPath) ?? Directory.GetCurrentDirectory();
        return Path.Combine(parent, $"{name}-recovered");
    }

    private static void PrintRipSummary(AnalysisRunResult result, string outputPath)
    {
        BackendResult? project = result.Report.Backends.FirstOrDefault(backend => backend.Id == "project");
        long gameFiles = project?.Outputs.FirstOrDefault(output => output.Kind == "csharp-game")?.Count ?? 0;
        long libraryFiles = project?.Outputs.FirstOrDefault(output => output.Kind == "csharp-libraries")?.Count ?? 0;

        Console.WriteLine();
        if (gameFiles == 0 && libraryFiles == 0)
        {
            Console.WriteLine("No C# was recovered. See report.json for which stage stopped and why.");
        }
        else
        {
            Console.WriteLine($"Code is in: {Path.Combine(outputPath, "project")}");
            Console.WriteLine($"  game/       {gameFiles,7:N0} files   <- start here");
            Console.WriteLine($"  libraries/  {libraryFiles,7:N0} files");
            Console.WriteLine($"  README.md            what the output means");
        }

        BackendResult[] problems = result.Report.Backends
            .Where(backend => backend.Status is BackendStatus.Failed or BackendStatus.MissingDependency or BackendStatus.TimedOut)
            .ToArray();
        if (problems.Length > 0)
        {
            Console.WriteLine();
            Console.WriteLine("Incomplete stages (the rest still ran):");
            foreach (BackendResult backend in problems)
            {
                Console.WriteLine($"  {backend.Id,-22} {backend.Status}");
            }
        }
    }

    /// <summary>
    /// Runs the metadata mapping stage against an existing directory of recovered C#.
    /// </summary>
    /// <remarks>
    /// The same stage runs inside <c>analyze</c>. It is also exposed on its own because
    /// mapping is cheap next to a full analysis, so improving the join should not require
    /// re-running Cpp2IL and Il2CppDumper over an APK that has already been processed.
    /// </remarks>
    private static int RunMapIl2Cpp(string[] args)
    {
        string? binary = null;
        string? dumper = null;
        string? source = null;
        string? output = null;

        try
        {
            for (int index = 0; index < args.Length; index++)
            {
                string argument = args[index];
                switch (argument)
                {
                    case "--binary":
                        binary = RequireValue(args, ref index, argument);
                        break;
                    case "--dumper":
                        dumper = RequireValue(args, ref index, argument);
                        break;
                    case "--source":
                        source = RequireValue(args, ref index, argument);
                        break;
                    case "-o":
                    case "--output":
                        output = RequireValue(args, ref index, argument);
                        break;
                    case "-h":
                    case "--help":
                        PrintHelp();
                        return 0;
                    default:
                        throw new ArgumentException($"Unknown option: {argument}");
                }
            }

            if (binary is null || dumper is null || source is null || output is null)
            {
                throw new ArgumentException("map-il2cpp requires --binary, --dumper, --source and -o.");
            }
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 64;
        }

        try
        {
            using CancellationTokenSource cancellation = new();
            Console.CancelKeyPress += (_, eventArgs) =>
            {
                eventArgs.Cancel = true;
                cancellation.Cancel();
            };

            Console.WriteLine($"Binary  : {Path.GetFullPath(binary)}");
            Console.WriteLine($"Dumper  : {Path.GetFullPath(dumper)}");
            Console.WriteLine("Loading relocation table and metadata maps...");

            using Il2CppMappingSession session = Il2CppMappingSession.Open(binary, dumper);
            Console.WriteLine(
                $"Loaded {session.RelocationCount:N0} relocations, {session.SymbolCount:N0} symbols, {session.TypeCount:N0} types.");

            Il2CppMapStatistics statistics = session.Map(source, output, cancellation.Token);
            double resolved = statistics.MarkersTotal == 0
                ? 0
                : 100.0 * statistics.MarkersResolved / statistics.MarkersTotal;
            Console.WriteLine($"Files   : {statistics.FilesProcessed:N0} processed, {statistics.FilesChanged:N0} changed");
            Console.WriteLine($"Markers : {statistics.MarkersResolved:N0}/{statistics.MarkersTotal:N0} resolved ({resolved:F1}%)");
            Console.WriteLine($"Literals: {statistics.StringLiteralsInlined:N0} inlined into code");
            foreach (KeyValuePair<string, int> entry in statistics.ResolvedByKind.OrderByDescending(entry => entry.Value))
            {
                int missed = statistics.UnresolvedByKind.GetValueOrDefault(entry.Key);
                Console.WriteLine($"  {entry.Key,-12} resolved {entry.Value,8:N0}   unresolved {missed,8:N0}");
            }

            foreach (KeyValuePair<string, int> entry in statistics.UnresolvedByKind
                .Where(entry => !statistics.ResolvedByKind.ContainsKey(entry.Key))
                .OrderByDescending(entry => entry.Value))
            {
                Console.WriteLine($"  {entry.Key,-12} resolved {0,8:N0}   unresolved {entry.Value,8:N0}");
            }

            Console.WriteLine($"Output  : {Path.GetFullPath(output)}");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Mapping cancelled.");
            return 130;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static AnalysisOptions ParseAnalyzeOptions(string[] args)
    {
        if (args.Length == 0)
        {
            throw new ArgumentException("analyze requires an input APK/AAB/APKS/XAPK/OBB/folder.");
        }

        string input = args[0];
        string? output = null;
        string? toolManifest = null;
        AnalysisProfile profile = AnalysisProfile.Max;
        bool resume = false;

        // Off unless asked for, the same way "rip" treats it. These branches disassemble the
        // bundled SDKs and re-run the DEX decompilers, which together cost hours and change
        // nothing in the recovered C#; leaving them on by default meant the GUI, which calls
        // this command, spent most of its run on output nobody reads. The pass over
        // libil2cpp is not part of this and always runs, because that one is the game.
        bool deep = false;
        string? mapping = null;
        string? ghidraHeap = null;
        int? ghidraWorkers = null;
        int? ghidraMaxCpu = null;
        TimeSpan timeout = TimeSpan.FromMinutes(30);

        for (int index = 1; index < args.Length; index++)
        {
            string argument = args[index];
            switch (argument)
            {
                case "-o":
                case "--output":
                    output = RequireValue(args, ref index, argument);
                    break;
                case "--profile":
                    string profileValue = RequireValue(args, ref index, argument);
                    if (!Enum.TryParse(profileValue, ignoreCase: true, out profile))
                    {
                        throw new ArgumentException($"Invalid profile '{profileValue}'. Expected max, balanced, or fast.");
                    }
                    break;
                case "--tools":
                    toolManifest = RequireValue(args, ref index, argument);
                    break;
                case "--timeout-minutes":
                    string timeoutValue = RequireValue(args, ref index, argument);
                    if (!int.TryParse(timeoutValue, out int minutes) || minutes < 1)
                    {
                        throw new ArgumentException("--timeout-minutes must be a positive integer.");
                    }
                    timeout = TimeSpan.FromMinutes(minutes);
                    break;
                case "--resume":
                    resume = true;
                    break;
                case "--mapping":
                    mapping = RequireExistingFile(RequireValue(args, ref index, argument), argument);
                    break;
                case "--deep":
                    deep = true;
                    break;
                case "--ghidra-max-cpu":
                    string cpuValue = RequireValue(args, ref index, argument);
                    ghidraMaxCpu = int.TryParse(cpuValue, out int parsedCpu) && parsedCpu > 0
                        ? parsedCpu
                        : throw new ArgumentException("--ghidra-max-cpu must be a positive integer.");
                    break;
                case "--ghidra-workers":
                    string workersValue = RequireValue(args, ref index, argument);
                    ghidraWorkers = int.TryParse(workersValue, out int parsedWorkers) && parsedWorkers > 0
                        ? parsedWorkers
                        : throw new ArgumentException("--ghidra-workers must be a positive integer.");
                    break;
                case "--ghidra-heap":
                    ghidraHeap = RequireValue(args, ref index, argument);
                    break;
                case "-h":
                case "--help":
                    PrintHelp();
                    throw new ArgumentException("Help requested.");
                default:
                    throw new ArgumentException($"Unknown option: {argument}");
            }
        }

        if (string.IsNullOrWhiteSpace(output))
        {
            throw new ArgumentException("Missing required option: -o <output-directory>.");
        }

        return new AnalysisOptions
        {
            InputPath = input,
            OutputDirectory = output,
            Profile = profile,
            Resume = resume,
            ToolManifestPath = toolManifest,
            ToolTimeout = timeout,
            IncludeNativeAnalysis = deep,
            ExhaustiveDexRecovery = deep,
            MappingPath = mapping,
            GhidraDecompileWorkers = ghidraWorkers,
            GhidraMaxCpu = ghidraMaxCpu,
            GhidraMaxHeap = string.IsNullOrWhiteSpace(ghidraHeap)
                ? AnalysisOptions.DefaultGhidraHeap
                : ghidraHeap,
        };
    }

    private static string RequireExistingFile(string path, string option) =>
        File.Exists(path) ? Path.GetFullPath(path) : throw new ArgumentException($"{option}: file not found: {path}");

    internal static string RequireValue(string[] args, ref int index, string option)
    {
        if (++index >= args.Length)
        {
            throw new ArgumentException($"Option {option} requires a value.");
        }

        return args[index];
    }

    internal static void PrintHelp()
    {
        Console.WriteLine(
            """
            UnityClawer 0.1.0 — clean-room Unity APK code recovery orchestrator

            Usage:
              unityclawer rip <input> [-o <output>]
              unityclawer analyze <input> -o <output> [options]
              unityclawer map-il2cpp --binary <libil2cpp.so> --dumper <dir> --source <dir> -o <dir>
              unityclawer ai-rewrite <output>/project/game [-o <dir>] [options]

            Inputs:
              .apk, .aab, .apks, .xapk, .apkm, .obb, .zip, or an extracted folder

            rip — one command, readable code out:
              Runs every stage, then writes <output>/project with the app's own C# in
              game/, bundled SDKs in libraries/, and a README explaining the result.
              Output defaults to <input>-recovered next to the input, and re-running the
              same command continues an interrupted run.
                -o, --output <dir>       Where to write (default: <input>-recovered)
                --mapping <mapping.txt>  R8/ProGuard mapping from the same build; jadx
                                         then shows the original Java names
                --deep                   Also run the branches that do not feed the C#
                                         output: Ghidra over the bundled SDK libraries,
                                         the extra jadx modes and the DEX-to-JVM
                                         fallback. Costs hours; off by default.
                                         Ghidra always runs over libil2cpp, with or
                                         without this flag, because that is where an
                                         IL2CPP build keeps the game's own code.

            analyze options:
              -o, --output <dir>          Required output directory
              --profile <mode>           max (default), balanced, or fast
              --tools <json>             Tool command/checksum manifest
              --timeout-minutes <n>      Per-process timeout (default: 30)
              --mapping <mapping.txt>    Same as for rip
              --deep                     Same as for rip: also disassemble the bundled
                                         SDK libraries and re-run the DEX decompilers.
                                         Costs hours; off by default. libil2cpp is
                                         always analysed either way.
              --ghidra-max-cpu <n>       Cores Ghidra's auto-analysis may use (default: all).
                                         Each runs a decompiler process of up to several GB.
              --ghidra-workers <n>       Parallel decompilers for libil2cpp (default: half
                                         the cores, at most 4). Fewer uses less memory.
              --ghidra-heap <size>       Heap for headless Ghidra, e.g. 4G (default: 8G).
                                         Lower it when the machine is busy; libil2cpp
                                         needs several GB and Ghidra fails without them.
              --resume                   Continue into an existing output directory
              -h, --help                 Show help

            map-il2cpp options:
              --binary <path>            libil2cpp.so the recovered C# came from
              --dumper <dir>             Il2CppDumper output (script.json, dump.cs)
              --source <dir>             Recovered C# to map
              -o, --output <dir>         Destination for the mapped C#

            ai-rewrite — reconstruct flagged method bodies with Claude:
              Sends each game file whose methods are still machine-code bodies, plus its
              .decompiled.txt, to the Claude API and writes a copy with rewritten bodies.
              The source folder is not modified. Needs ANTHROPIC_API_KEY (or ant auth).
              Code is uploaded to Anthropic: use only on packages you may analyze.
                -o, --output <dir>       Destination (default: <source>-ai next to it)
                --model <id>             Claude model (default: claude-opus-5-5)
                --max-files <n>          Stop after n files, to try it out cheaply
                --concurrency <n>        Parallel requests (default: 4)

            Exit codes:
              0 success, 2 partial success, 1 failure, 64 usage error, 130 cancelled
            """);
    }
}
