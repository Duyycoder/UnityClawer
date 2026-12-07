using System.Text.Json;
using UnityClawer.Core.Models;
using UnityClawer.Core.Utilities;

namespace UnityClawer.Core.Tooling;

public sealed class ToolRegistry
{
    private readonly Dictionary<string, ResolvedTool> _tools;

    private ToolRegistry(IEnumerable<ResolvedTool> tools)
    {
        _tools = tools.ToDictionary(tool => tool.Definition.Id, StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyCollection<ResolvedTool> Tools => _tools.Values;

    public ResolvedTool Get(string id) => _tools.TryGetValue(id, out ResolvedTool? tool)
        ? tool
        : new ResolvedTool
        {
            Definition = new ToolDefinition { Id = id, Command = id },
        };

    /// <summary>File name searched for when no manifest was given explicitly.</summary>
    public const string DefaultManifestName = "tools.local.json";

    /// <summary>
    /// Looks for a local tool manifest beside the binary and up from the working directory.
    /// </summary>
    /// <remarks>
    /// Without this, a checkout whose decompilers live in <c>tools/</c> rather than on PATH
    /// silently reports every backend as a missing dependency unless the caller remembers
    /// to pass <c>--tools</c>. The manifest is configuration that belongs to the checkout,
    /// so finding it is the tool's job rather than the caller's.
    /// </remarks>
    private static string? FindDefaultManifest()
    {
        List<string> roots = [AppContext.BaseDirectory, Directory.GetCurrentDirectory()];
        foreach (string root in roots)
        {
            DirectoryInfo? directory = new(root);
            while (directory is not null)
            {
                string candidate = Path.Combine(directory.FullName, DefaultManifestName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }

                directory = directory.Parent;
            }
        }

        return null;
    }

    public static async Task<ToolRegistry> CreateAsync(string? manifestPath, CancellationToken cancellationToken)
    {
        Dictionary<string, ToolDefinition> definitions = DefaultDefinitions()
            .ToDictionary(tool => tool.Id, StringComparer.OrdinalIgnoreCase);

        manifestPath = string.IsNullOrWhiteSpace(manifestPath) ? FindDefaultManifest() : manifestPath;
        if (!string.IsNullOrWhiteSpace(manifestPath))
        {
            await using FileStream stream = File.OpenRead(Path.GetFullPath(manifestPath));
            ToolManifest? manifest = await JsonSerializer.DeserializeAsync<ToolManifest>(
                stream,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true },
                cancellationToken);
            foreach (ToolDefinition definition in manifest?.Tools ?? [])
            {
                definitions[definition.Id] = definition;
            }
        }

        List<ResolvedTool> resolved = [];
        foreach (ToolDefinition definition in definitions.Values.OrderBy(tool => tool.Id, StringComparer.OrdinalIgnoreCase))
        {
            string? path = ExecutableLocator.Find(definition.Command);
            if (path is not null && definition.Sha256 is not null)
            {
                string actualHash = await Hashing.Sha256FileAsync(path, cancellationToken);
                if (!string.Equals(actualHash, definition.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    path = null;
                }
            }

            if (path is not null)
            {
                foreach (ToolFileRequirement requirement in definition.RequiredFiles)
                {
                    string requiredPath = Path.GetFullPath(requirement.Path);
                    if (!File.Exists(requiredPath))
                    {
                        path = null;
                        break;
                    }

                    string actualHash = await Hashing.Sha256FileAsync(requiredPath, cancellationToken);
                    if (!string.Equals(actualHash, requirement.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        path = null;
                        break;
                    }
                }
            }

            resolved.Add(new ResolvedTool { Definition = definition, ResolvedPath = path });
        }

        return new ToolRegistry(resolved);
    }

    public List<ToolAvailability> ToAvailabilityReport() => Tools
        .Select(tool => new ToolAvailability
        {
            Id = tool.Definition.Id,
            RequestedCommand = tool.Definition.Command,
            ResolvedPath = tool.ResolvedPath,
        })
        .ToList();

    private static IEnumerable<ToolDefinition> DefaultDefinitions()
    {
        yield return new ToolDefinition { Id = "jadx", Command = "jadx" };
        yield return new ToolDefinition { Id = "apktool", Command = "apktool" };
        yield return new ToolDefinition { Id = "dex2jar", Command = "d2j-dex2jar" };
        yield return new ToolDefinition { Id = "vineflower", Command = "vineflower" };
        yield return new ToolDefinition { Id = "cfr", Command = "cfr" };
        yield return new ToolDefinition { Id = "ilspycmd", Command = "ilspycmd" };
        yield return new ToolDefinition { Id = "cpp2il", Command = "Cpp2IL", ProbeArguments = ["--help"] };
        yield return new ToolDefinition { Id = "il2cppdumper", Command = "Il2CppDumper", ProbeArguments = ["--help"] };
        yield return new ToolDefinition { Id = "ghidra", Command = "analyzeHeadless", ProbeArguments = [] };
        yield return new ToolDefinition { Id = "kuna", Command = "kuna_ghidra", ProbeArguments = ["--version"] };
    }
}
