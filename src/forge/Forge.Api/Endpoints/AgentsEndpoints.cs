// -----------------------------------------------------------------------
// <copyright file="AgentsEndpoints.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Endpoints;

using Forge.Api.Agents;
using Forge.Api.Auth;
using Forge.Api.Persistence;
using Forge.Api.Realtime;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Phase 11.7 — start and observe agent invocations. Events fan out to two
/// destinations: the SignalR group <c>agent.{agentId}</c> for live UI streams,
/// and the <c>agent_usage</c> cost ledger on completion.
/// </summary>
public static class AgentsEndpoints
{
    public static WebApplication MapAgentsEndpoints(this WebApplication app)
    {
        var grp = app.MapGroup("/api/agents").WithTags("Agents");
        grp.MapGet("/", ListAgents).WithName("ListAgents");
        grp.MapPost("/", CreateAgent).WithName("CreateAgent");
        grp.MapGet("/{agentId}", GetAgent).WithName("GetAgent");
        grp.MapPatch("/{agentId}", PatchAgent).WithName("PatchAgent");
        grp.MapDelete("/{agentId}", DeleteAgent).WithName("DeleteAgent");
        grp.MapPost("/{agentId}/invocations", StartInvocation).WithName("StartAgentInvocation");
        grp.MapGet("/{agentId}/invocations", ListInvocations).WithName("ListAgentInvocations");
        grp.MapPost("/{agentId}/invocations/{invocationId}/cancel", CancelInvocation).WithName("CancelAgentInvocation");
        grp.MapPost("/{agentId}/pause", Pause).WithName("PauseAgent");
        grp.MapPost("/{agentId}/resume", Resume).WithName("ResumeAgent");
        grp.MapGet("/{agentId}/state", GetState).WithName("GetAgentState");
        // Phase 11.3 — soul.md.
        grp.MapGet("/{agentId}/soul", GetSoul).WithName("GetAgentSoul");
        grp.MapPut("/{agentId}/soul", PutSoul).WithName("PutAgentSoul");
        // Phase 11.8 — reassign + history.
        grp.MapPost("/{agentId}/reassign", Reassign).WithName("ReassignAgent");
        grp.MapGet("/{agentId}/history", GetHistory).WithName("GetAgentHistory");
        return app;
    }

    private static async Task<IResult> ListAgents(ControlDbContext control, CancellationToken ct)
    {
        var rows = await control.Agents.AsNoTracking().OrderBy(a => a.Sort).ThenBy(a => a.Id).ToListAsync(ct);

        // Compute distinct work-item counts per agent from the usage ledger.
        var taskCounts = await control.AgentUsage.AsNoTracking()
            .Where(u => u.TaskId != null && u.TaskId != "")
            .GroupBy(u => u.AgentId)
            .Select(g => new { AgentId = g.Key, Count = g.Select(u => u.TaskId).Distinct().Count() })
            .ToListAsync(ct);
        var countMap = taskCounts.ToDictionary(x => x.AgentId, x => x.Count);

        return Results.Ok(rows.Select(r =>
        {
            var detail = MapAgent(r);
            countMap.TryGetValue(r.Id, out var wic);
            return new
            {
                detail.Id, detail.Name, detail.Role, detail.CrewId, detail.SoulPath,
                detail.Capabilities, detail.State, detail.Backend, detail.InvokeMode,
                detail.GeneratorModel, detail.EvaluatorModel, detail.Avatar,
                WorkItemCount = wic,
            };
        }).ToList());
    }

