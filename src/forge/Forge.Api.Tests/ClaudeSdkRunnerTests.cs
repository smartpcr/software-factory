// -----------------------------------------------------------------------
// <copyright file="ClaudeSdkRunnerTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Agents;
using Forge.Api.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>
/// The Claude · SDK runtime on Anthropic's official C# SDK
/// (docs/claude-sdk/claude-sdk-runtime-design.md). T1 pins the request the
/// runner builds; T3 runs both transports against the same recorded stream
/// and expects the same agent events; T4 pins what goes on the wire. No test
/// calls Anthropic: an in-process handler plays the recorded stream back.
/// </summary>
public sealed class ClaudeSdkRunnerTests
{
    private const string ApiKey = "sk-ant-test-key";
    private const string BaseUrl = "https://anthropic.test";

    private static readonly ModelInfo Opus = new("claude-opus-4-7", "anthropic", "claude-4", "Opus", 1_000_000, 5m, 25m, false, true, "live");

    private static readonly AgentContext Context = new(
        CrewId: "crew-claude",
        Model: "claude-opus-4-7",
        SoulMd: "You are the engineer.",
        WorktreePath: "C:/wt",
        AllowedTools: Array.Empty<string>(),
        Backend: AgentBackend.Claude,
        InvokeMode: AgentInvokeMode.Sdk);

    // ── T1: the request ───────────────────────────────────────────────────

    [Fact]
    public void T1_Request_CarriesModelMaxTokensAndCachedInstructions_AndNoEffortWhenNoneChosen()
    {
        var body = Body(ClaudeSdkRunner.BuildParams(Context, "Do the task.", Opus, 32000));

        Assert.Equal("claude-opus-4-7", body.GetProperty("model").GetString());
        Assert.Equal(32000, body.GetProperty("max_tokens").GetInt32());
        var system = Assert.Single(body.GetProperty("system").EnumerateArray());
        Assert.Equal("You are the engineer.", system.GetProperty("text").GetString());
        Assert.Equal("ephemeral", system.GetProperty("cache_control").GetProperty("type").GetString());
        var message = Assert.Single(body.GetProperty("messages").EnumerateArray());
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal("Do the task.", message.GetProperty("content").GetString());
        Assert.False(body.TryGetProperty("output_config", out _));
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("xhigh", "xhigh")]
    [InlineData("max", "max")]
    [InlineData(" XHigh ", "xhigh")]
    public void T1_Request_SendsEachEffortLevel_IncludingXhigh(string chosen, string sent)
    {
        var body = Body(ClaudeSdkRunner.BuildParams(Context with { ReasoningEffort = chosen }, "p", Opus, 32000));

        Assert.Equal(sent, body.GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public void T1_Request_ReplaysEarlierTurns_AndMarksOnlyTheLastOneForTheCache()
    {
        var context = Context with
        {
            Memory = new AgentMemoryHandle(PriorTurns: new[]
            {
                new ConversationTurn("user", "first ask", 1, 0),
                new ConversationTurn("assistant", "first answer", 1, 0),
            }),
        };

        var messages = Body(ClaudeSdkRunner.BuildParams(context, "second ask", Opus, 32000))
            .GetProperty("messages").EnumerateArray().ToList();

        Assert.Equal(3, messages.Count);
        Assert.Equal("user", messages[0].GetProperty("role").GetString());
        Assert.Equal("first ask", messages[0].GetProperty("content").GetString());
        Assert.Equal("assistant", messages[1].GetProperty("role").GetString());
        var cached = Assert.Single(messages[1].GetProperty("content").EnumerateArray());
        Assert.Equal("first answer", cached.GetProperty("text").GetString());
        Assert.Equal("ephemeral", cached.GetProperty("cache_control").GetProperty("type").GetString());
        Assert.Equal("user", messages[2].GetProperty("role").GetString());
        Assert.Equal("second ask", messages[2].GetProperty("content").GetString());
    }

    [Fact]
    public void T1_Request_LeavesOutTheInstructionsBlock_WhenTheAgentHasNone()
    {
        var body = Body(ClaudeSdkRunner.BuildParams(Context with { SoulMd = string.Empty }, "p", Opus, 32000));

        Assert.False(body.TryGetProperty("system", out _));
    }

    [Theory]
    [InlineData("sdk", true)]
    [InlineData(" SDK ", true)]
    [InlineData("http", false)]
    [InlineData("", false)]
    [InlineData("sdkk", false)]
    public void Transport_IsChosenBySetting_AndDefaultsToTheHandWrittenOne(string setting, bool selected)
    {
        Assert.Equal(selected, ClaudeSdkRunner.IsSelected(new AgentRunnerOptions { ClaudeSdkTransport = setting }));
        Assert.False(ClaudeSdkRunner.IsSelected(new AgentRunnerOptions()));
    }

    // ── T3: both transports give the same events ──────────────────────────

    [Fact]
    public async Task T3_BothTransports_TurnTheRecordedStreamIntoTheSameEvents()
    {
        var sdk = await RunAsync(ClaudeSdkRunner.TransportSdk, StreamResponder());
        var http = await RunAsync(ClaudeSdkRunner.TransportHttp, StreamResponder());

        Assert.Equal(
            new[] { AgentEventKind.Started, AgentEventKind.Token, AgentEventKind.Token, AgentEventKind.Token, AgentEventKind.Finished },
            sdk.Events.Select(e => e.Kind));
        Assert.Equal(http.Events.Select(e => e.Kind), sdk.Events.Select(e => e.Kind));
        Assert.Equal(new[] { "Hello", ", world", "!" }, sdk.Events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text));
        Assert.Equal(
            http.Events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text),
            sdk.Events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text));

