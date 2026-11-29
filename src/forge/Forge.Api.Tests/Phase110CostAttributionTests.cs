// -----------------------------------------------------------------------
// <copyright file="Phase110CostAttributionTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Realtime;
using Forge.Api.Services;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Phase 110 — the cost ledger records which model and provider (agent
/// backend) ran each invocation, so the cost view can break spend down by
/// them. Covers the write path (deliverable loop → <c>agent_usage</c>), the
/// provider normalisation, and the additive migration on a legacy DB.
/// </summary>
public class Phase110CostAttributionTests
{
    private const string Fence = "```";

    [Fact]
    public async Task Loop_Records_Model_And_Provider_Per_Side()
    {
        using var factory = new ForgeWebApplicationFactory();
        using (factory.CreateClient())
        {
            // Boot + migrations.
        }

        using (var seed = factory.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<ProductDbContext>();
            db.WorkItems.Add(new WorkItemRow
            {
                Id = "wi-p110",
                Type = "step",
                Track = "design",
                State = "active",
                Title = "P110",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        using var scope = factory.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var loop = new DeliverableLoop(
            control,
            scope.ServiceProvider.GetRequiredService<ProductDbContext>(),
            scope.ServiceProvider.GetService<TaskChannel>());

        var result = await loop.RunAsync(
            new DeliverableLoopRequest(
                "wi-p110", "gen-crew", "G1", "E1",
                Generator: (_, _, _) => Task.FromResult(new GeneratorRunOutput("out", 0.10m, Model: "claude-opus-5.5", Provider: "Copilot")),
                Evaluator: (_, _, _) => Task.FromResult(new EvaluatorRunOutput(Fence + "json\n{ \"score\": 95 }\n" + Fence, 0.05m, Model: "gpt-6.1-sol", Provider: "copilot")),
                MaxTaskBudgetUsd: null,
                EvaluatorCrewId: "eval-crew"),
            CancellationToken.None);
        Assert.Equal("pass", result.FinalVerdict);

        var usage = await control.AgentUsage.AsNoTracking().Where(u => u.TaskId == "wi-p110").ToListAsync();
        Assert.Single(usage, u => u.CostCategory == "generator" && u.Model == "claude-opus-5.5" && u.Provider == "copilot");
        Assert.Single(usage, u => u.CostCategory == "evaluator" && u.Model == "gpt-6.1-sol" && u.Provider == "copilot");
    }

    [Theory]
    [InlineData("claude-opus-5.5", "Copilot", "copilot")]
    [InlineData("claude-opus-5.5", "claude", "claude")]
    [InlineData("local-stub", "Copilot", "local")]
    [InlineData("claude-opus-5.5", null, "")]
    public void Provider_Is_Lowercased_Backend_And_Local_For_Stub(string model, string? backend, string expected)
    {
        Assert.Equal(expected, AgentUsageProvider.Normalize(model, backend));
    }

    [Fact]
    public async Task Migration_Adds_Provider_To_Legacy_Table_And_Is_Idempotent()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using (var create = conn.CreateCommand())
        {
            create.CommandText = "CREATE TABLE agent_usage (Id INTEGER PRIMARY KEY, Model TEXT NOT NULL); INSERT INTO agent_usage (Model) VALUES ('');";
            await create.ExecuteNonQueryAsync();
        }

        await using var control = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(conn).Options);
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);

        await Phase110Migration.ApplyAsync(control, db);
        await Phase110Migration.ApplyAsync(control, db);

        await using var read = conn.CreateCommand();
        read.CommandText = "SELECT Provider FROM agent_usage";
        Assert.Equal(string.Empty, await read.ExecuteScalarAsync());
    }

    [Fact]
    public async Task Migration_Skips_When_Table_Missing()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();
        await using var control = new ControlDbContext(new DbContextOptionsBuilder<ControlDbContext>().UseSqlite(conn).Options);
        await using var db = new ProductDbContext(new DbContextOptionsBuilder<ProductDbContext>().UseSqlite(conn).Options);

        await Phase110Migration.ApplyAsync(control, db);

        await using var probe = conn.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name = 'agent_usage'";
        Assert.Equal(0L, await probe.ExecuteScalarAsync());
    }
}
