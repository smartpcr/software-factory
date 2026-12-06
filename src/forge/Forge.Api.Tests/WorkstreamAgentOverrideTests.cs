// -----------------------------------------------------------------------
// <copyright file="WorkstreamAgentOverrideTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Agents;
using Forge.Api.Contracts;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Operator tab — the operator picks the provider, model and reasoning effort
/// a workstream's generator and evaluator run with, or keeps the crew's
/// defaults. These tests pin how an override is applied to a turn, the
/// different-models rule, what the endpoint refuses to save, the table, and
/// how the chosen effort reaches each runner.
/// </summary>
public sealed class WorkstreamAgentOverrideTests
{
    private const string Ws = "ws-harness-7.3";

    private static readonly AgentContext GenDefaults = new(
        CrewId: "crew-day",
        Model: "claude-opus-5.5",
        SoulMd: string.Empty,
        WorktreePath: "C:/wt",
        AllowedTools: Array.Empty<string>(),
        Backend: AgentBackend.Copilot,
        InvokeMode: AgentInvokeMode.Sdk);

    private static readonly AgentContext EvalDefaults = GenDefaults with { Model = "gpt-6-sol", IsEvaluator = true };

    private static WorkstreamAgentOverrideRow Row(string role, string? backend = null, string? model = null, string? effort = null) => new()
    {
        WorkstreamId = Ws,
        Role = role,
        Backend = backend,
        Model = model,
        ReasoningEffort = effort,
        DefaultBackend = "copilot",
        DefaultModel = role == WorkstreamAgentOverrides.GeneratorRole ? GenDefaults.Model : EvalDefaults.Model,
        DefaultInvokeMode = "sdk",
    };

    private static WorkstreamAgentOverrides.ResolvedPair Resolve(params WorkstreamAgentOverrideRow[] rows) =>
        WorkstreamAgentOverrides.Resolve(GenDefaults, "copilot", "sdk", EvalDefaults, "copilot", "sdk", rows);

    [Fact]
    public void NoOverride_KeepsTheCrewDefaults()
    {
        var pair = Resolve(Row(WorkstreamAgentOverrides.GeneratorRole));

        Assert.Same(GenDefaults, pair.Generator.Context);
        Assert.False(pair.Generator.Overridden);
        Assert.False(pair.Generator.RuntimeSwitched);
        Assert.Same(EvalDefaults, pair.Evaluator!.Context);
        Assert.Null(pair.Rejection);
    }

    [Fact]
    public void ModelAndEffort_OnTheSameProvider_KeepTheInvokeModeAndTheMemory()
    {
        var pair = Resolve(Row(WorkstreamAgentOverrides.GeneratorRole, model: "claude-sonnet-5.5", effort: "high"));

        var gen = pair.Generator;
        Assert.True(gen.Overridden);
        Assert.False(gen.RuntimeSwitched);
        Assert.Equal("claude-sonnet-5.5", gen.Context.Model);
        Assert.Equal("high", gen.Context.ReasoningEffort);
        Assert.Equal(AgentBackend.Copilot, gen.Context.Backend);
        Assert.Equal(AgentInvokeMode.Sdk, gen.Context.InvokeMode);
        Assert.Equal("copilot", gen.BackendStr);
        Assert.Equal("C:/wt", gen.Context.WorktreePath);
        Assert.NotEqual(WorkstreamAgentOverrides.Apply(GenDefaults, "copilot", "sdk", null).Signature, gen.Signature);
    }

    [Fact]
    public void EffortAlone_RunsTheDefaultModelAtThatEffort()
    {
        var pair = Resolve(Row(WorkstreamAgentOverrides.EvaluatorRole, effort: "xhigh"));

        Assert.Equal("gpt-6-sol", pair.Evaluator!.Context.Model);
        Assert.Equal("xhigh", pair.Evaluator.Context.ReasoningEffort);
        Assert.True(pair.Evaluator.Context.IsEvaluator);
    }

    [Fact]
    public void SwitchingToClaude_RunsTheClaudeCli_AndPausesTheDefaultProvidersMemory()
    {
        var pair = Resolve(Row(WorkstreamAgentOverrides.GeneratorRole, backend: "claude", model: "claude-opus-4-7"));

        var gen = pair.Generator;
        Assert.Equal(AgentBackend.Claude, gen.Context.Backend);
        Assert.Equal(AgentInvokeMode.Cli, gen.Context.InvokeMode);
        Assert.Equal("claude", gen.BackendStr);
        Assert.Equal("cli", gen.InvokeStr);
        Assert.True(gen.RuntimeSwitched);
    }

    [Fact]
    public void AProviderSwitchWithoutAModel_IsIgnored_BecauseTheDefaultModelBelongsToTheDefaultProvider()
    {
        var gen = Resolve(Row(WorkstreamAgentOverrides.GeneratorRole, backend: "claude", effort: "low")).Generator;

        Assert.Equal(AgentBackend.Copilot, gen.Context.Backend);
        Assert.Equal(GenDefaults.Model, gen.Context.Model);
        Assert.Equal("low", gen.Context.ReasoningEffort);
        Assert.False(gen.RuntimeSwitched);
    }

