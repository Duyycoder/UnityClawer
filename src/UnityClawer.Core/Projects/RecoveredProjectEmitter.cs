using System.Text;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Projects;

public sealed record EmittedAssembly(string Name, CodeOwner Owner, int FileCount, int LineCount);

public sealed record ProjectEmitResult
{
    public required string ProjectDirectory { get; init; }
    public List<EmittedAssembly> Assemblies { get; } = [];
    public int FilesWritten { get; set; }
    public int DiagnosticsRemoved { get; set; }
    public int MarkersKept { get; set; }

    /// <summary>Types the decompiler could only describe by signature, with no body.</summary>
    public int SignatureOnlyTypes { get; set; }

    /// <summary>Types whose machine-code decompilation was filed beside their C#.</summary>
    public int DecompilationsWritten { get; set; }

    public int GameFileCount => Assemblies.Where(a => a.Owner == CodeOwner.Game).Sum(a => a.FileCount);
    public int LibraryFileCount => Assemblies.Where(a => a.Owner == CodeOwner.Library).Sum(a => a.FileCount);
}

/// <summary>
/// Turns the scattered per-backend output into one folder a developer can open.
/// </summary>
/// <remarks>
/// The analysis stages each write into their own tree because they must not overwrite
/// one another, but that layout answers "which tool produced this" rather than "what
/// does this app do". This stage picks the best available source per assembly, splits
/// the app's own code away from bundled SDKs, and writes project files so an IDE can
/// resolve types across the tree. The result is for reading and navigating; it is not
/// expected to compile, and the README says so rather than letting a reader discover
/// it through a wall of build errors.
/// </remarks>
public sealed class RecoveredProjectEmitter
{
    /// <summary>Where the per-type decompiler puts types whose bodies it could not recover.</summary>
    public const string SignatureOnlyFolder = "_failed";

    private readonly bool includeFramework;

    public RecoveredProjectEmitter(bool includeFramework = false) => this.includeFramework = includeFramework;

    /// <summary>
    /// A tree of recovered C#, and whether it is grouped by binary before the assembly level.
    /// </summary>
    /// <remarks>
    /// The IL2CPP stages recover every assembly once per ABI, so their trees carry an extra
    /// directory level that the Mono tree does not have. The level is declared rather than
    /// detected: guessing it from the contents misreads an ABI directory as an assembly.
    /// </remarks>
    public sealed record RecoveredSourceRoot(string Path, bool GroupedByBinary);

    /// <summary>
    /// Source trees in preference order. Mono C# comes from real IL and is always better
    /// than anything reconstructed from machine code; mapped IL2CPP output is better than
    /// the unmapped output it was produced from.
    /// </summary>
    public static IReadOnlyList<RecoveredSourceRoot> SourceRootsInPreferenceOrder(string outputDirectory) =>
    [
        new(Path.Combine(outputDirectory, "unity_mono", "csharp"), GroupedByBinary: false),
        // Mapped C# with the method bodies Ghidra could account for written in, which is the
        // most complete account of the code and so outranks the mapped tree it came from.
        new(Path.Combine(outputDirectory, "unity_il2cpp", "merged_csharp"), GroupedByBinary: true),
        new(Path.Combine(outputDirectory, "unity_il2cpp", "mapped_csharp"), GroupedByBinary: true),
        new(Path.Combine(outputDirectory, "unity_il2cpp", "recovered_csharp"), GroupedByBinary: true),
    ];

