// -----------------------------------------------------------------------
// <copyright file="SwarmActivity.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Swarm;

using System;
using System.Collections.Generic;
using System.Linq;
using Forge.Api.Persistence;

/// <summary>What an agent run was for: a plan stage, a plan document or a work item, and where it belongs.</summary>
public sealed record SwarmContext(
    string Kind,
    string Title,
    string? StoryId,
    string? StoryTitle,
    string? WorkstreamId,
    string? RepoId,
    string ProductId,
    string ProductName);

/// <summary>One agent holding a piece of work right now.</summary>
public sealed record SwarmActiveAgent(string AgentId, string Name, string Role, string? CrewId, string? CrewName, DateTimeOffset ClaimedAt);

/// <summary>A piece of work in progress and the crew working it (usually a generator and an evaluator).</summary>
public sealed record SwarmActiveWork(
    string WorkItemId,
    SwarmContext Context,
    IReadOnlyList<SwarmActiveAgent> Agents,
    DateTimeOffset Since,
    long InputTokens,
    long OutputTokens,
    double CostUsd,
    int? Iter,
    int? LastScore,
    string? LastVerdict);

/// <summary>One rubric dimension: its weight, its 0-100 score (null when the window has no evidence for it) and how it was measured.</summary>
public sealed record SwarmRubricPart(string Key, string Label, string Side, double Weight, int? Score, string Detail);

/// <summary>An agent's generated performance rubric for the window.</summary>
public sealed record SwarmRubricResult(int? Score, string Grade, string Basis, IReadOnlyList<SwarmRubricPart> Parts);

/// <summary>What one agent did during the window.</summary>
public sealed record SwarmAgentStats(
    string AgentId,
    string Name,
    string Role,
    string? CrewId,
    string? CrewName,
    string State,
    int Runs,
    int WorkItems,
    int Stories,
    IReadOnlyList<string> Products,
    double ActiveSeconds,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    double CostUsd,
    int Invocations,
    int Iterations,
    double? AvgScore,
    double? PassRate,
    SwarmRubricResult Rubric,
    DateTimeOffset? LastActiveAt,
    IReadOnlyList<string> CurrentWorkItemIds);

/// <summary>The swarm page payload: who is working on what now, and what each agent did in the window.</summary>
public sealed record SwarmActivitySnapshot(
    string Window,
    DateTimeOffset? Since,
    DateTimeOffset GeneratedAt,
    double Spend24hUsd,
    IReadOnlyList<SwarmActiveWork> Active,
    IReadOnlyList<SwarmAgentStats> Agents);

/// <summary>A deliverable (one scored iteration) and the product database it came from.</summary>
public sealed record SwarmDeliverable(DeliverableRow Row, string ProductId);

/// <summary>Everything the snapshot is computed from. Loading is the endpoint's job; this keeps the math testable.</summary>
public sealed record SwarmInputs(
    DateTimeOffset Now,
    string Window,
    IReadOnlyList<AgentRow> Agents,
    IReadOnlyDictionary<string, string> CrewNames,
    IReadOnlyList<AgentClaimRow> Claims,
    IReadOnlyList<AgentUsageRow> Usage,
    IReadOnlyList<SwarmDeliverable> Deliverables,
    Func<string, SwarmContext?> Resolve,
    Func<SwarmContext, bool> InScope);

/// <summary>Builds <see cref="SwarmActivitySnapshot"/> from claims, usage and deliverables.</summary>
public static class SwarmActivityBuilder
{
    public static readonly IReadOnlyList<string> Windows = new[] { "day", "week", "month", "year", "all" };

    /// <summary>Start of the window, or null for all time.</summary>
    public static DateTimeOffset? SinceFor(string window, DateTimeOffset now) => window switch
    {
        "day" => now.AddDays(-1),
        "week" => now.AddDays(-7),
        "month" => now.AddMonths(-1),
        "year" => now.AddYears(-1),
        _ => null,
    };

