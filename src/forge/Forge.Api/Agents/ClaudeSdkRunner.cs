// -----------------------------------------------------------------------
// <copyright file="ClaudeSdkRunner.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Agents;

using System.Runtime.CompilerServices;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using Forge.Api.Contracts;
using Microsoft.Extensions.Options;

/// <summary>
/// The Claude · SDK runtime, on Anthropic's official C# SDK (NuGet
/// <c>Anthropic</c>, which sends <c>anthropic-version: 2026-10-21</c>). It
/// sends the agent instructions and the last earlier turn marked for the
/// prompt cache, replays earlier turns, passes the chosen effort, and turns
/// the reply stream into agent events:
/// one <see cref="AgentEventKind.Token"/> per text delta, then
/// <see cref="AgentEventKind.Finished"/> or <see cref="AgentEventKind.Failed"/>.
/// <para>
/// The SDK retries rate limits, overloads and connection errors itself,
/// honouring <c>retry-after</c>, up to <see cref="AgentRunnerOptions.MaxRetries"/>
/// attempts. Whatever is left after the retries becomes a
/// <see cref="AgentEventKind.Failed"/> event carrying the status, Anthropic's
/// message and the request id.
/// </para>
/// <para>
/// It replaced a hand-written <c>/v1/messages</c> client, removed after the
/// live checks of 2026-12-05. See docs/claude-sdk/claude-sdk-runtime-design.md.
/// </para>
/// </summary>
public sealed class ClaudeSdkRunner
{
    /// <summary>
    /// Price of a 5-minute prompt-cache write relative to the model's input
    /// price. The runner's cache marks use the default 5-minute lifetime.
    /// Source: https://platform.claude.com/docs/en/about-claude/pricing
    /// (read 2026-12-05).
    /// </summary>
    internal const decimal CacheWriteMultiplier = 1.25m;

    /// <summary>
    /// Price of a prompt-cache read relative to the model's input price:
    /// 0.1 for the catalog's Claude models (Opus 4.7, Sonnet 4.6, Haiku 4.5).
    /// Some newer models read cheaper (Opus 5.5 at 0.05); they are not in the
    /// Claude SDK catalog. Same source as <see cref="CacheWriteMultiplier"/>.
    /// </summary>
    internal const decimal CacheReadMultiplier = 0.1m;

    private readonly IHttpClientFactory http;
    private readonly IOptions<AgentRunnerOptions> options;
    private readonly ILogger log;

    public ClaudeSdkRunner(IHttpClientFactory http, IOptions<AgentRunnerOptions> options, ILogger log)
    {
        this.http = http;
        this.options = options;
        this.log = log;
    }

    /// <summary>
    /// Builds the Messages API request for one turn. Pure, so the request
    /// shape is unit-tested without a network call.
    /// </summary>
    /// <param name="context">The turn's agent context: instructions, earlier turns and effort.</param>
    /// <param name="prompt">The new user message.</param>
    /// <param name="model">The catalog model; its id is sent.</param>
    /// <param name="maxTokens">The output-token ceiling (<see cref="AgentRunnerOptions.ClaudeMaxOutputTokens"/>).</param>
    internal static MessageCreateParams BuildParams(AgentContext context, string prompt, ModelInfo model, int maxTokens)
    {
        var priorTurns = context.Memory?.PriorTurns ?? Array.Empty<ConversationTurn>();
        var messages = new List<MessageParam>(priorTurns.Count + 1);
        for (var i = 0; i < priorTurns.Count; i++)
        {
            // The last earlier turn carries the cache mark, so every earlier
            // turn is read from the prompt cache and only the new user turn
            // is a cache miss.
            messages.Add(ToMessage(priorTurns[i], cache: i == priorTurns.Count - 1));
        }

        messages.Add(new UserMessageParam { Content = prompt });

        var effort = string.IsNullOrWhiteSpace(context.ReasoningEffort)
            ? null
            : context.ReasoningEffort.Trim().ToLowerInvariant();

        // Optional fields are only assigned when present: an assigned null
        // would be sent as an explicit null.
        if (string.IsNullOrEmpty(context.SoulMd))
        {
            return effort is null
                ? new MessageCreateParams { Model = model.Id, MaxTokens = maxTokens, Messages = messages }
                : new MessageCreateParams { Model = model.Id, MaxTokens = maxTokens, Messages = messages, OutputConfig = new OutputConfig { Effort = effort } };
        }

        var system = new List<TextBlockParam>
        {
            new() { Text = context.SoulMd, CacheControl = new CacheControlEphemeral() },
        };
        return effort is null
            ? new MessageCreateParams { Model = model.Id, MaxTokens = maxTokens, System = system, Messages = messages }
            : new MessageCreateParams { Model = model.Id, MaxTokens = maxTokens, System = system, Messages = messages, OutputConfig = new OutputConfig { Effort = effort } };
    }

