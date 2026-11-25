namespace UnityClawer.Core.AiRewrite;

public sealed record AiRewriteOptions
{
    /// <summary>The recovered <c>project/game</c> directory.</summary>
    public required string SourceDirectory { get; init; }

    /// <summary>Where the rewritten copy goes; the source is never modified.</summary>
    public required string OutputDirectory { get; init; }

    public string Model { get; init; } = ClaudeMethodRewriter.DefaultModel;
    public int MaxFiles { get; init; } = int.MaxValue;
    public int Concurrency { get; init; } = 4;

    /// <summary>Files larger than this (C# + decompilation, in characters) are skipped, not truncated.</summary>
    public int MaxInputCharacters { get; init; } = 400_000;
}

public sealed record AiRewriteStatistics
{
    public int FilesScanned { get; set; }
    public int FilesWithTargets { get; set; }
    public int FilesSentToModel { get; set; }
    public int FilesFromCache { get; set; }
    public int FilesSkippedTooLarge { get; set; }
    public int FilesFailed { get; set; }
    public int MethodsTargeted { get; set; }
    public int MethodsRewritten { get; set; }
    public int MethodsRejected { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public List<string> Problems { get; } = [];
}