    [Fact]
    public void AnEvaluatorModelEqualToTheGenerators_IsDropped_WithTheReason()
    {
        var pair = Resolve(Row(WorkstreamAgentOverrides.EvaluatorRole, model: "CLAUDE-OPUS-5.5", effort: "high"));

        Assert.Equal("gpt-6-sol", pair.Evaluator!.Context.Model);
        Assert.Null(pair.Evaluator.Context.ReasoningEffort);
        Assert.False(pair.Evaluator.Overridden);
        Assert.Contains("Evaluator override ignored", pair.Rejection);
    }

    [Fact]
    public void AGeneratorModelEqualToTheEvaluatorsDefault_DropsTheGeneratorOverride()
    {
        var pair = Resolve(Row(WorkstreamAgentOverrides.GeneratorRole, model: "gpt-6-sol"));

        Assert.Equal(GenDefaults.Model, pair.Generator.Context.Model);
        Assert.False(pair.Generator.Overridden);
        Assert.Contains("Generator override ignored", pair.Rejection);
    }

    [Fact]
    public void WithoutAnEvaluator_OnlyTheGeneratorResolves()
    {
        var pair = WorkstreamAgentOverrides.Resolve(
            GenDefaults, "copilot", "sdk", null, string.Empty, string.Empty,
            new[] { Row(WorkstreamAgentOverrides.EvaluatorRole, model: "claude-opus-5.5") });

        Assert.Null(pair.Evaluator);
        Assert.Null(pair.Rejection);
    }

    [Theory]
    [InlineData("openai", null, null, "Unknown provider")]
    [InlineData(null, null, "extreme", "Unknown reasoning effort")]
    [InlineData("claude", null, "high", "Choose a model for provider 'claude'")]
    [InlineData(null, "no-such-model", null, "not in the Forge model catalog")]
    [InlineData(null, "claude-opus-4-7", null, "served by 'anthropic', not by provider 'copilot'")]
    [InlineData("claude", "claude-sonnet-5.5", null, "served by 'copilot', not by provider 'claude'")]
    [InlineData(null, "retired-model", null, "retired")]
    [InlineData(null, "gpt-6-sol", null, "must run on different models")]
    public void Validate_RefusesWhatTheLoopCouldNotRun(string? backend, string? model, string? effort, string expected)
    {
        var refusal = WorkstreamAgentOverrides.Validate(
            backend, model, effort,
            Row(WorkstreamAgentOverrides.GeneratorRole),
            Row(WorkstreamAgentOverrides.EvaluatorRole),
            Registry());

        Assert.NotNull(refusal);
        Assert.Contains(expected, refusal);
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData(null, "claude-sonnet-5.5", "max")]
    [InlineData("copilot", null, "low")]
    [InlineData("claude", "claude-opus-4-7", "high")]
    public void Validate_AcceptsRunnableChoices(string? backend, string? model, string? effort)
    {
        var refusal = WorkstreamAgentOverrides.Validate(
            backend, model, effort,
            Row(WorkstreamAgentOverrides.GeneratorRole),
            Row(WorkstreamAgentOverrides.EvaluatorRole),
            Registry());

        Assert.Null(refusal);
    }

    [Fact]
    public void Validate_ComparesAgainstTheOtherRolesOverride_NotOnlyItsDefault()
    {
        var refusal = WorkstreamAgentOverrides.Validate(
            null, "claude-sonnet-5.5", null,
            Row(WorkstreamAgentOverrides.GeneratorRole),
            Row(WorkstreamAgentOverrides.EvaluatorRole, model: "claude-sonnet-5.5"),
            Registry());

        Assert.Contains("must run on different models", refusal);
    }

