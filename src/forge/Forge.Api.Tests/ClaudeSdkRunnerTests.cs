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

    [Fact]
    public async Task T3_AnEffortTheModelRejects_FailsTheTurnWithAnthropicsStatusMessageAndRequestId()
    {
        const string Error = "{\"type\":\"error\",\"error\":{\"type\":\"invalid_request_error\",\"message\":\"This model does not support the effort parameter.\"},\"request_id\":\"req_fixture400\"}";
        var run = await RunAsync(
            ClaudeSdkRunner.TransportSdk,
            _ => Json(HttpStatusCode.BadRequest, Error, "req_fixture400"),
            Context with { ReasoningEffort = "low" });

        Assert.Equal(new[] { AgentEventKind.Started, AgentEventKind.Failed }, run.Events.Select(e => e.Kind));
        var failed = run.Events.Last();
        Assert.StartsWith("Anthropic 400: ", failed.Error);
        Assert.Contains("does not support the effort parameter", failed.Error);
        Assert.Contains("req_fixture400", failed.Error);
        Assert.Single(run.Requests);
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

    private static Func<HttpRequestMessage, HttpResponseMessage> StreamResponder()
    {
        var sse = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "claude-messages-stream.sse"));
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
        AgentContext? context = null)
    {
        var handler = new RecordingHandler(respond);
        var options = Options.Create(new AgentRunnerOptions
        {
            AnthropicApiKey = ApiKey,
            AnthropicBaseUrl = BaseUrl,
            ClaudeSdkTransport = transport,
            MaxRetries = 0,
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