        var sdkDone = sdk.Events.Last();
        var httpDone = http.Events.Last();
        Assert.Equal(25, sdkDone.InputTokens);
        Assert.Equal(15, sdkDone.OutputTokens);
        Assert.Equal(httpDone.InputTokens, sdkDone.InputTokens);
        Assert.Equal(httpDone.OutputTokens, sdkDone.OutputTokens);
        Assert.Equal(httpDone.CostUsd, sdkDone.CostUsd);
    }

    // ── T2: usage, cost and errors ────────────────────────────────────────

    [Fact]
    public async Task T2_Cost_PricesInputCacheWritesCacheReadsAndOutputAtTheirOwnRates()
    {
        var run = await RunAsync(
            ClaudeSdkRunner.TransportSdk,
            StreamResponder(sse => sse.Replace(
                "\"cache_creation_input_tokens\":0,\"cache_read_input_tokens\":0",
                "\"cache_creation_input_tokens\":1000,\"cache_read_input_tokens\":4000")));

        var done = run.Events.Last();
        Assert.Equal(AgentEventKind.Finished, done.Kind);
        Assert.Equal(25, done.InputTokens);
        Assert.Equal(1000, done.CacheWriteTokens);
        Assert.Equal(4000, done.CacheReadTokens);
        Assert.Equal(15, done.OutputTokens);

        // Opus 4.7 at $5 in / $25 out: 25 x $5 + 1000 x $6.25 (write, 1.25x)
        // + 4000 x $0.50 (read, 0.1x) + 15 x $25 = $8,750 per million tokens.
        Assert.Equal(0.00875m, done.CostUsd);
    }

    [Fact]
    public async Task T2_Usage_WithoutCacheTokens_LeavesTheCacheCountsEmpty()
    {
        var done = (await RunAsync(ClaudeSdkRunner.TransportSdk, StreamResponder())).Events.Last();

        Assert.Null(done.CacheReadTokens);
        Assert.Null(done.CacheWriteTokens);
        Assert.Equal((25 * 5m + 15 * 25m) / 1_000_000m, done.CostUsd);
    }

    [Fact]
    public async Task T2_InputReportedOnlyAtTheStartOfTheStream_IsStillCounted()
    {
        Func<string, string> startOnly = sse => sse.Replace(
            "\"usage\":{\"input_tokens\":25,\"output_tokens\":15}",
            "\"usage\":{\"output_tokens\":15}");

        var sdk = await RunAsync(ClaudeSdkRunner.TransportSdk, StreamResponder(startOnly));
        var http = await RunAsync(ClaudeSdkRunner.TransportHttp, StreamResponder(startOnly));

        Assert.Equal(25, sdk.Events.Last().InputTokens);

        // The hand-written transport reads usage only from the delta event,
        // so it counts no input here: the gap D8 closes.
        Assert.Equal(0, http.Events.Last().InputTokens);
    }

    [Theory]
    [InlineData(400, "invalid_request_error", "This model does not support the effort parameter.")]
    [InlineData(429, "rate_limit_error", "Number of request tokens has exceeded your per-minute rate limit.")]
    [InlineData(529, "overloaded_error", "Overloaded")]
    public async Task T2_AnApiErrorLeftAfterRetries_FailsTheTurnWithStatusMessageAndRequestId(int status, string type, string message)
    {
        var requestId = $"req_fixture{status}";
        var body = $"{{\"type\":\"error\",\"error\":{{\"type\":\"{type}\",\"message\":\"{message}\"}},\"request_id\":\"{requestId}\"}}";

        var run = await RunAsync(
            ClaudeSdkRunner.TransportSdk,
            _ => Json((HttpStatusCode)status, body, requestId),
            Context with { ReasoningEffort = "low" });

        Assert.Equal(new[] { AgentEventKind.Started, AgentEventKind.Failed }, run.Events.Select(e => e.Kind));
        var failed = run.Events.Last();
        Assert.StartsWith($"Anthropic {status}: ", failed.Error);
        Assert.Contains(message, failed.Error);
        Assert.Contains(requestId, failed.Error);
        Assert.Single(run.Requests);
    }

    [Fact]
    public async Task T2_ARateLimitThatClears_IsRetriedByTheSdk_AndTheTurnFinishes()
    {
        const string Body = "{\"type\":\"error\",\"error\":{\"type\":\"rate_limit_error\",\"message\":\"slow down\"},\"request_id\":\"req_retry\"}";
        var stream = StreamResponder();
        var calls = 0;

        var run = await RunAsync(
            ClaudeSdkRunner.TransportSdk,
            request =>
            {
                if (Interlocked.Increment(ref calls) > 1)
                {
                    return stream(request);
                }

                var limited = Json(HttpStatusCode.TooManyRequests, Body, "req_retry");
                limited.Headers.Add("retry-after", "0");
                return limited;
            },
            maxRetries: 1);

        Assert.Equal(2, run.Requests.Count);
        Assert.Equal(AgentEventKind.Finished, run.Events.Last().Kind);
    }

    [Fact]
    public async Task T2_ADroppedConnection_FailsTheTurnAsAConnectionFailure()
    {
        var run = await RunAsync(
            ClaudeSdkRunner.TransportSdk,
            _ => throw new HttpRequestException("The response ended prematurely."));

        Assert.Equal(new[] { AgentEventKind.Started, AgentEventKind.Failed }, run.Events.Select(e => e.Kind));
        Assert.StartsWith("Anthropic connection failed: ", run.Events.Last().Error);
    }

    [Fact]
    public async Task T2_AnErrorEventMidStream_FailsTheTurn_AndKeepsTheTextAndTokensSoFar()
    {
        const string Sse =
            "event: message_start\n"
            + "data: {\"type\":\"message_start\",\"message\":{\"id\":\"msg_fixture02\",\"type\":\"message\",\"role\":\"assistant\",\"content\":[],\"model\":\"claude-opus-4-7\",\"stop_reason\":null,\"stop_sequence\":null,\"usage\":{\"input_tokens\":25,\"output_tokens\":1}}}\n\n"
            + "event: content_block_start\n"
            + "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"text\",\"text\":\"\"}}\n\n"
            + "event: content_block_delta\n"
            + "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"text_delta\",\"text\":\"Hello\"}}\n\n"
            + "event: error\n"
            + "data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded mid-stream\"}}\n\n";

        var run = await RunAsync(ClaudeSdkRunner.TransportSdk, SseResponder(Sse));

        Assert.Equal(new[] { AgentEventKind.Started, AgentEventKind.Token, AgentEventKind.Failed }, run.Events.Select(e => e.Kind));
        Assert.Equal("Hello", run.Events[1].Text);
        var failed = run.Events.Last();
        Assert.Contains("Overloaded mid-stream", failed.Error);
        Assert.Equal(25, failed.InputTokens);
    }

    // ── Ledger: what a direct invocation records ─────────────────────────

    [Fact]
    public void Ledger_TakesTheRunnersCost_WhenTheRunnerReportsOne()
    {
        // The runner priced cache tokens too; the crew's stored $15 / $75
        // would have priced 25 input and 15 output only.
        var cost = Forge.Api.Endpoints.AgentsEndpoints.LedgerCost(0.00875m, 25, 15, 15m, 75m);

        Assert.Equal(0.00875m, cost);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0.0)]
    public void Ledger_FallsBackToTheCrewPrice_WhenTheRunnerReportsNoCost(double? runnerCost)
    {
        var cost = Forge.Api.Endpoints.AgentsEndpoints.LedgerCost((decimal?)runnerCost, 1_000_000, 200_000, 15m, 75m);

        Assert.Equal(15m + 15m, cost);
    }

    [Theory]
    [InlineData(null, null, "claude", "sdk", AgentBackend.Claude, AgentInvokeMode.Sdk)]
    [InlineData(null, null, "claude", "cli", AgentBackend.Claude, AgentInvokeMode.Cli)]
    [InlineData("claude", "sdk", "copilot", "cli", AgentBackend.Claude, AgentInvokeMode.Sdk)]
    [InlineData("copilot", null, "claude", "sdk", AgentBackend.Copilot, AgentInvokeMode.Sdk)]
    [InlineData(null, null, null, null, AgentBackend.Copilot, AgentInvokeMode.Sdk)]
    public void DirectInvocation_RunsOnTheAgentsRuntime_ThenTheCrews_ThenCopilotSdk(
        string? agentBackend,
        string? agentMode,
        string? crewBackend,
        string? crewMode,
        AgentBackend backend,
        AgentInvokeMode mode)
    {
        Assert.Equal(
            (backend, mode),
            Forge.Api.Endpoints.AgentsEndpoints.ResolveRuntime(agentBackend, agentMode, crewBackend, crewMode));
    }

    // ── T4: what goes on the wire ─────────────────────────────────────────

    [Fact]
    public async Task T4_SdkTransport_SendsTheConfiguredKeyToTheConfiguredEndpoint_WithApiVersion20261021AndNoBetaHeader()
    {
        var run = await RunAsync(ClaudeSdkRunner.TransportSdk, StreamResponder(), Context with { ReasoningEffort = "xhigh" });

        var request = Assert.Single(run.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal($"{BaseUrl}/v1/messages", request.Uri.GetLeftPart(UriPartial.Path));
        // The 13.x SDK sends the API key as a bearer token, not x-api-key.
        Assert.Equal($"Bearer {ApiKey}", request.Header("Authorization"));
        Assert.Null(request.Header("x-api-key"));
        Assert.Equal("2026-10-21", request.Header("anthropic-version"));
        Assert.Null(request.Header("anthropic-beta"));

        using var body = JsonDocument.Parse(request.Body);
        Assert.True(body.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("xhigh", body.RootElement.GetProperty("output_config").GetProperty("effort").GetString());
    }

    [Fact]
    public async Task T4_HttpTransport_StillSendsItsOwnVersionAndBetaHeader()
    {
        var run = await RunAsync(ClaudeSdkRunner.TransportHttp, StreamResponder());

        var request = Assert.Single(run.Requests);
        Assert.Equal("2023-06-01", request.Header("anthropic-version"));
        Assert.Equal("prompt-caching-2024-07-31", request.Header("anthropic-beta"));
    }

    // ── helpers ───────────────────────────────────────────────────────────

    private static JsonElement Body(Anthropic.Models.Messages.MessageCreateParams parameters)
        => JsonDocument.Parse(JsonSerializer.Serialize(parameters.RawBodyData)).RootElement;

    private static Func<HttpRequestMessage, HttpResponseMessage> StreamResponder(Func<string, string>? edit = null)
    {
        var sse = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-messages-stream.sse"));
        return SseResponder(edit is null ? sse : edit(sse));
    }

    private static Func<HttpRequestMessage, HttpResponseMessage> SseResponder(string sse)
    {
        return _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
            response.Headers.Add("request-id", "req_fixture200");
            return response;
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body, string requestId)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        response.Headers.Add("request-id", requestId);
        return response;
    }

    private static async Task<Run> RunAsync(
        string transport,
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        AgentContext? context = null,
        int maxRetries = 0)
    {
        var handler = new RecordingHandler(respond);
        var options = Options.Create(new AgentRunnerOptions
        {
            AnthropicApiKey = ApiKey,
            AnthropicBaseUrl = BaseUrl,
            ClaudeSdkTransport = transport,
            MaxRetries = maxRetries,
        });
        var dispatcher = new AgentRunnerDispatcher(
            new HandlerHttpFactory(handler),
            new OneModelRegistry(Opus),
            options,
            copilotServer: null!,
            authServices: Array.Empty<Forge.Api.Auth.IAuthService>(),
            copilotPool: new CopilotSessionPool(NullLogger<CopilotSessionPool>.Instance),
            log: NullLogger<AgentRunnerDispatcher>.Instance);

        var invocation = await dispatcher.StartAsync(
            taskId: string.Empty,
            agentId: "agent-claude",
            prompt: "Say hello.",
            context: context ?? Context,
            ct: CancellationToken.None);
        var events = new List<AgentEvent>();
        await foreach (var e in invocation.Events)
        {
            events.Add(e);
        }

        return new Run(events, handler.Requests);
    }

    private sealed record Run(IReadOnlyList<AgentEvent> Events, IReadOnlyList<CapturedRequest> Requests);

    private sealed record CapturedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string Body)
    {
        public string? Header(string name) => this.Headers.TryGetValue(name, out var value) ? value : null;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> respond;

        public RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => this.respond = respond;

        public List<CapturedRequest> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var headers = request.Headers
                .Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
                .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            this.Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, headers, body));
            return this.respond(request);
        }
    }

    private sealed class HandlerHttpFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler handler;

        public HandlerHttpFactory(HttpMessageHandler handler) => this.handler = handler;

        public HttpClient CreateClient(string name) => new(this.handler, disposeHandler: false);
    }

    private sealed class OneModelRegistry : IModelRegistry
    {
        public OneModelRegistry(ModelInfo model) => this.All = new[] { model };

        public IReadOnlyList<ModelInfo> All { get; }

        public string SeedFilePath => string.Empty;

        public bool CatalogEnriched => false;

        public IReadOnlyCollection<string> LiveCatalogIds => Array.Empty<string>();

        public void RecordLiveCatalog(IReadOnlyCollection<string> liveModelIds)
        {
        }

        public string? ValidateAssignable(string? modelId) => null;

        public ModelInfo? Find(string id)
            => this.All.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        public void ApplyCatalogOverlay(
            IReadOnlyDictionary<string, ModelCatalogOverlay> overlay,
            IReadOnlyList<ModelInfo>? discoveredModels = null,
            IReadOnlyDictionary<string, string>? statusOverrides = null)
        {
        }
    }
}