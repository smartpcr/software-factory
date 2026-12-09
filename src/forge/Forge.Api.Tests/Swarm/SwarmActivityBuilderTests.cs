// -----------------------------------------------------------------------
// <copyright file="SwarmActivityBuilderTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests.Swarm;

using System;
using System.Collections.Generic;
using System.Linq;
using Forge.Api.Persistence;
using Forge.Api.Services.Swarm;
using Xunit;

/// <summary>
/// The swarm page's snapshot: work in progress with its story/repo/product,
/// per-agent time, tokens and cost for a window, and the generated rubric.
/// </summary>
public sealed class SwarmActivityBuilderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);

    private static readonly Dictionary<string, SwarmContext> Contexts = new()
    {
        ["ws-a"] = new("stage", "Stage A", "harness:S1", "Story one", "ws-a", "opa", "harness", "harness"),
        ["ws-b"] = new("stage", "Stage B", "harness:S1", "Story one", "ws-b", "agent-plugin", "harness", "harness"),
        ["ws-hidden"] = new("stage", "Other product", "hci:X", "X", "ws-hidden", "os-context", "hci", "hci"),
    };

    [Fact]
    public void Work_in_progress_shows_its_crew_story_and_spend_since_it_was_claimed()
    {
        var snap = Build(
            "week",
            claims: new[]
            {
                Claim("G1", "ws-a", "generator", Now.AddMinutes(-30)),
                Claim("E1", "ws-a", "evaluator", Now.AddMinutes(-29)),
                Claim("G1", "ws-b", "generator", Now.AddHours(-5), Now.AddHours(-4)),
            },
            usage: new[]
            {
                Usage("G1", "ws-a", Now.AddMinutes(-20), 1000, 100, 2.0m),
                Usage("E1", "ws-a", Now.AddMinutes(-10), 500, 50, 0.5m),
                Usage("G1", "ws-a", Now.AddHours(-3), 9000, 900, 9.0m), // an earlier attempt, before this claim
            },
            rows: new[] { Row(1, "ws-a", "G1", "E1", 1, 70, "iterate", Now.AddMinutes(-5)) });

        var work = Assert.Single(snap.Active);
        Assert.Equal("ws-a", work.WorkItemId);
        Assert.Equal("Story one", work.Context.StoryTitle);
        Assert.Equal("opa", work.Context.RepoId);
        Assert.Equal(new[] { "G1", "E1" }, work.Agents.Select(a => a.AgentId));
        Assert.Equal("Engineering", work.Agents[0].CrewName);
        Assert.Equal(1500, work.InputTokens);
        Assert.Equal(2.5, work.CostUsd);
        Assert.Equal(70, work.LastScore);
        Assert.Equal(1, work.Iter);
        Assert.Equal(new[] { "ws-a" }, snap.Agents.Single(a => a.AgentId == "G1").CurrentWorkItemIds);
    }

    [Fact]
    public void Work_outside_the_operators_products_or_the_filter_is_not_counted()
    {
        var claims = new[] { Claim("G1", "ws-hidden", "generator", Now.AddMinutes(-5)), Claim("G1", "ws-b", "generator", Now.AddHours(-2), Now.AddHours(-1)) };
        var usage = new[] { Usage("G1", "ws-hidden", Now.AddMinutes(-4), 10, 1, 4m), Usage("G1", "ws-b", Now.AddHours(-2), 10, 1, 1m), Usage("G1", "test", Now, 10, 1, 7m) };

        var hiddenUnreadable = Build("day", claims, usage, Array.Empty<DeliverableRow>(), resolve: id => id == "ws-hidden" ? null : Contexts.GetValueOrDefault(id));
        Assert.Empty(hiddenUnreadable.Active);
        Assert.Equal(1.0, hiddenUnreadable.Spend24hUsd);
        Assert.Equal(new[] { "harness" }, hiddenUnreadable.Agents.Single(a => a.AgentId == "G1").Products);

        var repoFiltered = Build("day", claims, usage, Array.Empty<DeliverableRow>(), inScope: c => c.RepoId == "os-context");
        Assert.Equal("ws-hidden", Assert.Single(repoFiltered.Active).WorkItemId);
        Assert.Equal(4.0, repoFiltered.Spend24hUsd);
    }

    [Fact]
    public void A_window_counts_only_the_time_and_spend_inside_it()
    {
        var snap = Build(
            "day",
            claims: new[]
            {
                Claim("G1", "ws-a", "generator", Now.AddHours(-30), Now.AddHours(-20)), // 4 h inside the day
                Claim("G1", "ws-b", "generator", Now.AddDays(-3), Now.AddDays(-2)), // outside
            },
            usage: new[] { Usage("G1", "ws-a", Now.AddHours(-21), 100, 10, 1m), Usage("G1", "ws-a", Now.AddHours(-26), 100, 10, 5m) },
            rows: Array.Empty<DeliverableRow>());

        var g1 = snap.Agents.Single(a => a.AgentId == "G1");
        Assert.Equal(1, g1.Runs);
        Assert.Equal(4 * 3600, g1.ActiveSeconds);
        Assert.Equal(1.0, g1.CostUsd);
        Assert.Equal(1, g1.Invocations);
        Assert.Equal(Now.AddHours(-20), g1.LastActiveAt);
    }

    [Fact]
    public void The_rubric_grades_generators_on_their_work_and_evaluators_on_the_lift_their_reviews_give()
    {
        var rows = new[]
        {
            Row(1, "ws-a", "G1", "E1", 1, 40, "iterate", Now.AddHours(-6)),
            Row(2, "ws-a", "G1", "E1", 2, 60, "iterate", Now.AddHours(-5)),
            Row(3, "ws-a", "G1", "E1", 3, 95, "pass", Now.AddHours(-4)),
            Row(4, "ws-b", "G1", "E1", 1, 92, "pass", Now.AddHours(-3)),
        };
        var snap = Build("week", Array.Empty<AgentClaimRow>(), Array.Empty<AgentUsageRow>(), rows);

        var gen = snap.Agents.Single(a => a.AgentId == "G1");
        Assert.Equal("generator", gen.Rubric.Basis);
        Assert.Equal(93.5, gen.AvgScore);
        Assert.Equal(1.0, gen.PassRate);
        var quality = gen.Rubric.Parts.Single(p => p.Key == "quality");
        Assert.Equal(94, quality.Score);
        Assert.Equal(100, gen.Rubric.Parts.Single(p => p.Key == "delivery").Score);
        Assert.Equal(85, gen.Rubric.Parts.Single(p => p.Key == "convergence").Score); // passed after 2 iterations on average
        Assert.NotNull(gen.Rubric.Score);

        var eval = snap.Agents.Single(a => a.AgentId == "E1");
        Assert.Equal("evaluator", eval.Rubric.Basis);
        var lift = eval.Rubric.Parts.Single(p => p.Key == "feedback");
        Assert.Equal(100, lift.Score); // +20 then +35 on the iterations after its reviews
        Assert.Equal(SwarmRubric.Grade(eval.Rubric.Score!.Value), eval.Rubric.Grade);
    }

    [Fact]
    public void Too_few_scored_iterations_leave_the_agent_ungraded()
    {
        var snap = Build("week", Array.Empty<AgentClaimRow>(), Array.Empty<AgentUsageRow>(), new[] { Row(1, "ws-a", "G1", "E1", 1, 99, "pass", Now.AddHours(-1)) });

        var gen = snap.Agents.Single(a => a.AgentId == "G1");
        Assert.Null(gen.Rubric.Score);
        Assert.Equal("insufficient-data", gen.Rubric.Basis);
        Assert.Contains(gen.Rubric.Parts, p => p.Key == "quality" && p.Score == 99);
    }

    [Theory]
    [InlineData(95, "A")]
    [InlineData(80, "B")]
    [InlineData(79, "C")]
    [InlineData(60, "D")]
    [InlineData(10, "F")]
    public void Grades_follow_ten_point_bands(int score, string grade) => Assert.Equal(grade, SwarmRubric.Grade(score));

    private static SwarmActivitySnapshot Build(
        string window,
        IReadOnlyList<AgentClaimRow> claims,
        IReadOnlyList<AgentUsageRow> usage,
        IReadOnlyList<DeliverableRow> rows,
        Func<string, SwarmContext?>? resolve = null,
        Func<SwarmContext, bool>? inScope = null)
    {
        var agents = new List<AgentRow>
        {
            new() { Id = "G1", Name = "Gen One", Role = "eng", CrewId = "crew-eng", State = "working" },
            new() { Id = "E1", Name = "Eval One", Role = "qa", CrewId = "crew-qa", State = "working" },
        };
        var crews = new Dictionary<string, string> { ["crew-eng"] = "Engineering", ["crew-qa"] = "QA" };
        return SwarmActivityBuilder.Build(new SwarmInputs(
            Now, window, agents, crews, claims, usage,
            rows.Select(r => new SwarmDeliverable(r, "harness")).ToList(),
            resolve ?? (id => Contexts.GetValueOrDefault(id)),
            inScope ?? (_ => true)));
    }

    private static AgentClaimRow Claim(string agent, string workItem, string role, DateTimeOffset at, DateTimeOffset? released = null) =>
        new() { AgentId = agent, WorkItemId = workItem, Role = role, ClaimedAt = at, ReleasedAt = released };

    private static AgentUsageRow Usage(string agent, string task, DateTimeOffset at, long input, long output, decimal cost) =>
        new() { AgentId = agent, CrewId = "crew", TaskId = task, Model = "m", InputTokens = input, OutputTokens = output, CostUsd = cost, StartedAt = at, EndedAt = at, Status = "finished", CostCategory = "generator" };

    private static DeliverableRow Row(long id, string workItem, string gen, string eval, int iter, int score, string verdict, DateTimeOffset at) =>
        new() { Id = id, WorkItemId = workItem, CrewId = "crew-eng", GeneratorAgentId = gen, EvaluatorAgentId = eval, Iter = iter, Score = score, Verdict = verdict, CreatedAt = at, GenCostUsd = 1m, EvalCostUsd = 0.2m };
}