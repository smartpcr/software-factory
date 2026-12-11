// -----------------------------------------------------------------------
// <copyright file="CopilotTurnAbortAndCostTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Agents;
using Forge.Api.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>
/// Two Copilot SDK fixes from the DSH-M4 Stage 9.2 run on 2026-12-05.
/// A turn still running when its invocation ends (the 39-minute budget) is
/// aborted, so the next iteration's prompt reaches the model. The turn's
/// estimated cost prices the prompt cache at its own rate and keeps the cache
/// counts when the turn fails or times out.
/// </summary>
public sealed class CopilotTurnAbortAndCostTests
{
    private static readonly ModelInfo Opus = new("claude-opus-5.5", "copilot", "claude-5", "Claude Opus 5.5", 1_000_000, 15m, 75m, true, true, "live");

    private static readonly ModelInfo Gpt = new("gpt-6.1-sol", "copilot", "gpt-6", "GPT-6.1", 400_000, 10m, 40m, true, true, "live");

    [Fact]
    public async Task AbortUnfinishedTurn_CallsAbort()
    {
        var calls = 0;

        await AgentRunnerDispatcher.AbortUnfinishedTurnAsync(
            _ =>
            {
                calls++;
                return Task.CompletedTask;
            },
            TimeSpan.FromSeconds(5),
            NullLogger.Instance);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task AbortUnfinishedTurn_SwallowsAFailedAbort()
    {
        await AgentRunnerDispatcher.AbortUnfinishedTurnAsync(
            _ => throw new InvalidOperationException("session gone"),
            TimeSpan.FromSeconds(5),
            NullLogger.Instance);
    }

    [Fact]
    public async Task AbortUnfinishedTurn_GivesUpAtTheLimit_WhenAbortHangs()
    {
        var hang = new TaskCompletionSource();
        var watch = Stopwatch.StartNew();

        await AgentRunnerDispatcher.AbortUnfinishedTurnAsync(
            _ => hang.Task,
            TimeSpan.FromMilliseconds(200),
            NullLogger.Instance);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"took {watch.Elapsed}");
    }

    [Fact]
    public void Cost_PricesCacheReadsAndWritesAtTheirOwnRate()
    {
        // Iteration 2 of DSH-M4 Stage 9.2: Copilot's input count includes the
        // cached prompt. Uncached 122 at $15, cache write 436,719 at 1.25x,
        // cache read 6,495,843 at 0.1x, output 74,509 at $75. Priced as if
        // every input token were full price, it was recorded as $109.578435.
        var cost = AgentRunnerDispatcher.ComputeCost(Opus, 6_932_684, 74_509, cacheReadTokens: 6_495_843, cacheWriteTokens: 436_719);

        Assert.Equal(23.522251m, cost);
    }

    [Fact]
    public void Cost_WithNoCache_IsInputPlusOutput()
    {
        Assert.Equal(0.000405m, AgentRunnerDispatcher.ComputeCost(Opus with { InputPricePerMTok = 5m, OutputPricePerMTok = 25m }, 51, 6, 0, 0));
    }

    [Fact]
    public void Cost_CacheWritesAreFullPrice_ForNonClaudeModels()
    {
        // 100,000 uncached at $10 + 300,000 written at $10 + 600,000 read at $1.
        Assert.Equal(4.6m, AgentRunnerDispatcher.ComputeCost(Gpt, 1_000_000, 0, cacheReadTokens: 600_000, cacheWriteTokens: 300_000));
    }

    [Fact]
    public void Cost_NeverGoesBelowTheCachePart_WhenCountsDisagree()
    {
        // Cache counts larger than the input count: no negative uncached part.
        Assert.Equal(0.15m, AgentRunnerDispatcher.ComputeCost(Opus, 50_000, 0, cacheReadTokens: 100_000, cacheWriteTokens: 0));
    }

