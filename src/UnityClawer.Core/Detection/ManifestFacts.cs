using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace UnityClawer.Core.Detection;

public sealed record ExportedComponent(string Kind, string Name, string Reason);

public sealed record ManifestSummary
{
    public string? Package { get; init; }
    public string? VersionCode { get; init; }
    public string? VersionName { get; init; }
    public string? MinSdk { get; init; }
    public string? TargetSdk { get; init; }
    public List<string> Permissions { get; init; } = [];
    public List<ExportedComponent> ExportedComponents { get; init; } = [];
}

/// <summary>
/// Package identity and attack surface, read from apktool's decoded output.
/// </summary>
/// <remarks>
/// apktool writes the manifest as text XML, and moves the version and SDK levels into
/// <c>apktool.yml</c>. A component counts as exported when it says so, or — for apps
/// targeting below API 31, where the attribute was optional — when it declares an
/// intent filter without saying otherwise, which was the platform's implicit default.
/// </remarks>
public static partial class ManifestFacts
{
    private static readonly XNamespace Android = "http://schemas.android.com/apk/res/android";
    private static readonly string[] ComponentKinds = ["activity", "activity-alias", "service", "receiver", "provider"];

    [GeneratedRegex(@"^\s*(?<key>minSdkVersion|targetSdkVersion|versionCode|versionName)\s*:\s*'?(?<value>[^'\r\n]*)'?\s*$", RegexOptions.Multiline)]
    private static partial Regex YamlValue();

    /// <summary>Returns null when the directory holds no decoded manifest.</summary>
    public static ManifestSummary? Read(string apktoolDirectory)
    {
        string manifestPath = Path.Combine(apktoolDirectory, "AndroidManifest.xml");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        XDocument document;
        try
        {
            // DTD processing off: the manifest comes from an untrusted package.
            using XmlReader reader = XmlReader.Create(manifestPath, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            document = XDocument.Load(reader);
        }
        catch (XmlException)
        {
            return null;
        }

        Dictionary<string, string> yaml = [];
        string yamlPath = Path.Combine(apktoolDirectory, "apktool.yml");
        if (File.Exists(yamlPath))
        {
            foreach (Match match in YamlValue().Matches(File.ReadAllText(yamlPath)))
            {
                yaml.TryAdd(match.Groups["key"].Value, match.Groups["value"].Value.Trim());
            }
        }

        XElement root = document.Root!;
        bool implicitExport = !int.TryParse(yaml.GetValueOrDefault("targetSdkVersion"), out int target) || target < 31;
        List<ExportedComponent> exported = [];
        foreach (XElement component in root.Descendants().Where(element => ComponentKinds.Contains(element.Name.LocalName)))
        {
            string name = (string?)component.Attribute(Android + "name") ?? "(unnamed)";
            string? flag = (string?)component.Attribute(Android + "exported");
            if (flag == "true")
            {
                exported.Add(new ExportedComponent(component.Name.LocalName, name, "android:exported=\"true\""));
            }
            else if (flag is null && implicitExport && component.Elements("intent-filter").Any())
            {
                exported.Add(new ExportedComponent(component.Name.LocalName, name, "intent-filter, targetSdk < 31"));
            }
        }

        return new ManifestSummary
        {
            Package = (string?)root.Attribute("package"),
            VersionCode = yaml.GetValueOrDefault("versionCode") ?? (string?)root.Attribute(Android + "versionCode"),
            VersionName = yaml.GetValueOrDefault("versionName") ?? (string?)root.Attribute(Android + "versionName"),
            MinSdk = yaml.GetValueOrDefault("minSdkVersion"),
            TargetSdk = yaml.GetValueOrDefault("targetSdkVersion"),
            Permissions = [.. root.Elements("uses-permission")
                .Select(element => (string?)element.Attribute(Android + "name"))
                .OfType<string>()
                .Distinct(StringComparer.Ordinal)],
            ExportedComponents = exported,
        };
    }
}