    /// <summary>
    /// Turns an SDK or connection failure into the text of a
    /// <see cref="AgentEventKind.Failed"/> event. Every API error carries
    /// its HTTP status, so one case covers rate limits (429), overloads
    /// (529), bad requests (400, e.g. an effort the model does not take)
    /// and the rest.
    /// </summary>
    internal static string DescribeFailure(Exception ex) => ex switch
    {
        AnthropicApiException api => $"Anthropic {(int)api.StatusCode}: "
            + (string.IsNullOrWhiteSpace(api.ApiMessage) ? api.ResponseBody : api.ApiMessage)
            + (string.IsNullOrEmpty(api.RequestID) ? string.Empty : $" (request {api.RequestID})"),
        AnthropicSseException sse => $"Anthropic stream error: {sse.Message}",
        AnthropicIOException io => $"Anthropic connection failed: {io.Message}",
        HttpRequestException hre => $"Anthropic connection failed: {hre.Message}",
        _ => $"Anthropic call failed: {ex.Message}",
    };

    /// <summary>
    /// Cost of one turn from Anthropic's four token counts. Anthropic's
    /// <c>input_tokens</c> leaves out the cached part of the prompt, so the
    /// cache writes and reads are priced on top of it at their own rates.
    /// </summary>
    internal static decimal ComputeCost(ModelInfo model, ClaudeUsage usage)
    {
        var perInputToken = model.InputPricePerMTok / 1_000_000m;
        var cost = (usage.InputTokens * perInputToken)
            + (usage.CacheWriteTokens * perInputToken * CacheWriteMultiplier)
            + (usage.CacheReadTokens * perInputToken * CacheReadMultiplier)
            + (usage.OutputTokens * model.OutputPricePerMTok / 1_000_000m);
        return Math.Round(cost, 6);
    }

    /// <summary>
    /// The end event for a request Anthropic refused with an API error before
    /// any reply started: zero tokens and zero cost, because Anthropic bills
    /// nothing for it.
    /// </summary>
    internal static AgentEvent RejectedFailure(string reason) => new(
        AgentEventKind.Failed,
        DateTimeOffset.UtcNow,
        Error: reason,
        InputTokens: 0,
        OutputTokens: 0,
        CostUsd: 0m);

