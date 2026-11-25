using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using UnityClawer.Core.Models;

namespace UnityClawer.Core.Reporting;

public static class ReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public static async Task WriteInventoryAsync(
        string outputDirectory,
        PackageInventory inventory,
        CancellationToken cancellationToken)
    {
        await WriteJsonAsync(Path.Combine(outputDirectory, "inventory.json"), inventory, cancellationToken);
    }

    public static async Task<PackageInventory> ReadInventoryAsync(
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(outputDirectory, "inventory.json");
        await using FileStream stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<PackageInventory>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Could not read inventory: {path}");
    }

    public static async Task WriteReportAsync(
        string outputDirectory,
        AnalysisReport report,
        CancellationToken cancellationToken)
    {
        await WriteJsonAsync(Path.Combine(outputDirectory, "report.json"), report, cancellationToken);
        await WriteJsonAsync(
            Path.Combine(outputDirectory, "manifest.json"),
            new
            {
                schemaVersion = report.SchemaVersion,
                input = report.Inventory.Input,
                profile = report.Profile,
                tools = report.Tools,
                outputs = report.Backends.SelectMany(backend => backend.Outputs.Select(output => new
                {
                    backend = backend.Id,
                    output.Path,
                    output.Kind,
                    output.Count,
                })),
            },
            cancellationToken);
        await File.WriteAllTextAsync(
            Path.Combine(outputDirectory, "report.html"),
            BuildHtml(report),
            Encoding.UTF8,
            cancellationToken);
    }

    public static async Task<AnalysisReport> ReadReportAsync(
        string outputDirectory,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(outputDirectory, "report.json");
        await using FileStream stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<AnalysisReport>(stream, JsonOptions, cancellationToken)
            ?? throw new InvalidDataException($"Could not read report: {path}");
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.Asynchronous);
        await JsonSerializer.SerializeAsync(stream, value, JsonOptions, cancellationToken);
    }

    /// <summary>
    /// Opens the report with how much was recovered, and where to read it.
    /// </summary>
    /// <remarks>
    /// A run that finished is not the same as a run that recovered anything, and the backend
    /// table cannot tell the two apart — every stage can report success while the code comes
    /// out unreadable. These are the numbers that say which happened. They sit above the
    /// detection and backend tables because they are the first thing anyone wants, and beside
    /// them is the path to the C#, because the output tree has a dozen directories and only
    /// one of them is the answer.
    /// </remarks>
    private static string BuildQualitySection(AnalysisReport report)
    {
        static string H(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
        Dictionary<string, long> map = report.Backends
            .FirstOrDefault(backend => backend.Id == "il2cpp-metadata-map")?.Metrics ?? [];
        Dictionary<string, long> merge = report.Backends
            .FirstOrDefault(backend => backend.Id == "ghidra-body-merge")?.Metrics ?? [];
        string? project = report.Backends
            .FirstOrDefault(backend => backend.Id == "project")?.Outputs.FirstOrDefault()?.Path;

        if (map.Count == 0 && merge.Count == 0 && project is null)
        {
            return string.Empty;
        }

        StringBuilder html = new();
        html.Append("<h2>Recovery quality</h2><table><tbody>");

        if (project is not null)
        {
            html.Append($"<tr><th>Read the code here</th><td><code>{H(project)}</code></td></tr>");
        }

        if (map.TryGetValue("markersTotal", out long markers) && markers > 0)
        {
            long resolved = map.GetValueOrDefault("markersResolved");
            html.Append($"<tr><th>Addresses resolved to names</th><td>{resolved:N0} / {markers:N0}"
                + $" ({100.0 * resolved / markers:F1}%)</td></tr>");
            html.Append($"<tr><th>String literals written back</th><td>"
                + $"{map.GetValueOrDefault("stringLiteralsInlined"):N0}</td></tr>");
        }

        if (merge.TryGetValue("methodsExamined", out long examined) && examined > 0)
        {
            long good = merge.GetValueOrDefault("bodiesAlreadyGood");
            long replaced = merge.GetValueOrDefault("bodiesReplaced");
            long annotated = merge.GetValueOrDefault("bodiesAnnotated");
            long accounted = good + replaced + annotated;
            html.Append($"<tr><th>Method bodies accounted for</th><td>{accounted:N0} / {examined:N0}"
                + $" ({100.0 * accounted / examined:F1}%)</td></tr>");
            html.Append($"<tr><th>&nbsp;&nbsp;recovered as C#</th><td>{good:N0}</td></tr>");
            html.Append($"<tr><th>&nbsp;&nbsp;taken from the decompiler</th><td>{replaced:N0}</td></tr>");
            html.Append($"<tr><th>&nbsp;&nbsp;C# kept, decompilation filed beside it</th><td>{annotated:N0}"
                + $" (in {merge.GetValueOrDefault("companionFiles"):N0} <code>.decompiled.txt</code> files)</td></tr>");
            html.Append($"<tr><th>&nbsp;&nbsp;still unrecovered</th><td>"
                + $"{merge.GetValueOrDefault("bodiesUnrecovered"):N0}</td></tr>");
        }
        else if (merge.Count > 0)
        {
            html.Append("<tr><th>Method bodies</th><td>The decompiler pass produced nothing to merge; "
                + "bodies are as Cpp2IL recovered them.</td></tr>");
        }

        return html.Append("</tbody></table>").ToString();
    }

    private static string BuildLimitationsSection(AnalysisReport report)
    {
        static string H(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
        List<Limitation> limitations = report.Limitations;
        if (limitations.Count == 0)
        {
            return string.Empty;
        }

        StringBuilder html = new("<h2>Limitations</h2><table><thead><tr><th>Stage</th><th>What is missing</th><th>How to get it</th></tr></thead><tbody>");
        foreach (Limitation limitation in limitations)
        {
            string count = limitation.Count is { } value ? $" ({value:N0})" : string.Empty;
            html.Append($"<tr><td>{H(limitation.Stage)}</td><td>{H(limitation.Reason)}{count}</td><td>{H(limitation.Remedy)}</td></tr>");
        }

        return html.Append("</tbody></table>").ToString();
    }

    private static string BuildPackageSection(AnalysisReport report)
    {
        BackendResult? facts = report.Backends.FirstOrDefault(backend => backend.Id == "package-facts");
        if (facts is null || facts.Metrics.Count == 0)
        {
            return string.Empty;
        }

        string path = WebUtility.HtmlEncode(facts.Outputs.FirstOrDefault()?.Path ?? string.Empty);
        StringBuilder html = new("<h2>Package facts</h2><table><tbody>");
        foreach ((string label, string key) in new[]
                 {
                     ("Signing certificates", "signingCertificates"), ("Exported components", "exportedComponents"),
                     ("Permissions", "permissions"), ("Native libraries", "nativeLibraries"),
                     ("Static JNI exports (Java_*)", "javaExports"), ("Libraries with JNI_OnLoad", "librariesWithJniOnLoad"),
                 })
        {
            html.Append($"<tr><th>{label}</th><td>{facts.Metrics.GetValueOrDefault(key):N0}</td></tr>");
        }

        return html.Append($"<tr><th>Details</th><td><code>{path}</code></td></tr></tbody></table>").ToString();
    }

    private static string BuildHtml(AnalysisReport report)
    {
        static string H(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
        StringBuilder html = new();
        html.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>UnityClawer report</title>")
            .Append("<style>body{font:14px system-ui;margin:2rem;max-width:1200px}table{border-collapse:collapse;width:100%}")
            .Append("th,td{border:1px solid #ccc;padding:.45rem;text-align:left}code{word-break:break-all}")
            .Append(".Success{color:#087830}.Partial,.MissingDependency{color:#9a6500}.Failed,.TimedOut{color:#b00020}</style></head><body>")
            .Append("<h1>UnityClawer analysis report</h1>")
            .Append($"<p>Status: <strong class=\"{report.Status}\">{report.Status}</strong> · Profile: {report.Profile}</p>")
            .Append($"<p>Input: <code>{H(report.Inventory.Input.Path)}</code><br>SHA-256: <code>{H(report.Inventory.Input.Sha256)}</code></p>")
            .Append(BuildQualitySection(report))
            .Append(BuildLimitationsSection(report))
            .Append(BuildPackageSection(report))
            .Append("<h2>Detection</h2><table><tbody>")
            .Append($"<tr><th>Unity</th><td>{report.Detection.IsUnity}</td></tr>")
            .Append($"<tr><th>Backend</th><td>{report.Detection.UnityBackend}</td></tr>")
            .Append($"<tr><th>DEX</th><td>{report.Detection.DexCount}</td></tr>")
            .Append($"<tr><th>Managed DLL</th><td>{report.Detection.ManagedAssemblyCount}</td></tr>")
            .Append($"<tr><th>IL2CPP binaries / metadata</th><td>{report.Detection.Il2CppBinaryCount} / {report.Detection.GlobalMetadataCount}</td></tr>")
            .Append($"<tr><th>Native libraries</th><td>{report.Detection.NativeLibraryCount}</td></tr>")
            .Append("</tbody></table><h2>Backends</h2><table><thead><tr><th>Backend</th><th>Status</th><th>Duration</th><th>Outputs</th><th>Notes</th></tr></thead><tbody>");

        foreach (BackendResult backend in report.Backends)
        {
            string outputs = string.Join("<br>", backend.Outputs.Select(output =>
                $"<code>{H(output.Path)}</code> ({H(output.Kind)}, {output.Count?.ToString() ?? "n/a"})"));
            string notes = H(backend.Error);
            if (backend.Warnings.Count > 0)
            {
                notes += "<br>" + string.Join("<br>", backend.Warnings.Select(H));
            }

            html.Append($"<tr><td>{H(backend.Id)}</td><td class=\"{backend.Status}\">{backend.Status}</td><td>{backend.Duration}</td><td>{outputs}</td><td>{notes}</td></tr>");
        }

        html.Append("</tbody></table><h2>Warnings</h2><ul>");
        foreach (string warning in report.Detection.Warnings.Concat(report.Warnings))
        {
            html.Append($"<li>{H(warning)}</li>");
        }

        html.Append("</ul></body></html>");
        return html.ToString();
    }
}
