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
/// The Claude · SDK runtime's transport on Anthropic's official C# SDK
/// (NuGet <c>Anthropic</c>). It sends the same request the hand-written
/// <c>/v1/messages</c> transport sends (agent instructions and the last
/// earlier turn marked for the prompt cache, earlier turns replayed, the
/// chosen effort) and turns the reply stream into the same agent events:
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
/// Chosen by <see cref="AgentRunnerOptions.ClaudeSdkTransport"/> =
/// <c>sdk</c>; <c>http</c> keeps the hand-written transport. See
/// docs/claude-sdk/claude-sdk-runtime-design.md.
/// </para>
/// </summary>
public sealed class ClaudeSdkRunner
{
    /// <summary>Setting value that selects this runner.</summary>
    public const string TransportSdk = "sdk";

    /// <summary>Setting value that selects the hand-written transport.</summary>
    public const string TransportHttp = "http";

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
    /// True when the setting selects this runner. Anything other than
    /// <c>sdk</c> (including an unset or misspelt value) keeps the
    /// hand-written transport.
    /// </summary>
    public static bool IsSelected(AgentRunnerOptions options)
        => string.Equals(options.ClaudeSdkTransport?.Trim(), TransportSdk, StringComparison.OrdinalIgnoreCase);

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
    /// Streams one turn. The caller has already checked the key and the
    /// model and emitted <see cref="AgentEventKind.Started"/>; this yields
    /// the text, then <see cref="AgentEventKind.Finished"/> or the event
    /// <paramref name="failed"/> builds from the reason, the tokens counted
    /// so far and the characters streamed so far.
    /// </summary>
    internal async IAsyncEnumerable<AgentEvent> StreamAsync(
        string apiKey,
        string prompt,
        AgentContext context,
        ModelInfo model,
        Func<string, long, long, int, AgentEvent> failed,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var settings = this.options.Value;
        var parameters = BuildParams(context, prompt, model, settings.ClaudeMaxOutputTokens);

        using var client = this.CreateClient(apiKey, settings);
        long inputTokens = 0;
        long outputTokens = 0;
        var outputChars = 0;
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
                    inputTokens = start.Message.Usage.InputTokens;
                }
                else if (streamEvent.TryPickDelta(out var messageDelta))
                {
                    if (messageDelta.Usage.InputTokens is long input)
                    {
                        inputTokens = input;
                    }

                    outputTokens = messageDelta.Usage.OutputTokens;
                }
            }
        }
        finally
        {
            await stream.DisposeAsync();
        }

        if (failReason is not null)
        {
            yield return failed(failReason, inputTokens, outputTokens, outputChars);
            yield break;
        }

        yield return new AgentEvent(
            AgentEventKind.Finished,
            DateTimeOffset.UtcNow,
            InputTokens: inputTokens,
            OutputTokens: outputTokens,
            CostUsd: AgentRunnerDispatcher.ComputeCost(model, inputTokens, outputTokens));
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