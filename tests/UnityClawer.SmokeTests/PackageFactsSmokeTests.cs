using UnityClawer.Core.Android;
using UnityClawer.Core.Detection;
using UnityClawer.Core.Models;
using UnityClawer.Core.Reporting;

namespace UnityClawer.SmokeTests;

/// <summary>Offline checks for the package-facts stage, the mapping converter and limitations.</summary>
internal static class PackageFactsSmokeTests
{
    public static void Run(string root)
    {
        TestMappingConversion(root);
        TestManifestFacts(root);
        TestUnsignedApk(root);
        TestLimitations();
    }

    private static void TestMappingConversion(string root)
    {
        string mapping = Path.Combine(root, "mapping.txt");
        File.WriteAllLines(mapping,
        [
            "# compiler: R8",
            "com.game.Store -> a.b:",
            "    com.game.Item[] items -> a",
            "    1:3:void buy(com.game.Item,int):10:12 -> a",
            "    4:4:void com.game.Other.inlined():5:5 -> a",
            "    5:5:void helper():30:30 -> b",
            "    5:5:void run():20 -> b",
            "    void <init>() -> <init>",
            "com.game.Item -> a.c:",
        ]);
        string tiny = Path.Combine(root, "mapping.tiny");
        int classes = ProguardMappingConverter.Convert(mapping, tiny);
        string[] lines = File.ReadAllLines(tiny);
        Check(classes == 2, "Both classes should be counted.");
        Check(lines[0] == "tiny\t2\t0\tofficial\tnamed", "Tiny v2 header is wrong.");
        Check(lines.Contains("c\ta/b\tcom/game/Store"), "Class rename line is wrong.");
        Check(lines.Contains("\tf\t[La/c;\ta\titems"), "Field descriptor must use the obfuscated element type.");
        Check(lines.Contains("\tm\t(La/c;I)V\ta\tbuy"), "Method descriptor must use obfuscated parameter types.");
        Check(!lines.Any(line => line.Contains("inlined", StringComparison.Ordinal)), "Inlined frames must be skipped.");
        Check(lines.Contains("\tm\t()V\tb\trun") && !lines.Any(line => line.EndsWith("\thelper", StringComparison.Ordinal)),
            "Within one range, the last line is the real method; the inlined callee before it is not.");
        Check(!lines.Any(line => line.Contains("<init>", StringComparison.Ordinal)), "Constructors keep their names.");
    }

    private static void TestManifestFacts(string root)
    {
        string directory = Path.Combine(root, "apktool-out");
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "AndroidManifest.xml"), """
            <?xml version="1.0" encoding="utf-8"?>
            <manifest xmlns:android="http://schemas.android.com/apk/res/android" package="com.game">
              <uses-permission android:name="android.permission.INTERNET"/>
              <application>
                <activity android:name=".Main" android:exported="true"/>
                <receiver android:name=".Legacy"><intent-filter><action android:name="x"/></intent-filter></receiver>
                <service android:name=".Hidden" android:exported="false"/>
              </application>
            </manifest>
            """);
        File.WriteAllText(Path.Combine(directory, "apktool.yml"), "sdkInfo:\n  minSdkVersion: 21\n  targetSdkVersion: 30\nversionInfo:\n  versionCode: 7\n  versionName: 1.2\n");
        ManifestSummary summary = ManifestFacts.Read(directory) ?? throw new InvalidOperationException("Manifest was not read.");
        Check(summary.Package == "com.game" && summary.VersionCode == "7" && summary.TargetSdk == "30", "Identity fields are wrong.");
        Check(summary.Permissions.SequenceEqual(["android.permission.INTERNET"]), "Permissions were not read.");
        Check(summary.ExportedComponents.Count == 2, "Explicit export and pre-31 intent-filter export should both count.");
    }

    private static void TestUnsignedApk(string root)
    {
        string apk = Path.Combine(root, "unsigned.apk");
        using (System.IO.Compression.ZipArchive zip = System.IO.Compression.ZipFile.Open(apk, System.IO.Compression.ZipArchiveMode.Create))
        {
            zip.CreateEntry("classes.dex");
        }

        ApkSignature signature = ApkSignatureFacts.Read(apk);
        Check(!signature.V1 && !signature.V2 && !signature.V3 && signature.Problems.Count == 0,
            "An unsigned APK should report no schemes and no problems.");
    }

    private static void TestLimitations()
    {
        List<Limitation> limitations = LimitationAdvisor.Derive(
        [
            new BackendResult { Id = "ghidra-native", Status = BackendStatus.MissingDependency },
            new BackendResult { Id = "ghidra-body-merge", Status = BackendStatus.Success, Metrics = new() { ["bodiesAnnotated"] = 5 } },
        ]);
        Check(limitations.Any(item => item.Stage == "ghidra-native" && item.Remedy.Contains("-Tier fidelity", StringComparison.Ordinal)),
            "Missing Ghidra should point at the fidelity tier.");
        Check(limitations.Any(item => item.Kind == "partial-bodies" && item.Count == 5), "Partial bodies should be counted.");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
