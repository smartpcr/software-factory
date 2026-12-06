// -----------------------------------------------------------------------
// <copyright file="CrewReasoningEffortTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Agents;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Phase 113 — a crew sets the reasoning effort its generator and evaluator
/// run with (Crews → Pair). These tests pin the columns on an existing
/// database, that each role's runs carry the crew's effort, that a
/// workstream override still wins, and that the Runtime card's "default"
/// shows the crew's effort.
/// </summary>
public sealed class CrewReasoningEffortTests
{
    private const string CrewId = "crew-eng";

    [Fact]
    public async Task Migration113_AddsBothEffortColumnsToAnExistingCrewsTable_AndIsIdempotent()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var control = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(conn).Options);
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);

        // No crews table yet (a fresh DB gets the columns from the EF model): nothing to do.
        await Phase113Migration.ApplyAsync(control, db);

        await Exec(conn, "CREATE TABLE crews (Id TEXT NOT NULL PRIMARY KEY, Model TEXT NOT NULL)");
        await Phase113Migration.ApplyAsync(control, db);
        await Phase113Migration.ApplyAsync(control, db);

        var columns = await Columns(conn, "crews");
        Assert.Contains("GeneratorEffort", columns);
        Assert.Contains("EvaluatorEffort", columns);
    }

    [Fact]
    public async Task Migration112_AddsTheDefaultEffortColumn_ToATableCreatedBeforeIt()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var control = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(conn).Options);
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        await Exec(conn, "CREATE TABLE workstream_agent_overrides (Id TEXT NOT NULL PRIMARY KEY, WorkstreamId TEXT NOT NULL, Role TEXT NOT NULL)");

        await Phase112Migration.ApplyAsync(control, db);
        await Phase112Migration.ApplyAsync(control, db);

        Assert.Contains("DefaultReasoningEffort", await Columns(conn, "workstream_agent_overrides"));
    }

    [Theory]
    [InlineData(false, "high")]
    [InlineData(true, "low")]
    public async Task EachRoleRuns_AtTheCrewsEffortForThatRole(bool evaluator, string expected)
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var (control, db) = await SeedAsync(conn, generatorEffort: "high", evaluatorEffort: "low");
        var crew = await control.Crews.AsNoTracking().FirstAsync(c => c.Id == CrewId);

        var (_, context, _, _) = await CrewStoryArtifactStrategy.ResolveAgentRunConfigAsync(
            control, db, crew, useEvaluatorRole: evaluator, workspace: "C:/wt", budget: null, CancellationToken.None);

        Assert.Equal(expected, context.ReasoningEffort);
        Assert.Equal(evaluator ? "gpt-6.1-sol" : "claude-opus-5.5", context.Model);
    }

    [Fact]
    public async Task WithoutACrewEffort_TheRunKeepsTheModelsDefault()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var (control, db) = await SeedAsync(conn, generatorEffort: null, evaluatorEffort: " ");
        var crew = await control.Crews.AsNoTracking().FirstAsync(c => c.Id == CrewId);

        var (_, gen, _, _) = await CrewStoryArtifactStrategy.ResolveAgentRunConfigAsync(
            control, db, crew, useEvaluatorRole: false, workspace: "C:/wt", budget: null, CancellationToken.None);
        var (_, eval, _, _) = await CrewStoryArtifactStrategy.ResolveAgentRunConfigAsync(
            control, db, crew, useEvaluatorRole: true, workspace: "C:/wt", budget: null, CancellationToken.None);

        Assert.Null(gen.ReasoningEffort);
        Assert.Null(eval.ReasoningEffort);
    }

    [Fact]
    public void AWorkstreamOverride_WinsOverTheCrewsEffort_AndNoOverrideKeepsIt()
    {
        var crewDefault = new AgentContext(
            CrewId: CrewId, Model: "claude-opus-5.5", SoulMd: string.Empty, WorktreePath: "C:/wt",
            AllowedTools: Array.Empty<string>(), ReasoningEffort: "high");
        var row = new WorkstreamAgentOverrideRow { WorkstreamId = "ws", Role = WorkstreamAgentOverrides.GeneratorRole, DefaultBackend = "copilot" };

        Assert.Equal("high", WorkstreamAgentOverrides.Apply(crewDefault, "copilot", "sdk", row).Context.ReasoningEffort);

        row.ReasoningEffort = "low";
        Assert.Equal("low", WorkstreamAgentOverrides.Apply(crewDefault, "copilot", "sdk", row).Context.ReasoningEffort);
    }

    [Fact]
    public async Task TheRuntimeCardsDefault_IsTheCrewsEffort()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        var services = new ServiceCollection().AddDbContext<ProductDbContext>(o => o.UseSqlite(conn)).BuildServiceProvider();
        var scopeFactory = services.GetRequiredService<IServiceScopeFactory>();
        using (var scope = scopeFactory.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ProductDbContext>().Database.EnsureCreatedAsync();
        }

        var gen = new AgentContext(
            CrewId: CrewId, Model: "claude-opus-5.5", SoulMd: string.Empty, WorktreePath: "C:/wt",
            AllowedTools: Array.Empty<string>(), ReasoningEffort: "xhigh");
        await WorkstreamAgentOverrides.RecordDefaultsAsync(
            scopeFactory, "ws", "YL3", gen, "copilot", "sdk", "BH", gen with { Model = "gpt-6.1-sol", ReasoningEffort = null }, null, CancellationToken.None);

        var rows = await WorkstreamAgentOverrides.LoadAsync(scopeFactory, "ws", CancellationToken.None);
        Assert.Equal("xhigh", rows.Single(r => r.Role == WorkstreamAgentOverrides.GeneratorRole).DefaultReasoningEffort);
        Assert.Null(rows.Single(r => r.Role == WorkstreamAgentOverrides.EvaluatorRole).DefaultReasoningEffort);
    }

    private static async Task<(ControlDbContext Control, ProductDbContext Db)> SeedAsync(
        SqliteConnection conn, string? generatorEffort, string? evaluatorEffort)
    {
        var control = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(conn).Options);
        await control.Database.EnsureCreatedAsync();
        var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);
        control.Crews.Add(new CrewRow
        {
            Id = CrewId,
            Name = "Engineering",
            Lead = "YL3",
            Model = "claude-opus-5.5",
            EvaluatorModel = "gpt-6.1-sol",
            DefaultGeneratorAgentId = "YL3",
            DefaultEvaluatorAgentId = "BH",
            GeneratorEffort = generatorEffort,
            EvaluatorEffort = evaluatorEffort,
        });
        control.Agents.Add(new AgentRow { Id = "YL3", Name = "Ye Lei", Role = "eng", CrewId = CrewId, Sort = 0 });
        control.Agents.Add(new AgentRow { Id = "BH", Name = "Bei Hai", Role = "eng", CrewId = CrewId, Sort = 1 });
        await control.SaveChangesAsync();
        return (control, db);
    }

    private static async Task Exec(SqliteConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string[]> Columns(SqliteConnection conn, string table)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT name FROM pragma_table_info('{table}')";
        await using var reader = await cmd.ExecuteReaderAsync();
        var names = new System.Collections.Generic.List<string>();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names.ToArray();
    }
}