using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace UnityClawer.Core.AiRewrite;

/// <summary>
/// Copies the recovered game code and rewrites its flagged method bodies with Claude.
/// </summary>
/// <remarks>
/// Answers are cached under the output directory by a hash of the model, prompt version and
/// both input texts, so a re-run after an interruption — or after a crash halfway through
/// thousands of files — only pays for what it has not already asked.
/// </remarks>
public sealed class AiRewriteRunner
{
    private readonly AiRewriteOptions options;
    private readonly ClaudeMethodRewriter rewriter;
    private readonly object gate = new();

    public AiRewriteRunner(AiRewriteOptions options)
    {
        this.options = options;
        rewriter = new ClaudeMethodRewriter(options.Model);
    }

    public async Task<AiRewriteStatistics> RunAsync(IProgress<string>? progress, CancellationToken cancellationToken)
    {
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.SourceDirectory));
        string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(options.OutputDirectory));
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"Source directory does not exist: {source}");
        }

        // Inside the source, the copy would be enumerated as it is written and nest forever.
        if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase)
            || output.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Output must be outside the source; the source is kept as the pipeline's account.");
        }

        string cacheDirectory = Path.Combine(output, ".ai-cache");
        Directory.CreateDirectory(cacheDirectory);
        AiRewriteStatistics statistics = new();
        ConcurrentQueue<(string Relative, string Text, IReadOnlyList<string> Targets, string Companion)> work = new();

        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(source, file);
            string destination = Path.Combine(output, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination, overwrite: true);
            if (!file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            statistics.FilesScanned++;
            string text = File.ReadAllText(file);
            IReadOnlyList<string> targets = AiRewriteTargets.Find(text);
            if (targets.Count == 0)
            {
                continue;
            }

            statistics.FilesWithTargets++;
            statistics.MethodsTargeted += targets.Count;
            string companionPath = Path.ChangeExtension(file, ".decompiled.txt");
            string companion = File.Exists(companionPath) ? File.ReadAllText(companionPath) : string.Empty;
            if (text.Length + companion.Length > options.MaxInputCharacters)
            {
                statistics.FilesSkippedTooLarge++;
                statistics.Problems.Add($"{relative}: skipped, {text.Length + companion.Length:N0} characters exceeds the limit");
                continue;
            }

            if (work.Count < options.MaxFiles)
            {
                work.Enqueue((relative, text, targets, companion));
            }
        }

        int total = work.Count;
        int done = 0;
        await Parallel.ForEachAsync(
            work,
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.Concurrency), CancellationToken = cancellationToken },
            async (item, token) =>
            {
                await ProcessFileAsync(item.Relative, item.Text, item.Targets, item.Companion, output, cacheDirectory, statistics, token);
                int finished = Interlocked.Increment(ref done);
                progress?.Report($"[{finished}/{total}] {item.Relative}");
            });

        await File.WriteAllTextAsync(
            Path.Combine(output, "ai-rewrite-report.json"),
            JsonSerializer.Serialize(new { options.Model, PromptVersion = AiRewritePrompt.Version, Statistics = statistics },
                new JsonSerializerOptions { WriteIndented = true }),
            cancellationToken);
        return statistics;
    }

    private async Task ProcessFileAsync(
        string relative,
        string text,
        IReadOnlyList<string> targets,
        string companion,
        string output,
        string cacheDirectory,
        AiRewriteStatistics statistics,
        CancellationToken cancellationToken)
    {
        string message = AiRewritePrompt.UserMessage(relative.Replace('\\', '/'), targets, text, companion);
        string cachePath = Path.Combine(cacheDirectory, CacheKey(message) + ".json");
        RewriteResponse? response = null;
        bool cached = false;
        if (File.Exists(cachePath))
        {
            try
            {
                response = JsonSerializer.Deserialize<RewriteResponse>(await File.ReadAllTextAsync(cachePath, cancellationToken));
                cached = response is not null;
            }
            catch (JsonException)
            {
                // A damaged entry is a miss, not a reason to stop the run.
                response = null;
            }
        }

        if (response is null)
        {
            try
            {
                response = await rewriter.RewriteAsync(message, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Anthropic.Exceptions.AnthropicUnauthorizedException exception)
            {
                // Every other file would fail the same way; stop instead of sending them all.
                throw new InvalidOperationException(
                    "Claude API rejected the credentials. Set ANTHROPIC_API_KEY or run `ant auth login`.", exception);
            }
            catch (Exception exception) when (exception is Anthropic.Exceptions.AnthropicForbiddenException
                or Anthropic.Exceptions.AnthropicNotFoundException)
            {
                // Permission, billing or an unknown --model: the same for every file.
                throw new InvalidOperationException($"Claude API refused the request: {exception.Message}", exception);
            }
            catch (Exception exception)
            {
                Record(statistics, s => { s.FilesFailed++; s.Problems.Add($"{relative}: {exception.GetType().Name}: {exception.Message}"); });
                return;
            }

            // Refusals and truncations are cached too: re-asking the same input would pay
            // again for the same answer. Written to a temp name first so an interrupted
            // write never leaves a half file behind.
            string temporary = cachePath + ".tmp";
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(response), cancellationToken);
            File.Move(temporary, cachePath, overwrite: true);
        }

        if (response.Failure is not null)
        {
            Record(statistics, s =>
            {
                s.FilesFailed++;
                s.Problems.Add($"{relative}: {response.Failure}");
                if (!cached) { s.InputTokens += response.InputTokens; s.OutputTokens += response.OutputTokens; }
            });
            return;
        }

        string companionName = Path.GetFileNameWithoutExtension(relative) + ".decompiled.txt";
        SpliceResult result = MethodBodySplicer.Apply(text, companionName, response.Methods);
        if (result.Applied > 0)
        {
            await File.WriteAllTextAsync(Path.Combine(output, relative), result.Text, cancellationToken);
        }

        Record(statistics, s =>
        {
            if (cached) { s.FilesFromCache++; } else { s.FilesSentToModel++; s.InputTokens += response.InputTokens; s.OutputTokens += response.OutputTokens; }
            s.MethodsRewritten += result.Applied;
            s.MethodsRejected += result.Rejections.Count;
            s.Problems.AddRange(result.Rejections.Select(rejection => $"{relative}: {rejection}"));
        });
    }

    private void Record(AiRewriteStatistics statistics, Action<AiRewriteStatistics> update)
    {
        lock (gate)
        {
            update(statistics);
        }
    }

    private string CacheKey(string message) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{options.Model}\n{AiRewritePrompt.Version}\n{message}")));
}
