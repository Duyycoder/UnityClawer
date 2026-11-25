using UnityClawer.Core.AiRewrite;

namespace UnityClawer.SmokeTests;

/// <summary>
/// The offline half of ai-rewrite: finding flagged methods and splicing bodies safely.
/// The model call itself needs a key and is exercised by running the command.
/// </summary>
internal static class AiRewriteSmokeTests
{
    private const string Source = """
        namespace Game
        {
            public class Card
            {
                private int value;

                // Partly unrecovered. What the compiled method does is in Card.decompiled.txt
                public int Score(int bonus)
                {
                    int obj1 = 0;
                    // il2cpp: field load 0x18
                    return obj1;
                }

                // Cpp2IL recovered no statements here; the body below is decompiled from
                // machine code by Ghidra, typed from the IL2CPP metadata.
                public void Reset()
                {
                    *(int *)(param_1 + 0x18) = 0;
                }

                public int Clean()
                {
                    return value;
                }
            }
        }
        """;

    public static void Run()
    {
        IReadOnlyList<string> targets = AiRewriteTargets.Find(Source);
        Check(targets.Count == 2, "Both flagged methods should be found, and the clean one ignored.");
        Check(targets[0] == "public int Score(int bonus)" && targets[1] == "public void Reset()",
            "Targets should be the declaration lines in file order.");

        SpliceResult result = MethodBodySplicer.Apply(Source, "Card.decompiled.txt",
        [
            new MethodRewrite("public int Score(int bonus)", "{\n    return value + bonus;\n}", "high", ""),
            new MethodRewrite("public void Reset()", "{\n    value = 0;\n}", "medium", "offset 0x18 is value"),
            new MethodRewrite("public int Clean()", "{\n    return 0;\n}", "high", ""),
            new MethodRewrite("public int Score(int bonus)", "{ return (; }", "low", ""),
        ]);

        Check(result.Applied == 2, $"Two rewrites should apply, got {result.Applied}.");
        Check(result.Rejections.Count == 2, "An unflagged method and an unparseable body must both be rejected.");
        Check(result.Text.Contains("return value + bonus;", StringComparison.Ordinal), "Score body was not spliced.");
        Check(!result.Text.Contains("obj1", StringComparison.Ordinal), "The replaced placeholder body should be gone.");
        Check(!result.Text.Contains("param_1", StringComparison.Ordinal), "The replaced decompiled body should be gone.");
        Check(!result.Text.Contains("Cpp2IL recovered no statements", StringComparison.Ordinal),
            "Old markers describe the old body and should be removed.");
        Check(result.Text.Contains("return value;", StringComparison.Ordinal), "The clean method must stay untouched.");
        Check(result.Text.Split('\n').Count(line => line.Contains("AI-reconstructed", StringComparison.Ordinal)) == 2,
            "Every rewritten body must carry the AI-reconstructed comment.");
        Check(AiRewriteTargets.Find(result.Text).Count == 0, "Rewritten methods should no longer be flagged.");

        // The old body holds a "}" inside a string, so line-based brace matching ends it early.
        string tricky = Source.Replace("return obj1;", "Log(\"}\"); return obj1;", StringComparison.Ordinal);
        SpliceResult broken = MethodBodySplicer.Apply(tricky, "Card.decompiled.txt",
            [new MethodRewrite("public int Score(int bonus)", "{\n    return value;\n}", "high", "")]);
        Check(broken.Applied == 0 && broken.Text == tricky,
            "A body whose braces fool the line matcher must leave the file unchanged.");

        SpliceResult injected = MethodBodySplicer.Apply(Source, "Card.decompiled.txt",
            [new MethodRewrite("public void Reset()", "{ value = 0; } public void Injected() { }", "high", "")]);
        Check(injected.Applied == 0 && !injected.Text.Contains("Injected", StringComparison.Ordinal),
            "A body that smuggles in an extra member must be rejected.");

        // Same declaration flagged in an outer and a nested type: neither may be guessed.
        string twice = Source.Replace("public int Clean()", """
            public class Inner
                    {
                        // Partly unrecovered. What the compiled method does is in Card.decompiled.txt
                        public void Reset()
                        {
                        }
                    }

                    public int Clean()
            """, StringComparison.Ordinal);
        SpliceResult ambiguous = MethodBodySplicer.Apply(twice, "Card.decompiled.txt",
            [new MethodRewrite("public void Reset()", "{\n    value = 0;\n}", "high", "")]);
        Check(ambiguous.Applied == 0, "A declaration flagged twice in one file must not be filled.");

        string root = Path.Combine(Path.GetTempPath(), $"AiRewriteSmoke-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            bool refused = false;
            try
            {
                new AiRewriteRunner(new AiRewriteOptions { SourceDirectory = root, OutputDirectory = Path.Combine(root, "ai") })
                    .RunAsync(null, CancellationToken.None).GetAwaiter().GetResult();
            }
            catch (ArgumentException)
            {
                refused = true;
            }

            Check(refused, "An output directory inside the source must be refused.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