    public static SwarmActivitySnapshot Build(SwarmInputs input)
    {
        var now = input.Now;
        var since = SinceFor(input.Window, now);
        var cmp = StringComparer.OrdinalIgnoreCase;
        var contexts = new Dictionary<string, SwarmContext?>(cmp);
        SwarmContext? Ctx(string id)
        {
            if (!contexts.TryGetValue(id, out var c))
            {
                c = input.Resolve(id);
                if (c is not null && !input.InScope(c))
                {
                    c = null;
                }

                contexts[id] = c;
            }

            return c;
        }

        var agentById = input.Agents.ToDictionary(a => a.Id, cmp);
        string? CrewName(string? crewId) => crewId is not null && input.CrewNames.TryGetValue(crewId, out var n) ? n : null;

        // Only work this operator may see and that sits inside the product/repo filter counts.
        var claims = input.Claims.Where(c => Ctx(c.WorkItemId) is not null).ToList();
        var usage = input.Usage.Where(u => Ctx(u.TaskId) is not null).ToList();
        var deliverables = input.Deliverables.Where(d => Ctx(d.Row.WorkItemId) is not null).ToList();

        var spend24h = usage.Where(u => u.StartedAt >= now.AddDays(-1)).Sum(u => (double)u.CostUsd);

        var latestByWorkItem = deliverables
            .GroupBy(d => d.Row.WorkItemId, cmp)
            .ToDictionary(g => g.Key, g => g.OrderBy(d => d.Row.CreatedAt).ThenBy(d => d.Row.Id).Last().Row, cmp);

        var open = claims.Where(c => c.ReleasedAt is null).ToList();
        var active = open
            .GroupBy(c => c.WorkItemId, cmp)
            .Select(g =>
            {
                var from = g.Min(c => c.ClaimedAt);
                var spent = usage.Where(u => cmp.Equals(u.TaskId, g.Key) && u.StartedAt >= from).ToList();
                latestByWorkItem.TryGetValue(g.Key, out var last);
                var crew = g.OrderBy(c => c.Role == "generator" ? 0 : 1).ThenBy(c => c.ClaimedAt)
                    .Select(c =>
                    {
                        agentById.TryGetValue(c.AgentId, out var a);
                        return new SwarmActiveAgent(c.AgentId, a?.Name ?? c.AgentId, c.Role, a?.CrewId, CrewName(a?.CrewId), c.ClaimedAt);
                    })
                    .ToList();
                return new SwarmActiveWork(
                    g.Key, Ctx(g.Key)!, crew, from,
                    spent.Sum(u => u.InputTokens), spent.Sum(u => u.OutputTokens), Math.Round(spent.Sum(u => (double)u.CostUsd), 4),
                    last?.Iter, last?.Score, last?.Verdict);
            })
            .OrderBy(w => w.Since)
            .ToList();

        bool InWindow(DateTimeOffset at) => since is null || at >= since;
        var windowClaims = claims.Where(c => since is null || (c.ReleasedAt ?? now) > since).ToList();
        var windowUsage = usage.Where(u => InWindow(u.StartedAt)).ToList();
        var allRows = deliverables.Select(d => d.Row).ToList();
        var windowRows = allRows.Where(r => InWindow(r.CreatedAt)).ToList();
        var rubricRows = SwarmRubric.Prepare(allRows, windowRows);

        var stats = new List<SwarmAgentStats>();
        foreach (var agent in input.Agents)
        {
            var mine = windowClaims.Where(c => cmp.Equals(c.AgentId, agent.Id)).ToList();
            var spent = windowUsage.Where(u => cmp.Equals(u.AgentId, agent.Id)).ToList();
            var asGen = windowRows.Where(r => cmp.Equals(r.GeneratorAgentId, agent.Id)).ToList();
            var activeSeconds = mine.Sum(c =>
            {
                var start = since is { } s && c.ClaimedAt < s ? s : c.ClaimedAt;
                var end = c.ReleasedAt ?? now;
                return Math.Max(0, (end - start).TotalSeconds);
            });
            var touched = mine.Select(c => c.WorkItemId).Concat(spent.Select(u => u.TaskId)).Distinct(cmp).ToList();
            var touchedCtx = touched.Select(Ctx).Where(c => c is not null).Select(c => c!).ToList();
            var finals = rubricRows.Finals.Where(r => cmp.Equals(r.GeneratorAgentId, agent.Id)).ToList();
            var decided = finals.Where(SwarmRubric.IsDecided).ToList();
            var last = new[]
            {
                mine.Count > 0 ? mine.Max(c => c.ReleasedAt ?? now) : (DateTimeOffset?)null,
                spent.Count > 0 ? spent.Max(u => u.EndedAt ?? u.StartedAt) : null,
            }.Where(t => t is not null).DefaultIfEmpty(null).Max();

            stats.Add(new SwarmAgentStats(
                agent.Id,
                agent.Name,
                agent.Role,
                agent.CrewId,
                CrewName(agent.CrewId),
                agent.State,
                mine.Count,
                touched.Count,
                touchedCtx.Select(c => c.StoryId).Where(s => s is not null).Distinct(cmp).Count(),
                touchedCtx.Select(c => c.ProductName).Distinct(cmp).OrderBy(n => n, cmp).ToList(),
                Math.Round(activeSeconds),
                spent.Sum(u => u.InputTokens),
                spent.Sum(u => u.OutputTokens),
                spent.Sum(u => u.CacheReadTokens ?? 0),
                Math.Round(spent.Sum(u => (double)u.CostUsd), 4),
                spent.Count,
                asGen.Count + windowRows.Count(r => cmp.Equals(r.EvaluatorAgentId, agent.Id)),
                finals.Count > 0 ? Math.Round(finals.Average(r => r.Score), 1) : null,
                decided.Count > 0 ? Math.Round((double)decided.Count(SwarmRubric.IsPass) / decided.Count, 3) : null,
                SwarmRubric.Score(agent.Id, rubricRows),
                last,
                open.Where(c => cmp.Equals(c.AgentId, agent.Id)).Select(c => c.WorkItemId).Distinct(cmp).ToList()));
        }

        return new SwarmActivitySnapshot(input.Window, since, now, Math.Round(spend24h, 2), active, stats);
    }
}