    /// <summary>
    /// Streams one turn. The caller has already checked the key and the
    /// model and emitted <see cref="AgentEventKind.Started"/>; this yields
    /// the text, then <see cref="AgentEventKind.Finished"/> or the event
    /// <paramref name="failed"/> builds from the reason, the input and output
    /// tokens counted so far, the characters streamed so far and the cost
    /// so far. Both end events carry the cache tokens.
    /// <para>
    /// Usage: the stream's start event carries the input, cache-write and
    /// cache-read counts; its delta event carries the output count and may
    /// repeat the others, in which case the later value wins.
    /// </para>
    /// </summary>
    internal async IAsyncEnumerable<AgentEvent> StreamAsync(
        string apiKey,
        string prompt,
        AgentContext context,
        ModelInfo model,
        Func<string, long, long, int, decimal?, AgentEvent> failed,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var settings = this.options.Value;
        var parameters = BuildParams(context, prompt, model, settings.ClaudeMaxOutputTokens);

        using var client = this.CreateClient(apiKey, settings);
        var usage = new ClaudeUsage(0, 0, 0, 0);
        string? messageId = null;
        var outputChars = 0;

        // True when Anthropic answered with an API error (400, 429, 529, …)
        // before any reply started: the request was refused, and Anthropic
        // bills nothing for it.
        var rejected = false;
        string? failReason = null;

        var stream = client.Messages.CreateStreaming(parameters, ct).GetAsyncEnumerator(ct);
        try
        {
            while (true)
            {
                RawMessageStreamEvent streamEvent;
                try
                {
                    if (!await stream.MoveNextAsync())
                    {
                        break;
                    }

                    streamEvent = stream.Current;
                }
                catch (Exception ex) when (ex is AnthropicException or HttpRequestException && !ct.IsCancellationRequested)
                {
                    failReason = DescribeFailure(ex);
                    rejected = ex is AnthropicApiException && messageId is null;
                    this.log.LogWarning(ex, "Claude SDK turn failed: {Reason}", failReason);
                    break;
                }

                if (streamEvent.TryPickContentBlockDelta(out var blockDelta)
                    && blockDelta.Delta.TryPickText(out var text)
                    && !string.IsNullOrEmpty(text.Text))
                {
                    outputChars += text.Text.Length;
                    yield return new AgentEvent(AgentEventKind.Token, DateTimeOffset.UtcNow, Text: text.Text);
                }
                else if (streamEvent.TryPickStart(out var start))
                {
                    messageId = start.Message.ID;
                    var startUsage = start.Message.Usage;
                    usage = new ClaudeUsage(
                        startUsage.InputTokens,
                        startUsage.CacheCreationInputTokens ?? 0,
                        startUsage.CacheReadInputTokens ?? 0,
                        startUsage.OutputTokens);
                }
                else if (streamEvent.TryPickDelta(out var messageDelta))
                {
                    var deltaUsage = messageDelta.Usage;
                    usage = new ClaudeUsage(
                        deltaUsage.InputTokens ?? usage.InputTokens,
                        deltaUsage.CacheCreationInputTokens ?? usage.CacheWriteTokens,
                        deltaUsage.CacheReadInputTokens ?? usage.CacheReadTokens,
                        deltaUsage.OutputTokens);
                }
            }
        }
        finally
        {
            await stream.DisposeAsync();
        }

        var cost = ComputeCost(model, usage);

        // Anthropic's id for the reply plus its usage, so a turn can be
        // matched to Anthropic's records (and checked against agent_usage).
        // No prompt or reply text is logged.
        this.log.LogInformation(
            "Claude SDK turn {MessageId} on {Model} (effort {Effort}): input {InputTokens}, cache write {CacheWriteTokens}, cache read {CacheReadTokens}, output {OutputTokens}, cost {CostUsd} USD{Failure}",
            messageId ?? "(none)",
            model.Id,
            string.IsNullOrWhiteSpace(context.ReasoningEffort) ? "default" : context.ReasoningEffort,
            usage.InputTokens,
            usage.CacheWriteTokens,
            usage.CacheReadTokens,
            usage.OutputTokens,
            cost,
            failReason is null ? string.Empty : $"; failed: {failReason}");

        var cacheRead = usage.CacheReadTokens > 0 ? usage.CacheReadTokens : (long?)null;
        var cacheWrite = usage.CacheWriteTokens > 0 ? usage.CacheWriteTokens : (long?)null;

        if (failReason is not null && rejected)
        {
            // A refused request costs nothing, so record exactly that rather
            // than the dispatcher's character-based estimate, which is meant
            // for failures whose usage is unknown.
            yield return RejectedFailure(failReason);
            yield break;
        }

        if (failReason is not null)
        {
            yield return failed(failReason, usage.InputTokens, usage.OutputTokens, outputChars, cost > 0m ? cost : null)
                with { CacheReadTokens = cacheRead, CacheWriteTokens = cacheWrite };
            yield break;
        }

        yield return new AgentEvent(
            AgentEventKind.Finished,
            DateTimeOffset.UtcNow,
            InputTokens: usage.InputTokens,
            OutputTokens: usage.OutputTokens,
            CostUsd: cost,
            CacheReadTokens: cacheRead,
            CacheWriteTokens: cacheWrite);
    }

    /// <summary>
    /// One client per turn, so a changed key, endpoint or retry count takes
    /// effect on the next turn. The HTTP connection comes from the factory's
    /// pooled handler, so a per-turn client does not open a new connection
    /// each time.
    /// </summary>
    private AnthropicClient CreateClient(string apiKey, AgentRunnerOptions settings) => new()
    {
        ApiKey = apiKey,
        BaseUrl = settings.AnthropicBaseUrl,
        MaxRetries = Math.Max(0, settings.MaxRetries),
        Timeout = settings.WallClockBudget,
        HttpClient = this.http.CreateClient(AgentRunnerDispatcher.ClientName),
    };

    private static MessageParam ToMessage(ConversationTurn turn, bool cache)
    {
        var isAssistant = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase);
        if (!cache)
        {
            return isAssistant
                ? new AssistantMessageParam { Content = turn.Content }
                : new UserMessageParam { Content = turn.Content };
        }

        var blocks = new List<ContentBlockParam>
        {
            new TextBlockParam { Text = turn.Content, CacheControl = new CacheControlEphemeral() },
        };
        return isAssistant
            ? new AssistantMessageParam { Content = blocks }
            : new UserMessageParam { Content = blocks };
    }
}

/// <summary>
/// Anthropic's token counts for one turn. <paramref name="InputTokens"/>
/// excludes the cached part of the prompt, which is counted in
/// <paramref name="CacheWriteTokens"/> (written to the cache this turn) and
/// <paramref name="CacheReadTokens"/> (read from it).
/// </summary>
internal sealed record ClaudeUsage(long InputTokens, long CacheWriteTokens, long CacheReadTokens, long OutputTokens);