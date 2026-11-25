using UnityClawer.Core.Models;

namespace UnityClawer.Core.Reporting;

/// <summary>Something the run could not recover, why, and what would change that.</summary>
public sealed record Limitation(string Stage, string Kind, string Reason, string Remedy, long? Count = null);

/// <summary>
/// Turns backend outcomes into a list of what is missing from the output and how to get it.
/// </summary>
/// <remarks>
/// The backend table says each stage's status; it does not say what a reader of the C# loses
/// because of it, or what to do. Derived on demand from the backends, so it can never fall
/// out of step with them.
/// </remarks>
public static class LimitationAdvisor
{
    /// <summary>Which setup tier installs the tool a backend needs.</summary>
    private static readonly Dictionary<string, (string Loss, string Tier)> MissingTool = new(StringComparer.Ordinal)
    {
        ["ghidra-native"] = ("IL2CPP field loads and typed call targets stay unresolved; flagged bodies keep placeholders.", "fidelity"),
        ["ghidra-body-merge"] = ("No machine-code bodies are merged into the C#.", "fidelity"),
        ["cpp2il"] = ("No C# is recovered from the IL2CPP build.", "core"),
        ["il2cppdumper"] = ("Addresses in the recovered C# stay unnamed.", "core"),
        ["il2cpp-metadata-map"] = ("Addresses in the recovered C# stay unnamed.", "core"),
        ["jadx"] = ("No Java source for the Android side.", "core"),
        ["apktool"] = ("No decoded manifest or resources; package facts are partial.", "core"),
        ["ilspy-mono"] = ("Mono assemblies are not decompiled.", "core"),
        ["jvm-fallback"] = ("The alternate DEX decompilation is missing.", "deep"),
    };

    public static List<Limitation> Derive(IEnumerable<BackendResult> backends)
    {
        List<Limitation> limitations = [];
        foreach (BackendResult backend in backends)
        {
            switch (backend.Status)
            {
                case BackendStatus.MissingDependency:
                    (string loss, string tier) = MissingTool.GetValueOrDefault(backend.Id, ("Its output is missing.", "core"));
                    limitations.Add(new Limitation(backend.Id, "missing-tool", loss,
                        $@"Run .\scripts\Setup-Tools.ps1 -Tier {tier}, then re-run the same command to continue."));
                    break;
                case BackendStatus.TimedOut:
                    limitations.Add(new Limitation(backend.Id, "timed-out", "The stage hit its time budget; its output is partial.",
                        "Raise --timeout-minutes (analyze) and re-run; completed stages are reused."));
                    break;
                case BackendStatus.Failed:
                    limitations.Add(new Limitation(backend.Id, "failed", "The stage failed; see the error in the backend table.",
                        "Check logs/ for this stage; the other stages' output is unaffected."));
                    break;
            }
        }

        Dictionary<string, long> merge = backends.FirstOrDefault(backend => backend.Id == "ghidra-body-merge")?.Metrics ?? [];
        long unrecovered = merge.GetValueOrDefault("bodiesUnrecovered");
        long annotated = merge.GetValueOrDefault("bodiesAnnotated");
        if (unrecovered + annotated > 0)
        {
            limitations.Add(new Limitation("ghidra-body-merge", "partial-bodies",
                "Some method bodies are only partly recovered as C#; the machine-code account is in .decompiled.txt files.",
                "Read the companion files, or run `unityclawer ai-rewrite <output>/project/game` to reconstruct them.",
                unrecovered + annotated));
        }

        return limitations;
    }
}