    [Fact]
    public async Task Migration112_IsIdempotent_AndKeepsOneRowPerWorkstreamRole()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var control = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(conn).Options);
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);

        await Phase112Migration.ApplyAsync(control, db);
        await Phase112Migration.ApplyAsync(control, db);

        db.WorkstreamAgentOverrides.Add(Row(WorkstreamAgentOverrides.GeneratorRole, model: "claude-sonnet-5.5"));
        db.WorkstreamAgentOverrides.Add(Row(WorkstreamAgentOverrides.EvaluatorRole, effort: "high"));
        await db.SaveChangesAsync();
        Assert.Equal(2, await db.WorkstreamAgentOverrides.CountAsync(r => r.WorkstreamId == Ws));

        db.WorkstreamAgentOverrides.Add(Row(WorkstreamAgentOverrides.GeneratorRole));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task RecordDefaults_UpdatesTheDefaults_AndKeepsTheOperatorsOverride()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var services = new ServiceCollection()
            .AddDbContext<ProductDbContext>(o => o.UseSqlite(conn))
            .BuildServiceProvider();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            await db.Database.EnsureCreatedAsync();
            db.WorkstreamAgentOverrides.Add(new WorkstreamAgentOverrideRow
            {
                WorkstreamId = Ws,
                Role = WorkstreamAgentOverrides.GeneratorRole,
                Model = "claude-sonnet-5.5",
                ReasoningEffort = "high",
            });
            await db.SaveChangesAsync();
        }

        await WorkstreamAgentOverrides.RecordDefaultsAsync(
            scopeFactory, Ws, "AB2", GenDefaults, "Copilot", "Sdk", "Q7", EvalDefaults, null, CancellationToken.None);

        var rows = await WorkstreamAgentOverrides.LoadAsync(scopeFactory, Ws, CancellationToken.None);
        var gen = rows.Single(r => r.Role == WorkstreamAgentOverrides.GeneratorRole);
        Assert.Equal("claude-sonnet-5.5", gen.Model);
        Assert.Equal("high", gen.ReasoningEffort);
        Assert.Equal("copilot", gen.DefaultBackend);
        Assert.Equal("sdk", gen.DefaultInvokeMode);
        Assert.Equal(GenDefaults.Model, gen.DefaultModel);
        Assert.Equal("AB2", gen.DefaultAgentId);
        Assert.NotNull(gen.DefaultsRecordedAt);
        var eval = rows.Single(r => r.Role == WorkstreamAgentOverrides.EvaluatorRole);
        Assert.Equal("gpt-6-sol", eval.DefaultModel);
        Assert.Equal("Q7", eval.DefaultAgentId);
        Assert.Null(eval.Model);
    }

    [Fact]
    public void CopilotSdk_PrefersTheChosenEffort_OverTheEffortTheModelIdEncodes()
    {
        var context = GenDefaults with { Model = "claude-opus-4.7-xhigh", ReasoningEffort = "low" };

        var (session, resume, _, _) = AgentRunnerDispatcher.CreateCopilotSessionConfigs(context, "gh-token");

        Assert.Equal("low", session.ReasoningEffort);
        Assert.Equal("low", resume.ReasoningEffort);

        var (suffixOnly, _, _, _) = AgentRunnerDispatcher.CreateCopilotSessionConfigs(
            GenDefaults with { Model = "claude-opus-4.7-xhigh" }, "gh-token");
        Assert.Equal("xhigh", suffixOnly.ReasoningEffort);
    }

    [Fact]
    public void ClaudeCli_PassesTheChosenEffort_AndNothingWithoutOne()
    {
        var withEffort = new ProcessStartInfo();
        AgentRunnerDispatcher.AddClaudeCliEffort(withEffort, GenDefaults with { ReasoningEffort = "max" });
        Assert.Equal(new[] { "--effort", "max" }, withEffort.ArgumentList);

        var without = new ProcessStartInfo();
        AgentRunnerDispatcher.AddClaudeCliEffort(without, GenDefaults);
        Assert.Empty(without.ArgumentList);
    }

    [Fact]
    public void ClaudeSdk_SendsTheChosenEffortAsOutputConfig_AndNothingWithoutOne()
    {
        var with = AgentRunnerDispatcher.WithClaudeEffort(
            new System.Text.Json.Nodes.JsonObject { ["model"] = "claude-opus-4-7" }, GenDefaults with { ReasoningEffort = "xhigh" });
        Assert.Equal("{\"model\":\"claude-opus-4-7\",\"output_config\":{\"effort\":\"xhigh\"}}", with.ToJsonString());

        var without = AgentRunnerDispatcher.WithClaudeEffort(
            new System.Text.Json.Nodes.JsonObject { ["model"] = "claude-opus-4-7" }, GenDefaults);
        Assert.False(without.ContainsKey("output_config"));
    }

    private static InlineRegistry Registry() => new(
        Model("claude-opus-5.5", "copilot"),
        Model("claude-sonnet-5.5", "copilot"),
        Model("gpt-6-sol", "copilot"),
        Model("claude-opus-4-7", "anthropic"),
        Model("retired-model", "copilot", "retired"));

    private static ModelInfo Model(string id, string vendor, string status = "live") =>
        new(id, vendor, "family", id, 200_000, 1m, 1m, true, true, status);

    private sealed class InlineRegistry : IModelRegistry
    {
        private readonly List<ModelInfo> models;

        public InlineRegistry(params ModelInfo[] models) => this.models = models.ToList();

        public IReadOnlyList<ModelInfo> All => this.models;

        public string SeedFilePath => string.Empty;

        public bool CatalogEnriched => false;

        public IReadOnlyCollection<string> LiveCatalogIds => Array.Empty<string>();

        public ModelInfo? Find(string id)
            => this.models.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

        public void ApplyCatalogOverlay(
            IReadOnlyDictionary<string, ModelCatalogOverlay> overlay,
            IReadOnlyList<ModelInfo>? discoveredModels = null,
            IReadOnlyDictionary<string, string>? statusOverrides = null)
        {
        }

        public void RecordLiveCatalog(IReadOnlyCollection<string> liveModelIds)
        {
        }

        public string? ValidateAssignable(string? modelId)
        {
            var model = modelId is null ? null : this.Find(modelId);
            return model is not null && model.Status != "live" ? $"Model '{modelId}' is '{model.Status}'." : null;
        }
    }
}