    public ProjectEmitResult Emit(string outputDirectory, string projectDirectory, CancellationToken cancellationToken)
    {
        ProjectEmitResult result = new() { ProjectDirectory = projectDirectory };
        Dictionary<string, string> assemblySources = CollectAssemblySources(outputDirectory);

        foreach ((string assembly, string sourceDirectory) in assemblySources.OrderBy(entry => entry.Key, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            CodeOwner assemblyOwner = CodeOwnership.ClassifyAssembly(assembly);
            if (assemblyOwner == CodeOwner.Framework && !includeFramework)
            {
                continue;
            }

            Dictionary<CodeOwner, int> written = CopyAssembly(assembly, assemblyOwner, sourceDirectory, projectDirectory, result, cancellationToken);
            foreach ((CodeOwner owner, int count) in written.Where(entry => entry.Value > 0))
            {
                result.Assemblies.Add(new EmittedAssembly(assembly, owner, count, 0));
            }
        }

        WriteSolution(projectDirectory, result);
        return result;
    }

    /// <summary>
    /// Brings a type's decompilation along with its C#, when the merge produced one.
    /// </summary>
    /// <remarks>
    /// Methods the merge could not settle carry a comment naming a <c>.decompiled.txt</c>
    /// beside them. Copying only the C# would leave every one of those comments pointing at
    /// a file that is not there, which is worse than not mentioning it: the reader goes
    /// looking and finds nothing. The file is copied verbatim — it is a record of the machine
    /// code, and cleaning it the way C# is cleaned would edit evidence.
    /// </remarks>
    private static void CopyDecompilationBeside(string sourceFile, string destinationFile, ProjectEmitResult result)
    {
        string companion = Path.ChangeExtension(sourceFile, ".decompiled.txt");
        if (!File.Exists(companion))
        {
            return;
        }

        File.Copy(companion, Path.ChangeExtension(destinationFile, ".decompiled.txt"), overwrite: true);
        result.DecompilationsWritten++;
    }

    /// <summary>Picks one source directory per assembly, taking the first tree that has it.</summary>
    private static Dictionary<string, string> CollectAssemblySources(string outputDirectory)
    {
        Dictionary<string, string> sources = new(StringComparer.OrdinalIgnoreCase);
        foreach (RecoveredSourceRoot root in SourceRootsInPreferenceOrder(outputDirectory))
        {
            if (!Directory.Exists(root.Path))
            {
                continue;
            }

            foreach (string candidate in EnumerateAssemblyDirectories(root))
            {
                string name = Path.GetFileName(candidate);
                if (!sources.ContainsKey(name))
                {
                    sources[name] = candidate;
                }
            }
        }

        return sources;
    }

    private static IEnumerable<string> EnumerateAssemblyDirectories(RecoveredSourceRoot root)
    {
        foreach (string first in Directory.GetDirectories(root.Path))
        {
            if (!root.GroupedByBinary)
            {
                yield return first;
                continue;
            }

            foreach (string second in Directory.GetDirectories(first))
            {
                yield return second;
            }
        }
    }

    private Dictionary<CodeOwner, int> CopyAssembly(
        string assembly,
        CodeOwner assemblyOwner,
        string sourceDirectory,
        string projectDirectory,
        ProjectEmitResult result,
        CancellationToken cancellationToken)
    {
        Dictionary<CodeOwner, int> counts = new()
        {
            [CodeOwner.Game] = 0,
            [CodeOwner.Library] = 0,
            [CodeOwner.Framework] = 0,
        };

        foreach (string file in Directory.EnumerateFiles(sourceDirectory, "*.cs", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(sourceDirectory, file);
            CodeOwner owner = OwnerForFile(assemblyOwner, relative);
            if (owner == CodeOwner.Framework && !includeFramework)
            {
                continue;
            }

            string destination = Path.Combine(projectDirectory, FolderFor(owner), SafePaths.SanitizeSegment(assembly), relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);

            CleanResult cleaned = RecoveredCodeCleaner.Clean(File.ReadAllText(file));
            File.WriteAllText(destination, cleaned.Text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            CopyDecompilationBeside(file, destination, result);

            counts[owner]++;
            result.FilesWritten++;
            result.DiagnosticsRemoved += cleaned.DiagnosticsRemoved;
            result.MarkersKept += cleaned.MarkersKept;
            if (relative.StartsWith(SignatureOnlyFolder, StringComparison.Ordinal))
            {
                result.SignatureOnlyTypes++;
            }
        }

        foreach ((CodeOwner owner, int count) in counts.Where(entry => entry.Value > 0))
        {
            WriteProjectFile(Path.Combine(projectDirectory, FolderFor(owner), SafePaths.SanitizeSegment(assembly)), assembly, count);
        }

        return counts;
    }

    /// <summary>
    /// Attributes a file by the namespace directory it sits in, so packages compiled into
    /// the app's own assembly are separated from the app's scripts.
    /// </summary>
    private static CodeOwner OwnerForFile(CodeOwner assemblyOwner, string relativePath)
    {
        if (assemblyOwner != CodeOwner.Game)
        {
            return assemblyOwner;
        }

        string? directory = Path.GetDirectoryName(relativePath);
        if (string.IsNullOrEmpty(directory))
        {
            // The per-type decompiler writes namespace-less types at the root.
            return CodeOwner.Game;
        }

        string namespaceName = directory.Replace(Path.DirectorySeparatorChar, '.').Replace('/', '.');
        return CodeOwnership.ClassifyNamespace(namespaceName);
    }

    private static string FolderFor(CodeOwner owner) => owner switch
    {
        CodeOwner.Game => "game",
        CodeOwner.Library => "libraries",
        _ => "framework",
    };

    private static void WriteProjectFile(string directory, string assembly, int fileCount)
    {
        string safe = SafePaths.SanitizeSegment(assembly);
        string path = Path.Combine(directory, $"{safe}.csproj");
        string content =
            $"""
            <!--
              Recovered source for {assembly} ({fileCount:N0} files).
              This project exists so an IDE can index and cross-reference the code.
              It is not expected to build: bodies recovered from IL2CPP machine code are
              approximations, and references to the engine and to stripped types are absent.
            -->
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <TargetFramework>netstandard2.1</TargetFramework>
                <AssemblyName>{safe}</AssemblyName>
                <RootNamespace></RootNamespace>
                <Nullable>disable</Nullable>
                <LangVersion>latest</LangVersion>
                <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
                <NoWarn>$(NoWarn);CS0108;CS0114;CS0169;CS0649;CS0414;CS1591;CS8632</NoWarn>
                <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
                <EnableDefaultCompileItems>true</EnableDefaultCompileItems>
              </PropertyGroup>
            </Project>

            """;

        File.WriteAllText(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private static void WriteSolution(string projectDirectory, ProjectEmitResult result)
    {
        StringBuilder builder = new();
        builder.AppendLine("<Solution>");
        foreach (CodeOwner owner in (CodeOwner[])[CodeOwner.Game, CodeOwner.Library, CodeOwner.Framework])
        {
            string folder = FolderFor(owner);
            string root = Path.Combine(projectDirectory, folder);
            if (!Directory.Exists(root))
            {
                continue;
            }

            builder.AppendLine($"  <Folder Name=\"/{folder}/\">");
            foreach (string project in Directory.EnumerateFiles(root, "*.csproj", SearchOption.AllDirectories)
                         .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string relative = Path.GetRelativePath(projectDirectory, project).Replace('\\', '/');
                builder.AppendLine($"    <Project Path=\"{relative}\" />");
            }

            builder.AppendLine("  </Folder>");
        }

        builder.AppendLine("</Solution>");
        Directory.CreateDirectory(projectDirectory);
        File.WriteAllText(
            Path.Combine(projectDirectory, "Recovered.slnx"),
            builder.ToString(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

        _ = result;
    }
}
