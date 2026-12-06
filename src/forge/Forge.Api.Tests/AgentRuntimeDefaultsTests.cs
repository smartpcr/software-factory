// -----------------------------------------------------------------------
// <copyright file="AgentRuntimeDefaultsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Agents;
using Forge.Api.Configuration;
using Forge.Api.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>
/// Moving the Claude SDK runtime onto Anthropic's C# SDK must not change
/// which runtime Forge picks: every agent pair runs on Copilot unless an
/// operator opts an agent into Claude, and the Claude CLI runtime still runs
/// <c>claude --print</c> as before. These pin both.
/// </summary>
public sealed class AgentRuntimeDefaultsTests : IDisposable
{
    private readonly string dir = Path.Combine(Path.GetTempPath(), $"forge-runtime-defaults-{Guid.NewGuid():N}");

    public AgentRuntimeDefaultsTests() => Directory.CreateDirectory(this.dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(this.dir, recursive: true);
        }
        catch (IOException)
        {
            // The fake CLI's console host can hold the folder briefly.
        }
    }

    [Fact]
    public void ANewAgentContextAndTheRunnerDefaults_AreCopilotSdk()
    {
        var options = new AgentRunnerOptions();
        var context = new AgentContext("crew", "claude-opus-5.5", string.Empty, string.Empty, Array.Empty<string>());

        Assert.Equal(AgentBackend.Copilot, options.DefaultBackend);
        Assert.Equal(AgentInvokeMode.Sdk, options.DefaultInvokeMode);
        Assert.Equal(AgentBackend.Copilot, context.Backend);
        Assert.Equal(AgentInvokeMode.Sdk, context.InvokeMode);
    }

    [Fact]
    public void ADirectInvocationWithNothingSet_RunsOnCopilotSdk()
    {
        Assert.Equal(
            (AgentBackend.Copilot, AgentInvokeMode.Sdk),
            Forge.Api.Endpoints.AgentsEndpoints.ResolveRuntime(null, null, null, null));
        Assert.Equal(
            (AgentBackend.Copilot, AgentInvokeMode.Sdk),
            Forge.Api.Endpoints.AgentsEndpoints.ResolveRuntime(null, null, "copilot", "sdk"));
    }

    [Fact]
    public void TheShippedBackendPolicy_PinsCrewsToCopilot_AndAllowsOnlyCopilot()
    {
        // The real Forge.Api/appsettings.json, copied next to the tests.
        var config = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "ChatFixtures", "appsettings.json"), optional: false)
            .Build();

        var policy = ForgeBackendPolicy.FromConfiguration(config);

        Assert.Equal("copilot", policy.Canonical);
        Assert.Equal("sdk", policy.CanonicalInvokeMode);
        Assert.Equal(new[] { "copilot" }, policy.AllowedBackends);

        // With no policy configured at all, the fallback is copilot-only too.
        var fallback = ForgeBackendPolicy.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.Equal("copilot", fallback.Canonical);
        Assert.Equal(new[] { "copilot" }, fallback.AllowedBackends);
    }

    [Fact]
    public async Task TheClaudeCliRuntime_StillRunsClaudePrint_WithModelAndEffort_AndStreamsItsAnswer()
    {
        // A stand-in for the claude CLI: records its arguments and stdin,
        // then answers on stdout like `claude --print` does.
        var cli = Path.Combine(this.dir, "claude.cmd");
        File.WriteAllText(cli, string.Join("\r\n",
            "@echo off",
            "echo %* > \"%~dp0args.txt\"",
            "more > \"%~dp0stdin.txt\"",
            "echo ok from fake claude"));

        var options = Options.Create(new AgentRunnerOptions { ClaudeCliPath = cli });
        var dispatcher = new AgentRunnerDispatcher(
            new NoHttp(),
            new OneModel(new ModelInfo("claude-opus-4-7", "anthropic", "claude-4", "Opus", 1_000_000, 5m, 25m, true, true, "live")),
            options,
            copilotServer: null!,
            authServices: Array.Empty<Forge.Api.Auth.IAuthService>(),
            copilotPool: new CopilotSessionPool(NullLogger<CopilotSessionPool>.Instance),
            log: NullLogger<AgentRunnerDispatcher>.Instance);
        var context = new AgentContext(
            "crew", "claude-opus-4-7", "You are the engineer.", string.Empty, Array.Empty<string>(),
            Backend: AgentBackend.Claude, InvokeMode: AgentInvokeMode.Cli, ReasoningEffort: "high");

        var invocation = await dispatcher.StartAsync(string.Empty, "agent-cli", "Say ok.", context, CancellationToken.None);
        var events = new List<AgentEvent>();
        await foreach (var e in invocation.Events)
        {
            events.Add(e);
        }

        Assert.Equal(AgentEventKind.Started, events.First().Kind);
        Assert.Equal(AgentEventKind.Finished, events.Last().Kind);
        Assert.Contains("ok from fake claude", string.Concat(events.Where(e => e.Kind == AgentEventKind.Token).Select(e => e.Text)));

        var args = File.ReadAllText(Path.Combine(this.dir, "args.txt"));
        Assert.Contains("--print", args);
        Assert.Contains("--model claude-opus-4-7", args);
        Assert.Contains("--effort high", args);
        var stdin = File.ReadAllText(Path.Combine(this.dir, "stdin.txt"));
        Assert.Contains("You are the engineer.", stdin);
        Assert.Contains("Say ok.", stdin);
    }

    private sealed class NoHttp : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("The CLI runtime must not make HTTP calls.");
    }

    private sealed class OneModel : IModelRegistry
    {
        public OneModel(ModelInfo model) => this.All = new[] { model };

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