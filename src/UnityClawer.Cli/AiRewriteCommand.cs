using UnityClawer.Core.AiRewrite;

namespace UnityClawer.Cli;

/// <summary>
/// <c>ai-rewrite</c>: runs over an existing <c>project/game</c> folder rather than inside
/// <c>rip</c>, because it costs money per file and is worth repeating with a different model
/// or prompt without re-running hours of decompilation.
/// </summary>
internal static class AiRewriteCommand
{
    public static async Task<int> RunAsync(string[] args)
    {
        AiRewriteOptions options;
        try
        {
            options = Parse(args);
        }
        catch (ArgumentException exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 64;
        }

        using CancellationTokenSource cancellation = new();
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        Console.WriteLine($"Source: {Path.GetFullPath(options.SourceDirectory)}");
        Console.WriteLine($"Output: {Path.GetFullPath(options.OutputDirectory)}");
        Console.WriteLine($"Model : {options.Model}");
        try
        {
            AiRewriteStatistics statistics = await new AiRewriteRunner(options)
                .RunAsync(new Progress<string>(Console.WriteLine), cancellation.Token);
            Console.WriteLine();
            Console.WriteLine($"Files   : {statistics.FilesWithTargets:N0} with flagged methods of {statistics.FilesScanned:N0} scanned");
            Console.WriteLine($"          {statistics.FilesSentToModel:N0} sent, {statistics.FilesFromCache:N0} cached, "
                + $"{statistics.FilesFailed:N0} failed, {statistics.FilesSkippedTooLarge:N0} too large");
            Console.WriteLine($"Methods : {statistics.MethodsRewritten:N0} rewritten, {statistics.MethodsRejected:N0} rejected, "
                + $"{statistics.MethodsTargeted:N0} flagged");
            Console.WriteLine($"Tokens  : {statistics.InputTokens:N0} in, {statistics.OutputTokens:N0} out");
            Console.WriteLine($"Details : {Path.Combine(Path.GetFullPath(options.OutputDirectory), "ai-rewrite-report.json")}");
            return statistics.FilesFailed > 0 ? 2 : 0;
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("Cancelled. Answers received so far are cached; run the same command to continue.");
            return 130;
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 1;
        }
    }

    private static AiRewriteOptions Parse(string[] args)
    {
        string? source = null;
        string? output = null;
        string model = ClaudeMethodRewriter.DefaultModel;
        int maxFiles = int.MaxValue;
        int concurrency = 4;
        for (int index = 0; index < args.Length; index++)
        {
            string argument = args[index];
            switch (argument)
            {
                case "-o":
                case "--output":
                    output = Program.RequireValue(args, ref index, argument);
                    break;
                case "--model":
                    model = Program.RequireValue(args, ref index, argument);
                    break;
                case "--max-files":
                    maxFiles = PositiveInt(Program.RequireValue(args, ref index, argument), argument);
                    break;
                case "--concurrency":
                    concurrency = PositiveInt(Program.RequireValue(args, ref index, argument), argument);
                    break;
                case "-h":
                case "--help":
                    Program.PrintHelp();
                    throw new ArgumentException("Help requested.");
                default:
                    if (argument.StartsWith('-'))
                    {
                        throw new ArgumentException($"Unknown option: {argument}");
                    }

                    source = source is null ? argument : throw new ArgumentException("ai-rewrite takes a single source folder.");
                    break;
            }
        }

        if (source is null)
        {
            throw new ArgumentException("ai-rewrite requires the recovered project/game folder.");
        }

        string fullSource = Path.GetFullPath(source).TrimEnd(Path.DirectorySeparatorChar);
        return new AiRewriteOptions
        {
            SourceDirectory = fullSource,
            OutputDirectory = output ?? fullSource + "-ai",
            Model = model,
            MaxFiles = maxFiles,
            Concurrency = concurrency,
        };
    }

    private static int PositiveInt(string value, string option) =>
        int.TryParse(value, out int parsed) && parsed > 0
            ? parsed
            : throw new ArgumentException($"{option} must be a positive integer.");
}