    [Fact]
    public void TimedOutTurn_KeepsItsCacheCounts_AndPricesThem()
    {
        var evt = NewDispatcher().BuildFailedWithUsage(
            error: "Copilot SDK hard timeout: exceeded 39m budget",
            accumulatedInputTokens: 6_932_684,
            accumulatedOutputTokens: 74_509,
            accumulatedCostUsd: null,
            promptCharCount: 1_000,
            outputCharCount: 1_000,
            modelName: "claude-opus-5.5",
            sessionId: "session-1",
            cacheReadTokens: 6_495_843,
            cacheWriteTokens: 436_719,
            reasoningTokens: 20_581,
            conversationTokens: 115_669);

        Assert.Equal(AgentEventKind.Failed, evt.Kind);
        Assert.Equal(6_932_684, evt.InputTokens);
        Assert.Equal(6_495_843, evt.CacheReadTokens);
        Assert.Equal(436_719, evt.CacheWriteTokens);
        Assert.Equal(20_581, evt.ReasoningTokens);
        Assert.Equal(115_669, evt.ConversationTokens);
        Assert.Equal("session-1", evt.SessionId);
        Assert.Equal(23.522251m, evt.CostUsd);
    }

    [Fact]
    public void FailedTurnWithNoUsage_DropsCacheCounts_AndEstimatesFromCharacters()
    {
        var evt = NewDispatcher().BuildFailedWithUsage(
            error: "Copilot transport silent",
            accumulatedInputTokens: 0,
            accumulatedOutputTokens: 0,
            accumulatedCostUsd: null,
            promptCharCount: 4_000,
            outputCharCount: 800,
            modelName: "claude-opus-5.5",
            cacheReadTokens: 900,
            cacheWriteTokens: 100);

        Assert.Equal(1_000, evt.InputTokens);
        Assert.Equal(200, evt.OutputTokens);
        Assert.Null(evt.CacheReadTokens);
        Assert.Null(evt.CacheWriteTokens);
        Assert.Equal(0.03m, evt.CostUsd);
    }

    [Fact]
    public void RefusedCall_WhereTheModelNeverRan_CostsNothing()
    {
        // The runtime's prompt-budget refusal: a 1.1M-character prompt never sent.
        var evt = NewDispatcher().BuildFailedWithUsage(
            error: "Copilot session error: Execution failed: Request exceeds the model's prompt budget after reserving output (282843 tokens; limit 200000).",
            accumulatedInputTokens: 0,
            accumulatedOutputTokens: 0,
            accumulatedCostUsd: null,
            promptCharCount: 1_131_372,
            outputCharCount: 0,
            modelName: "claude-opus-5.5",
            sessionId: "session-2",
            estimateWithoutUsage: false);

        Assert.Equal(AgentEventKind.Failed, evt.Kind);
        Assert.Equal(0, evt.InputTokens);
        Assert.Equal(0, evt.OutputTokens);
        Assert.Equal(0m, evt.CostUsd);
        Assert.Equal("session-2", evt.SessionId);
    }

    [Fact]
    public void RefusedCall_StillReportsUsageTheProviderSent()
    {
        var evt = NewDispatcher().BuildFailedWithUsage(
            error: "Copilot session error: Execution failed: 400 bad request",
            accumulatedInputTokens: 2_000,
            accumulatedOutputTokens: 100,
            accumulatedCostUsd: null,
            promptCharCount: 8_000,
            outputCharCount: 0,
            modelName: "claude-opus-5.5",
            estimateWithoutUsage: false);

        Assert.Equal(2_000, evt.InputTokens);
        Assert.Equal(100, evt.OutputTokens);
        Assert.Equal(0.0375m, evt.CostUsd);
    }

    private static AgentRunnerDispatcher NewDispatcher() => new(
        new NoHttp(),
        new Models(Opus, Gpt),
        Options.Create(new AgentRunnerOptions()),
        copilotServer: null!,
        authServices: Array.Empty<Forge.Api.Auth.IAuthService>(),
        copilotPool: new CopilotSessionPool(NullLogger<CopilotSessionPool>.Instance),
        log: NullLogger<AgentRunnerDispatcher>.Instance);

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("No HTTP in these tests.");
    }

    private sealed class Models : IModelRegistry
    {
        public Models(params ModelInfo[] models) => this.All = models;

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