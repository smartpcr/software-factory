// -----------------------------------------------------------------------
// <copyright file="SwarmEndpoints.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Endpoints;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Swarm;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// <c>GET /api/swarm/activity?window=day|week|month|year|all&amp;product=a,b&amp;repo=x,y</c> —
/// the swarm page's data: which agents and crews are working right now and on
/// which stage, story, repo and product, and what every agent did in the window
/// (time on task, tokens, cost, scores and a generated rubric). Work is only
/// counted when it resolves to a product the operator can read.
/// </summary>
public static class SwarmEndpoints
{
    public static WebApplication MapSwarmEndpoints(this WebApplication app)
    {
        app.MapGet("/api/swarm/activity", GetActivity)
            .WithTags("Swarm")
            .WithName("GetSwarmActivity");
        return app;
    }

    private static async Task<IResult> GetActivity(
        string? window, string? product, string? repo, ControlDbContext control, ProductFanout fanout, CancellationToken ct)
    {
        var win = string.IsNullOrWhiteSpace(window) ? "week" : window.Trim().ToLowerInvariant();
        if (!SwarmActivityBuilder.Windows.Contains(win))
        {
            return Results.Problem(statusCode: 400, title: "swarm.bad-window", detail: $"window must be one of {string.Join(", ", SwarmActivityBuilder.Windows)}.");
        }

        var now = DateTimeOffset.UtcNow;
        var agents = await control.Agents.AsNoTracking().OrderBy(a => a.Sort).ToListAsync(ct);
        var crewNames = (await control.Crews.AsNoTracking().Select(c => new { c.Id, c.Name }).ToListAsync(ct))
            .ToDictionary(c => c.Id, c => c.Name, StringComparer.OrdinalIgnoreCase);
        var products = await control.Products.AsNoTracking().Select(p => new { p.Id, p.Slug, p.Name }).ToListAsync(ct);
        var productBySlug = products.ToDictionary(p => p.Slug, StringComparer.OrdinalIgnoreCase);
        var claims = await control.AgentClaims.AsNoTracking().ToListAsync(ct);
        var usage = await control.AgentUsage.AsNoTracking().ToListAsync(ct);

        var perProduct = await fanout.CollectAsync(
            async (_, db, slug, c) => new ProductSlice(
                slug,
                await db.Deliverables.AsNoTracking().ToListAsync(c),
                await db.Workstreams.AsNoTracking().Select(w => new Stage(w.Id, w.Name, w.RepoId, w.StorySpawnId)).ToListAsync(c),
                await db.StorySpawns.AsNoTracking().Select(s => new Spawn(s.Id, s.StoryId, s.StoryTitle, s.RepoId)).ToListAsync(c),
                await db.WorkItems.AsNoTracking().Select(w => new Item(w.Id, w.Title, w.RepoId)).ToListAsync(c)),
            ct);

        var cmp = StringComparer.OrdinalIgnoreCase;
        var stages = new Dictionary<string, (Stage Row, string Slug)>(cmp);
        var spawns = new Dictionary<string, (Spawn Row, string Slug)>(cmp);
        var items = new Dictionary<string, (Item Row, string Slug)>(cmp);
        var deliverables = new List<SwarmDeliverable>();
        foreach (var slice in perProduct.Values)
        {
            var productId = productBySlug.TryGetValue(slice.Slug, out var p) ? p.Id : slice.Slug;
            slice.Stages.ForEach(s => stages.TryAdd(s.Id, (s, slice.Slug)));
            slice.Spawns.ForEach(s => spawns.TryAdd(s.Id, (s, slice.Slug)));
            slice.Items.ForEach(i => items.TryAdd(i.Id, (i, slice.Slug)));
            deliverables.AddRange(slice.Deliverables.Select(d => new SwarmDeliverable(d, productId)));
        }

        SwarmContext Make(string kind, string title, Spawn? spawn, string? workstreamId, string? repoId, string slug)
        {
            var prod = productBySlug.TryGetValue(slug, out var p) ? p : new { Id = slug, Slug = slug, Name = slug };
            return new SwarmContext(kind, title, spawn?.StoryId, spawn?.StoryTitle, workstreamId, repoId ?? spawn?.RepoId, prod.Id, prod.Name);
        }

        SwarmContext? Resolve(string id)
        {
            // plan-doc:{spawnId}:{document}.md — the planner writing one of the story's plan documents.
            if (id.StartsWith("plan-doc:", StringComparison.Ordinal))
            {
                var rest = id["plan-doc:".Length..];
                var colon = rest.LastIndexOf(':');
                var spawnId = colon > 0 ? rest[..colon] : rest;
                return spawns.TryGetValue(spawnId, out var sp)
                    ? Make("plan-doc", colon > 0 ? rest[(colon + 1)..] : "plan", sp.Row, null, null, sp.Slug)
                    : null;
            }

            if (stages.TryGetValue(id, out var st))
            {
                var spawn = st.Row.StorySpawnId is { } sid && spawns.TryGetValue(sid, out var s) ? s.Row : null;
                return Make("stage", st.Row.Name, spawn, st.Row.Id, st.Row.RepoId, st.Slug);
            }

            return items.TryGetValue(id, out var it) ? Make("work-item", it.Row.Title, null, null, it.Row.RepoId, it.Slug) : null;
        }

        var productFilter = Split(product);
        var repoFilter = Split(repo);
        bool InScope(SwarmContext c) =>
            (productFilter.Count == 0 || productFilter.Contains(c.ProductId))
            && (repoFilter.Count == 0 || (c.RepoId is not null && repoFilter.Contains(c.RepoId)));

        var snapshot = SwarmActivityBuilder.Build(new SwarmInputs(
            now, win, agents, crewNames, claims, usage, deliverables, Resolve, InScope));
        return Results.Ok(snapshot);
    }

    private static HashSet<string> Split(string? csv) =>
        (csv ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    private sealed record Stage(string Id, string Name, string? RepoId, string? StorySpawnId);

    private sealed record Spawn(string Id, string StoryId, string StoryTitle, string? RepoId);

    private sealed record Item(string Id, string Title, string? RepoId);

    private sealed record ProductSlice(string Slug, List<DeliverableRow> Deliverables, List<Stage> Stages, List<Spawn> Spawns, List<Item> Items);
}