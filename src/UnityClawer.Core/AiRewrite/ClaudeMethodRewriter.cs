using System.Text.Json;
using Anthropic;
using Anthropic.Models.Beta.Messages;

namespace UnityClawer.Core.AiRewrite;

/// <summary>The model's answer for one file, or why there is none.</summary>
public sealed record RewriteResponse(IReadOnlyList<MethodRewrite> Methods, string? Failure, long InputTokens, long OutputTokens);

/// <summary>
/// Asks Claude for the bodies of one file's flagged methods, as schema-checked JSON.
/// </summary>
public sealed class ClaudeMethodRewriter
{
    public const string DefaultModel = "claude-opus-5-5";

    private readonly AnthropicClient client = new();
    private readonly string model;

    public ClaudeMethodRewriter(string model) => this.model = model;

    public string Model => model;

    public async Task<RewriteResponse> RewriteAsync(string userMessage, CancellationToken cancellationToken)
    {
        BetaMessage response = await client.Beta.Messages.Create(new MessageCreateParams
        {
            Model = model,
            MaxTokens = 16000,
            // Server-side refusal fallback: a policy decline on reverse-engineering content is
            // re-served by a fallback model inside the same call instead of failing the file.
            Betas = ["server-side-fallback-2026-07-01"],
            Fallbacks = new Default(),
            System = AiRewritePrompt.System,
            OutputConfig = new BetaOutputConfig
            {
                Effort = Effort.High,
                Format = new BetaJsonOutputFormat { Schema = AiRewritePrompt.Schema() },
            },
            Messages = [new BetaUserMessageParam { Content = userMessage }],
        }, cancellationToken);

        long input = response.Usage.InputTokens;
        long output = response.Usage.OutputTokens;
        if (response.StopReason == "refusal")
        {
            return new RewriteResponse([], "refused by the model", input, output);
        }

        if (response.StopReason == "max_tokens")
        {
            return new RewriteResponse([], "response truncated at max_tokens", input, output);
        }

        string json = string.Concat(response.Content
            .Select(block => block.TryPickText(out BetaTextBlock? text) ? text.Text : string.Empty));
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            List<MethodRewrite> methods = [];
            foreach (JsonElement method in document.RootElement.GetProperty("methods").EnumerateArray())
            {
                methods.Add(new MethodRewrite(
                    method.GetProperty("declaration").GetString() ?? string.Empty,
                    method.GetProperty("body").GetString() ?? string.Empty,
                    method.GetProperty("confidence").GetString() ?? "low",
                    method.GetProperty("notes").GetString() ?? string.Empty));
            }

            return new RewriteResponse(methods, null, input, output);
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return new RewriteResponse([], $"unparseable response: {exception.Message}", input, output);
        }
    }
}