    private static async Task<IResult> GetAgent(string agentId, ControlDbContext control, CancellationToken ct)
    {
        var row = await control.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);
        return row is null
            ? Results.Problem(title: $"Agent {agentId} not found", statusCode: 404)
            : Results.Ok(MapAgent(row));
    }

    /// <summary>Phase 13b/e — edit name / role / soulPath + per-agent runtime overrides.</summary>
    /// <summary>Phase 80 — create a brand-new agent and assign it to a crew.
    /// Name + crew are required; the agent inherits the crew's backend / model
    /// defaults unless per-agent overrides are supplied. Role is derived from
    /// the crew when not given.</summary>
    public sealed record CreateAgentRequest(
        string Name,
        string CrewId,
        string? Id = null,
        string? Role = null,
        int? Level = null,
        string? Backend = null,
        string? InvokeMode = null,
        string? GeneratorModel = null,
        string? EvaluatorModel = null,
        string? Avatar = null);

    private static async Task<IResult> CreateAgent(
        HttpContext ctx,
        [FromBody] CreateAgentRequest req,
        ControlDbContext control,
        IModelRegistry registry,
        CancellationToken ct)
    {
        var auth = ForgeUser.RequireWriter(ctx);
        if (auth is not null) return auth;

        if (req is null || string.IsNullOrWhiteSpace(req.Name))
            return Results.Problem(title: "name is required", statusCode: 400);
        if (string.IsNullOrWhiteSpace(req.CrewId))
            return Results.Problem(title: "crewId is required", statusCode: 400);

        var crew = await control.Crews.AsNoTracking().FirstOrDefaultAsync(c => c.Id == req.CrewId, ct);
        if (crew is null)
            return Results.Problem(title: $"Crew {req.CrewId} not found", statusCode: 400);

        // Role: explicit → derived from the crew id (crew-eng → eng, …) → "eng".
        var role = !string.IsNullOrWhiteSpace(req.Role)
            ? req.Role!.Trim()
            : RoleFromCrewId(req.CrewId);

        // Per-agent overrides (optional). Empty/unknown backend or mode is rejected.
        string? backend = null;
        if (!string.IsNullOrWhiteSpace(req.Backend))
        {
            backend = NormaliseBackend(req.Backend);
            if (backend is null) return Results.Problem(title: $"Unknown backend '{req.Backend}'", statusCode: 400);
        }
        string? invokeMode = null;
        if (!string.IsNullOrWhiteSpace(req.InvokeMode))
        {
            invokeMode = NormaliseMode(req.InvokeMode);
            if (invokeMode is null) return Results.Problem(title: $"Unknown invoke mode '{req.InvokeMode}'", statusCode: 400);
        }
        var generatorModel = string.IsNullOrWhiteSpace(req.GeneratorModel) ? null : req.GeneratorModel.Trim();
        var evaluatorModel = string.IsNullOrWhiteSpace(req.EvaluatorModel) ? null : req.EvaluatorModel.Trim();
        // 2026-06-22 — refuse a per-agent model the runner can't serve.
        if (registry.ValidateAssignable(generatorModel) is { } genModelErr)
            return Results.Problem(type: "agent.model_unavailable", title: "Generator model not assignable", detail: genModelErr, statusCode: 400);
        if (registry.ValidateAssignable(evaluatorModel) is { } evalModelErr)
            return Results.Problem(type: "agent.model_unavailable", title: "Evaluator model not assignable", detail: evalModelErr, statusCode: 400);
        if (!string.IsNullOrEmpty(generatorModel) && generatorModel == evaluatorModel)
        {
            return Results.Problem(
                type: "agent.pair_models_must_differ",
                title: "Generator and evaluator model overrides must differ",
                statusCode: 400);
        }

        string? avatar = null;
        if (!string.IsNullOrWhiteSpace(req.Avatar))
        {
            var av = req.Avatar.Trim();
            if (av.Contains("..") || av.Contains('/') || av.Contains('\\'))
                return Results.Problem(title: "Invalid avatar filename", statusCode: 400);
            avatar = av;
        }

        // Id: explicit (validated unique) or generated with a role-appropriate
        // prefix so the UI's role colouring (id starts with A/E/R/Q) works.
        var id = req.Id?.Trim();
        if (!string.IsNullOrEmpty(id))
        {
            if (await control.Agents.AnyAsync(a => a.Id == id, ct))
                return Results.Problem(title: $"Agent {id} already exists", statusCode: 409);
        }
        else
        {
            var prefix = role.ToLowerInvariant() switch
            {
                "arch" or "architecture" => "A",
                "rev" or "review" => "R",
                "qa" => "Q",
                _ => "E",
            };
            do { id = $"{prefix}{Guid.NewGuid():N}".Substring(0, 7); }
            while (await control.Agents.AnyAsync(a => a.Id == id, ct));
        }

        var maxSort = await control.Agents.AnyAsync(ct)
            ? await control.Agents.MaxAsync(a => a.Sort, ct)
            : 0;
        var level = Math.Max(1, req.Level ?? 1);

        var row = new AgentRow
        {
            Id = id!,
            Sort = maxSort + 1,
            Name = req.Name.Trim(),
            Role = role,
            CrewId = req.CrewId,
            CapabilitiesJson = "[]",
            State = "idle",
            Backend = backend,
            InvokeMode = invokeMode,
            GeneratorModel = generatorModel,
            EvaluatorModel = evaluatorModel,
            Level = level,
            LevelUpdatedAt = DateTimeOffset.UtcNow,
            Avatar = avatar,
        };
        control.Agents.Add(row);

        // Join the crew for real: dispatch + the crew roster key off crew_members
        // (CrewMemberRow), not AgentRow.CrewId. Without this the agent would be an
        // orphan — invisible in the crew and never dispatched.
        var caller = Forge.Api.Auth.ForgeUser.UserId(ctx);
        control.CrewMembers.Add(new CrewMemberRow
        {
            CrewId = req.CrewId,
            AgentId = row.Id,
            Role = "coder",
            AddedAt = DateTimeOffset.UtcNow,
            AddedBy = caller,
        });

        await control.SaveChangesAsync(ct);
        return Results.Created($"/api/agents/{row.Id}", MapAgent(row));
    }

    /// <summary>Phase 80 — delete an agent and detach it from any crews.
    /// Refuses when the agent is a crew lead (would orphan the crew).</summary>
    private static async Task<IResult> DeleteAgent(
        HttpContext ctx,
        string agentId,
        ControlDbContext control,
        CancellationToken ct)
    {
        var auth = ForgeUser.RequireWriter(ctx);
        if (auth is not null) return auth;

        var row = await control.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (row is null) return Results.Problem(title: $"Agent {agentId} not found", statusCode: 404);

        if (await control.Crews.AnyAsync(c => c.Lead == agentId, ct))
        {
            return Results.Problem(
                title: "agent.is_crew_lead",
                detail: "This agent leads a crew. Reassign the crew lead before deleting the agent.",
                statusCode: 409);
        }

        var memberships = await control.CrewMembers.Where(m => m.AgentId == agentId).ToListAsync(ct);
        control.CrewMembers.RemoveRange(memberships);
        control.Agents.Remove(row);
        await control.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static string RoleFromCrewId(string crewId) => crewId switch
    {
        "crew-arch" => "arch",
        "crew-eng" => "eng",
        "crew-rev" => "rev",
        "crew-qa" => "qa",
        _ => "eng",
    };

    private static async Task<IResult> PatchAgent(
        HttpContext ctx,
        string agentId,
        [FromBody] Forge.Api.Contracts.PatchAgentRequest req,
        ControlDbContext control,
        IModelRegistry registry,
        CancellationToken ct)
    {
        var auth = ForgeUser.RequireWriter(ctx);
        if (auth is not null) return auth;

        var row = await control.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (row is null) return Results.Problem(title: $"Agent {agentId} not found", statusCode: 404);

        // 2026-06-22 — refuse a per-agent model the runner can't serve.
        if (registry.ValidateAssignable(req.GeneratorModel) is { } genModelErr)
            return Results.Problem(type: "agent.model_unavailable", title: "Generator model not assignable", detail: genModelErr, statusCode: 400);
        if (registry.ValidateAssignable(req.EvaluatorModel) is { } evalModelErr)
            return Results.Problem(type: "agent.model_unavailable", title: "Evaluator model not assignable", detail: evalModelErr, statusCode: 400);

        if (!string.IsNullOrWhiteSpace(req.Name)) row.Name = req.Name.Trim();
        if (!string.IsNullOrWhiteSpace(req.Role)) row.Role = req.Role.Trim();
        // Empty string clears the soulPath override (revert to %LOCALAPPDATA% default).
        if (req.SoulPath is not null) row.SoulPath = string.IsNullOrWhiteSpace(req.SoulPath) ? null : req.SoulPath.Trim();

        // Phase 13e — per-agent overrides. null = leave alone, "" = clear (inherit crew),
        // non-empty = pin this agent to the override regardless of crew default.
        if (req.Backend is not null)
        {
            var v = NormaliseBackend(req.Backend);
            if (req.Backend != string.Empty && v is null) return Results.Problem(title: $"Unknown backend '{req.Backend}'", statusCode: 400);
            row.Backend = req.Backend == string.Empty ? null : v;
        }
        if (req.InvokeMode is not null)
        {
            var v = NormaliseMode(req.InvokeMode);
            if (req.InvokeMode != string.Empty && v is null) return Results.Problem(title: $"Unknown invoke mode '{req.InvokeMode}'", statusCode: 400);
            row.InvokeMode = req.InvokeMode == string.Empty ? null : v;
        }
        if (req.GeneratorModel is not null)
        {
            row.GeneratorModel = string.IsNullOrWhiteSpace(req.GeneratorModel) ? null : req.GeneratorModel.Trim();
        }
        if (req.EvaluatorModel is not null)
        {
            row.EvaluatorModel = string.IsNullOrWhiteSpace(req.EvaluatorModel) ? null : req.EvaluatorModel.Trim();
        }
        if (req.Avatar is not null)
        {
            // Empty string clears; non-empty must be a safe filename (no path traversal).
            if (string.IsNullOrWhiteSpace(req.Avatar))
            {
                row.Avatar = null;
            }
            else
            {
                var av = req.Avatar.Trim();
                if (av.Contains("..") || av.Contains('/') || av.Contains('\\'))
                    return Results.Problem(title: "Invalid avatar filename", statusCode: 400);
                row.Avatar = av;
            }
        }

        // Same diff-model rule as on Crew: when an agent pins both halves,
        // they must differ. Helps catch typos before they reach a runner.
        if (!string.IsNullOrEmpty(row.GeneratorModel)
            && !string.IsNullOrEmpty(row.EvaluatorModel)
            && row.GeneratorModel == row.EvaluatorModel)
        {
            return Results.Problem(
                type: "agent.pair_models_must_differ",
                title: "Generator and evaluator model overrides must differ",
                detail: $"generatorModel='{row.GeneratorModel}' equals evaluatorModel='{row.EvaluatorModel}'.",
                statusCode: 400);
        }

        await control.SaveChangesAsync(ct);
        return Results.Ok(MapAgent(row));
    }

    private static string? NormaliseBackend(string? s) => s?.ToLowerInvariant() switch
    {
        "copilot" => "copilot",
        "claude"  => "claude",
        null or "" => null,
        _ => null,
    };

    private static string? NormaliseMode(string? s) => s?.ToLowerInvariant() switch
    {
        "sdk" => "sdk",
        "cli" => "cli",
        null or "" => null,
        _ => null,
    };

    private static async Task<IResult> GetSoul(
        string agentId,
        ControlDbContext control,
        ISoulService soul,
        CancellationToken ct)
    {
        var row = await control.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (row is null) return Results.Problem(title: $"Agent {agentId} not found", statusCode: 404);

        var doc = await soul.ReadAsync(agentId, row.SoulPath, ct);
        var payload = new Forge.Api.Contracts.SoulPayload(
            AgentId: agentId,
            Path: doc?.Path ?? soul.ResolvePath(agentId, row.SoulPath),
            Contents: doc?.Raw ?? string.Empty,
            Capabilities: doc?.Capabilities ?? Array.Empty<string>(),
            Exists: doc is not null);
        return Results.Ok(payload);
    }

    private static async Task<IResult> PutSoul(
        HttpContext ctx,
        string agentId,
        [FromBody] Forge.Api.Contracts.SoulWriteRequest req,
        ControlDbContext control,
        ISoulService soul,
        CancellationToken ct)
    {
        var gate = RequireRole.Check(ctx, control, RequireRole.ProductOwner);
        if (gate is not null) return gate;

        if (req is null) return Results.Problem(title: "body is required", statusCode: 400);

        var row = await control.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (row is null) return Results.Problem(title: $"Agent {agentId} not found", statusCode: 404);

        await soul.WriteAsync(agentId, row.SoulPath, req.Contents ?? string.Empty, ct);

        // Re-read so the round-trip exposes the parsed capabilities + reflect into the row.
        var doc = await soul.ReadAsync(agentId, row.SoulPath, ct);
        if (doc is not null)
        {
            row.CapabilitiesJson = System.Text.Json.JsonSerializer.Serialize(doc.Capabilities);
            await control.SaveChangesAsync(ct);
        }
        return Results.Ok(new Forge.Api.Contracts.SoulPayload(
            AgentId: agentId,
            Path: doc?.Path ?? soul.ResolvePath(agentId, row.SoulPath),
            Contents: doc?.Raw ?? req.Contents ?? string.Empty,
            Capabilities: doc?.Capabilities ?? Array.Empty<string>(),
            Exists: true));
    }

    private static async Task<IResult> Reassign(
        HttpContext ctx,
        string agentId,
        [FromBody] Forge.Api.Contracts.ReassignAgentRequest req,
        ControlDbContext control,
        IHubContext<ForgeHub> hub,
        CancellationToken ct)
    {
        var gate = RequireRole.Check(ctx, control, RequireRole.ProductOwner);
        if (gate is not null) return gate;

        if (req is null || string.IsNullOrWhiteSpace(req.CrewId))
        {
            return Results.Problem(title: "crewId is required", statusCode: 400);
        }

        var row = await control.Agents.FirstOrDefaultAsync(a => a.Id == agentId, ct);
        if (row is null) return Results.Problem(title: $"Agent {agentId} not found", statusCode: 404);

        var newCrew = await control.Crews.FirstOrDefaultAsync(c => c.Id == req.CrewId, ct);
        if (newCrew is null) return Results.Problem(title: $"Crew {req.CrewId} not found", statusCode: 404);

        // Look up old crew's model so the history row captures the diff.
        string? fromModel = null;
        if (!string.IsNullOrEmpty(row.CrewId))
        {
            fromModel = await control.Crews.Where(c => c.Id == row.CrewId).Select(c => c.Model).FirstOrDefaultAsync(ct);
        }

        var fromCrewId = row.CrewId;
        row.CrewId = newCrew.Id;

        var actor = Forge.Api.Auth.ForgeUser.UserId(ctx);
        control.AgentHistory.Add(new AgentHistoryRow
        {
            At = DateTimeOffset.UtcNow,
            AgentId = agentId,
            FromCrewId = fromCrewId,
            ToCrewId = newCrew.Id,
            FromModel = fromModel,
            ToModel = newCrew.Model,
            Actor = actor,
        });
        await control.SaveChangesAsync(ct);

        await hub.Clients.All.SendAsync(
            "agent.reassigned",
            new { agentId, fromCrewId, toCrewId = newCrew.Id, fromModel, toModel = newCrew.Model },
            ct);

        return Results.Ok(MapAgent(row));
    }

    private static async Task<IResult> GetHistory(string agentId, ControlDbContext control, CancellationToken ct)
    {
        // Id is auto-increment monotonic; ordering by Id gives the same
        // newest-first result as ordering by At, and SQLite can translate it
        // (DateTimeOffset is stored as TEXT and can't be ORDER BY'd in SQL).
        var rows = await control.AgentHistory.AsNoTracking()
            .Where(r => r.AgentId == agentId)
            .OrderByDescending(r => r.Id)
            .Take(200)
            .ToListAsync(ct);
        var mapped = rows.Select(r => new Forge.Api.Contracts.AgentHistoryEntry(
            r.Id, r.At, r.AgentId, r.FromCrewId, r.ToCrewId, r.FromModel, r.ToModel, r.Actor)).ToList();
        return Results.Ok(mapped);
    }

    private static Forge.Api.Contracts.AgentDetail MapAgent(AgentRow r)
    {
        var caps = string.IsNullOrWhiteSpace(r.CapabilitiesJson)
            ? new List<string>()
            : (System.Text.Json.JsonSerializer.Deserialize<List<string>>(r.CapabilitiesJson) ?? new List<string>());
        return new Forge.Api.Contracts.AgentDetail(
            r.Id, r.Name, r.Role, r.CrewId, r.SoulPath, caps, r.State,
            r.Backend, r.InvokeMode, r.GeneratorModel, r.EvaluatorModel, r.Avatar);
    }

    public sealed record StartInvocationRequest(
        string TaskId,
        string Prompt,
        string? Model = null,
        string? CrewId = null,
        string? WorktreePath = null,
        string? SoulMd = null,
        IReadOnlyList<string>? AllowedTools = null,
        decimal? MaxTaskBudgetUsd = null,
        // Reasoning effort for this call (low, medium, high, xhigh, max).
        // Null uses the crew's generator effort, or the model's default.
        string? ReasoningEffort = null);

    private static async Task<IResult> StartInvocation(
        HttpContext ctx,
        string agentId,
        [FromBody] StartInvocationRequest req,
        IAgentRunner runner,
        IModelRegistry models,
        ControlDbContext control,
        IHubContext<ForgeHub> hub,
        IServiceScopeFactory scopes,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        var auth = ForgeUser.RequireWriter(ctx);
        if (auth is not null) return auth;

        if (req is null || string.IsNullOrWhiteSpace(req.Prompt))
        {
            return Results.Problem(title: "prompt is required", statusCode: 400);
        }

        // Resolve crew + model: the crew's denormalised pricing is the
        // ledger's source of truth (per Q3) regardless of whether the caller
        // overrode the model id, so always fetch the crew row when crewId is
        // known. The model id falls back to the crew's default when omitted.
        var crewId = req.CrewId ?? "engineering";
        var crewLookup = await control.Crews
            .Where(c => c.Id == crewId)
            .Select(c => new { c.Model, c.ModelInputPricePerMTok, c.ModelOutputPricePerMTok, c.Backend, c.InvokeMode, c.GeneratorEffort })
            .FirstOrDefaultAsync(ct);

        var effort = string.IsNullOrWhiteSpace(req.ReasoningEffort) ? null : req.ReasoningEffort.Trim().ToLowerInvariant();
        if (effort is not null && !Forge.Api.Services.Stories.WorkstreamAgentOverrides.Efforts.Contains(effort))
        {
            return Results.Problem(
                title: $"Unknown reasoning effort '{req.ReasoningEffort}'",
                detail: $"Use one of: {string.Join(", ", Forge.Api.Services.Stories.WorkstreamAgentOverrides.Efforts)}.",
                statusCode: 400);
        }

        // Runtime: the agent's override, then the crew's, then Copilot · SDK,
        // the same order crew runs use (CrewQueueWorker).
        var agentRuntime = await control.Agents
            .Where(a => a.Id == agentId)
            .Select(a => new { a.Backend, a.InvokeMode })
            .FirstOrDefaultAsync(ct);
        var (backend, invokeMode) = ResolveRuntime(agentRuntime?.Backend, agentRuntime?.InvokeMode, crewLookup?.Backend, crewLookup?.InvokeMode);

        var modelId = req.Model ?? crewLookup?.Model ?? "local-stub";

        var model = models.Find(modelId);
        if (model is null)
        {
            return Results.Problem(title: $"Model '{modelId}' not in registry", statusCode: 400);
        }

        var inputPrice = crewLookup?.ModelInputPricePerMTok ?? 0m;
        var outputPrice = crewLookup?.ModelOutputPricePerMTok ?? 0m;
        // If the crew didn't carry pricing, fall back to the registry default.
        if (inputPrice == 0) inputPrice = model.InputPricePerMTok;
        if (outputPrice == 0) outputPrice = model.OutputPricePerMTok;

        // Phase 11.10 — budget pre-flight. Refuse the invocation if today's
        // crew spend already crosses DailyBudgetUsd; we don't try to predict
        // this call's cost beyond a guard band, since output tokens aren't
        // known until streaming finishes.
        var crewBudget = await control.Crews
            .Where(c => c.Id == crewId)
            .Select(c => new { c.DailyBudgetUsd, c.MaxTaskBudgetUsd })
            .FirstOrDefaultAsync(ct);
        if (crewBudget?.DailyBudgetUsd is decimal dailyCap)
        {
            var spent = await CrewsEndpoints.TodaysSpendAsync(control, crewId, ct);
            if (spent >= dailyCap)
            {
                await hub.Clients.All.SendAsync(
                    "agent.budget_exceeded",
                    new { crewId, dailyBudgetUsd = dailyCap, spentTodayUsd = spent, agentId },
                    ct);
                return Results.Problem(
                    title: "Crew daily budget exceeded",
                    detail: $"Crew {crewId} has spent {spent:0.####} USD today, cap is {dailyCap:0.####}.",
                    statusCode: 402);
            }
        }
        var taskCap = req.MaxTaskBudgetUsd ?? crewBudget?.MaxTaskBudgetUsd;

        var context = new AgentContext(
            CrewId: crewId,
            Model: modelId,
            SoulMd: req.SoulMd ?? string.Empty,
            // Empty when the caller didn't supply a working directory — never
            // %TEMP%, which the SDK would auto-index and overflow context.
            WorktreePath: req.WorktreePath ?? string.Empty,
            AllowedTools: req.AllowedTools ?? Array.Empty<string>(),
            MaxTaskBudgetUsd: taskCap,
            Backend: backend,
            InvokeMode: invokeMode,
            ReasoningEffort: effort ?? (string.IsNullOrWhiteSpace(crewLookup?.GeneratorEffort) ? null : crewLookup!.GeneratorEffort));

        var inv = await runner.StartAsync(req.TaskId ?? string.Empty, agentId, req.Prompt, context, CancellationToken.None);

        // Pre-write a "running" ledger row so cost queries see in-flight work.
        var ledger = new AgentUsageRow
        {
            AgentId = agentId,
            CrewId = crewId,
            TaskId = req.TaskId ?? string.Empty,
            Model = modelId,
            Provider = AgentUsageProvider.Normalize(modelId, context.Backend.ToString()),
            StartedAt = DateTimeOffset.UtcNow,
            Status = "running",
        };
        control.AgentUsage.Add(ledger);
        await control.SaveChangesAsync(ct);

        var pumpLogger = loggers.CreateLogger("Forge.Api.Agents.InvocationPump");
        var taskChannel = ctx.RequestServices.GetService<TaskChannel>();
        _ = Task.Run(() => PumpEvents(inv, ledger.Id, hub, scopes, inputPrice, outputPrice, pumpLogger, taskChannel, req.TaskId, crewId), CancellationToken.None);

        return Results.Accepted(
            $"/api/agents/{agentId}/invocations/{inv.InvocationId}",
            new
            {
                invocationId = inv.InvocationId,
                agentId,
                crewId,
                model = modelId,
                taskId = req.TaskId ?? string.Empty,
                ledgerId = ledger.Id,
            });
    }

    private static async Task PumpEvents(
        AgentInvocation inv,
        long ledgerId,
        IHubContext<ForgeHub> hub,
        IServiceScopeFactory scopes,
        decimal inputPrice,
        decimal outputPrice,
        ILogger log,
        TaskChannel? taskChannel = null,
        string? taskId = null,
        string? crewId = null)
    {
        var groupName = $"agent.{inv.AgentId}";
        long inputTokens = 0;
        long outputTokens = 0;
        decimal? runnerCost = null;
        long? cacheReadTokens = null;
        long? cacheWriteTokens = null;
        var status = "finished";
        string? error = null;
        try
        {
            await foreach (var e in inv.Events)
            {
                await hub.Clients.Group(groupName).SendAsync(
                    "agent.event",
                    new
                    {
                        invocationId = inv.InvocationId,
                        agentId = inv.AgentId,
                        kind = e.Kind.ToString().ToLowerInvariant(),
                        at = e.At,
                        text = e.Text,
                        toolName = e.ToolName,
                        toolPayload = e.ToolPayload,
                        error = e.Error,
                    });

                // Also emit to the per-work-item live channel so the Live
                // Execution view picks up events from direct invocations.
                if (taskChannel is not null && !string.IsNullOrEmpty(taskId))
                {
                    var kind = e.Kind switch
                    {
                        AgentEventKind.Token => "task.token",
                        AgentEventKind.ToolCall => "task.tool-call",
                        AgentEventKind.Finished => "task.finished",
                        AgentEventKind.Failed => "task.failed",
                        _ => $"task.{e.Kind.ToString().ToLowerInvariant()}",
                    };
                    await taskChannel.EmitAsync(taskId, kind, new
                    {
                        invocationId = inv.InvocationId,
                        agentId = inv.AgentId,
                        crewId,
                        text = e.Text,
                        toolName = e.ToolName,
                        inputTokens = e.InputTokens,
                        outputTokens = e.OutputTokens,
                        error = e.Error,
                    }, crewId: crewId, ct: default);
                }

                if (e.Kind is AgentEventKind.Finished or AgentEventKind.Failed)
                {
                    // The runner's own cost and cache counts, when it
                    // reports them (see LedgerCost).
                    if (e.CostUsd is decimal reported && reported > 0m) runnerCost = reported;
                    cacheReadTokens = e.CacheReadTokens ?? cacheReadTokens;
                    cacheWriteTokens = e.CacheWriteTokens ?? cacheWriteTokens;
                }

                if (e.Kind == AgentEventKind.Finished)
                {
                    inputTokens = e.InputTokens ?? 0;
                    outputTokens = e.OutputTokens ?? 0;
                }
                else if (e.Kind == AgentEventKind.Failed)
                {
                    status = "failed";
                    error = e.Error;
                    // 2026-05-13 root-cause fix — when AgentRunnerDispatcher
                    // attaches accumulated usage to a Failed event (max-turns
                    // cap, hard timeout, transport silent), persist it here
                    // too. Prior to this, every Failed event silently dropped
                    // the spend — a 60-turn Copilot/SDK run that hit the
                    // points-cap wrote $0 to the ad-hoc agent ledger even
                    // though the operator paid for ~7.5 minutes of real work.
                    if (e.InputTokens is long fIn && fIn > 0) inputTokens = fIn;
                    if (e.OutputTokens is long fOut && fOut > 0) outputTokens = fOut;
                }
            }
        }
        catch (OperationCanceledException)
        {
            status = "cancelled";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Agent invocation {Id} pump crashed", inv.InvocationId);
            status = "failed";
            error = ex.Message;
        }

        var cost = LedgerCost(runnerCost, inputTokens, outputTokens, inputPrice, outputPrice);

        // The original DbContext was scoped to the inbound request; that scope
        // is gone by the time the pump finishes. Resolve a fresh one.
        using (var scope = scopes.CreateScope())
        {
            var pumpDb = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
            var row = await pumpDb.AgentUsage.FirstOrDefaultAsync(r => r.Id == ledgerId);
            if (row is not null)
            {
                row.InputTokens = inputTokens;
                row.OutputTokens = outputTokens;
                row.CacheReadTokens = cacheReadTokens;
                row.CacheWriteTokens = cacheWriteTokens;
                row.CostUsd = cost;
                row.EndedAt = DateTimeOffset.UtcNow;
                row.Status = status;
                await pumpDb.SaveChangesAsync();
            }
        }

        await hub.Clients.Group(groupName).SendAsync(
            "agent.usage",
            new
            {
                invocationId = inv.InvocationId,
                agentId = inv.AgentId,
                ledgerId,
                inputTokens,
                outputTokens,
                cacheReadTokens,
                cacheWriteTokens,
                costUsd = cost,
                status,
                error,
            });
    }

    /// <summary>
    /// The runtime a direct invocation uses: the agent's override, then the
    /// crew's setting, then Copilot · SDK. Backend <c>claude</c> picks Claude
    /// (anything else Copilot); mode <c>cli</c> picks the CLI (anything else
    /// the SDK). Same rule as crew runs.
    /// </summary>
    internal static (AgentBackend Backend, AgentInvokeMode InvokeMode) ResolveRuntime(
        string? agentBackend,
        string? agentInvokeMode,
        string? crewBackend,
        string? crewInvokeMode)
    {
        var backend = !string.IsNullOrEmpty(agentBackend) ? agentBackend : crewBackend;
        var mode = !string.IsNullOrEmpty(agentInvokeMode) ? agentInvokeMode : crewInvokeMode;
        return (
            string.Equals(backend, "claude", StringComparison.OrdinalIgnoreCase) ? AgentBackend.Claude : AgentBackend.Copilot,
            string.Equals(mode, "cli", StringComparison.OrdinalIgnoreCase) ? AgentInvokeMode.Cli : AgentInvokeMode.Sdk);
    }

    /// <summary>
    /// The cost a direct invocation records. When the runner reports its own
    /// cost (above zero) the ledger takes it: the runner prices every token
    /// count it sees, including prompt-cache writes and reads, from the model
    /// catalog at the time of the turn. Otherwise (the local stub, or a
    /// runner that reports none) the ledger falls back to the crew's stored
    /// prices times input and output tokens, the original crew-salary rule.
    /// </summary>
    internal static decimal LedgerCost(
        decimal? runnerCost,
        long inputTokens,
        long outputTokens,
        decimal crewInputPricePerMTok,
        decimal crewOutputPricePerMTok)
    {
        if (runnerCost is decimal reported && reported > 0m)
        {
            return Math.Round(reported, 6);
        }

        return Math.Round(
            (crewInputPricePerMTok * inputTokens / 1_000_000m) + (crewOutputPricePerMTok * outputTokens / 1_000_000m),
            6);
    }

    private static async Task<IResult> ListInvocations(
        string agentId,
        ControlDbContext control,
        int? take,
        CancellationToken ct)
    {
        // Order by Id (monotonic auto-increment) instead of StartedAt because
        // SQLite cannot translate ORDER BY on DateTimeOffset columns.
        var rows = await control.AgentUsage.AsNoTracking()
            .Where(r => r.AgentId == agentId)
            .OrderByDescending(r => r.Id)
            .Take(Math.Clamp(take ?? 50, 1, 500))
            .ToListAsync(ct);
        return Results.Ok(rows);
    }

    private static async Task<IResult> CancelInvocation(
        HttpContext ctx,
        string agentId,
        string invocationId,
        IAgentRunner runner,
        CancellationToken ct)
    {
        var auth = ForgeUser.RequireWriter(ctx);
        if (auth is not null) return auth;
        await runner.CancelAsync(invocationId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Pause(
        HttpContext ctx,
        string agentId,
        IAgentRunner runner,
        ControlDbContext control,
        CancellationToken ct)
    {
        var gate = RequireRole.Check(ctx, control, RequireRole.ProductOwner);
        if (gate is not null) return gate;
        await runner.PauseAsync(agentId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> Resume(
        HttpContext ctx,
        string agentId,
        IAgentRunner runner,
        ControlDbContext control,
        CancellationToken ct)
    {
        var gate = RequireRole.Check(ctx, control, RequireRole.ProductOwner);
        if (gate is not null) return gate;
        await runner.ResumeAsync(agentId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> GetState(
        string agentId,
        IAgentRunner runner,
        CancellationToken ct)
    {
        var state = await runner.GetStateAsync(agentId, ct);
        return Results.Ok(new { agentId, state = state.ToString().ToLowerInvariant() });
    }
}
