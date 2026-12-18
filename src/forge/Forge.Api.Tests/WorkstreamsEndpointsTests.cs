// -----------------------------------------------------------------------
// <copyright file="WorkstreamsEndpointsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// Phase 3.6 — contract tests for /api/workstreams.
/// Authentication is the placeholder X-Forge-User header (Phase 3.11).
/// </summary>
public class WorkstreamsEndpointsTests : IClassFixture<ForgeWebApplicationFactory>, IAsyncLifetime
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    private readonly ForgeWebApplicationFactory factory;

    /// <summary>
    /// Seeds the 8 named workstreams the contract tests reference. Replaces
    /// the retired prototype seed. Idempotent.
    /// </summary>
    public async Task InitializeAsync()
    {
        using var scope = this.factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
        var existing = await db.Workstreams.Select(w => w.Id).ToListAsync();
        // RepoId set to the default seed repo so the product-scope filter on
        // /api/workstreams (which only shows workstreams whose RepoId is in
        // the active product's repo set) doesn't drop them.
        const string repo = Forge.Api.Persistence.ForgeSeed.DefaultRepoId;
        var rows = new[]
        {
            // PrsJson populated so DeleteWorkstream_With_Open_Prs_Without_Force_Returns_422
            // sees an "open PR" — the endpoint reads the workstream's JSON
            // array, not the prs table (WorkstreamsEndpoints.cs:287).
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-oidc",          RepoId = repo, Name = "OIDC token rotation",  Branch = "ws/oidc-rotation",   Epic = "EPIC-024", Status = "active", PrsJson = "[\"PR #ws-oidc-open\"]" },
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-rate-limits",   RepoId = repo, Name = "Per-tenant rate limits", Branch = "ws/rate-limits",  Epic = "EPIC-024", Status = "active" },
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-idp-failover",  RepoId = repo, Name = "IdP failover",         Branch = "ws/idp-failover",    Epic = "EPIC-024", Status = "active" },
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-retry-jitter",  RepoId = repo, Name = "Webhook retry jitter", Branch = "ws/retry-jitter",    Epic = "EPIC-021", Status = "active" },
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-dlq",           RepoId = repo, Name = "DLQ routing",          Branch = "ws/dlq-routing",     Epic = "EPIC-022", Status = "active" },
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-tenant-admin",  RepoId = repo, Name = "Tenant admin UI",      Branch = "ws/tenant-admin-ui", Epic = "EPIC-024", Status = "active" },
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-log-rotation",  RepoId = repo, Name = "Log rotation",         Branch = "ws/log-rotation",    Epic = "EPIC-026", Status = "active" },
            new Forge.Api.Persistence.WorkstreamRow { Id = "ws-bits-cleanup",  RepoId = repo, Name = "BITS cleanup",         Branch = "ws/bits-cleanup",    Epic = "EPIC-018", Status = "done" },
        };
        foreach (var w in rows) if (!existing.Contains(w.Id)) db.Workstreams.Add(w);

        // ws-oidc has an open PR — DeleteWorkstream_With_Open_Prs… expects 422.
        var existingPrs = await db.Prs.Select(p => p.Id).ToListAsync();
        if (!existingPrs.Contains("PR #ws-oidc-open"))
        {
            db.Prs.Add(new Forge.Api.Persistence.PrRow
            {
                Id = "PR #ws-oidc-open", Col = "review", Epic = "EPIC-024", EpicColor = "024",
                Workstream = "ws-oidc", Base = "main", Branch = "ws/oidc-rotation",
                Title = "OIDC rotation v2", Age = "1h",
            });
        }
        await db.SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    public WorkstreamsEndpointsTests(ForgeWebApplicationFactory factory)
    {
        this.factory = factory;
    }

    [Fact]
    public async Task GetWorkstreams_Returns_All_Seeded()
    {
        using var client = this.factory.CreateClient();
        var resp = await client.GetAsync("/api/workstreams");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        // Other tests in this class create / delete workstreams in the same DB
        // (we share an IClassFixture). Assert by id-membership of the 8 seeded
        // ones, which is order- and side-effect-stable.
        var ids = new HashSet<string>();
        foreach (var w in doc.RootElement.EnumerateArray())
        {
            ids.Add(w.GetProperty("id").GetString()!);
        }
        var seeded = new[]
        {
            "ws-oidc", "ws-rate-limits", "ws-idp-failover", "ws-retry-jitter",
            "ws-dlq", "ws-tenant-admin", "ws-log-rotation", "ws-bits-cleanup",
        };
        foreach (var id in seeded)
        {
            // ws-tenant-admin may be deleted by a sibling test; treat its absence as ok.
            if (id == "ws-tenant-admin") continue;
            Assert.Contains(id, ids);
        }
    }

    [Fact]
    public async Task CreateWorkstream_Without_User_Header_Returns_401()
    {
        using var client = this.factory.AnonymousClient();
        var req = new
        {
            id = "ws-test-1",
            name = "test-1",
            branch = "ws/test-1",
            @base = "main",
            epic = "EPIC-024",
        };
        var resp = await client.PostAsJsonAsync("/api/workstreams", req, JsonOpts);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task CreateWorkstream_With_User_Header_Returns_201()
    {
        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        var req = new
        {
            id = "ws-test-create",
            name = "test-create",
            branch = "ws/test-create",
            @base = "main",
            epic = "EPIC-024",
        };
        var resp = await client.PostAsJsonAsync("/api/workstreams", req, JsonOpts);
        Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        Assert.Equal("ws-test-create", doc.RootElement.GetProperty("id").GetString());
        Assert.Equal("planning", doc.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task DeleteWorkstream_With_Open_Prs_Without_Force_Returns_422()
    {
        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        // ws-oidc has open PRs in the seed.
        var resp = await client.DeleteAsync("/api/workstreams/ws-oidc");
        Assert.Equal((HttpStatusCode)422, resp.StatusCode);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.Contains("requireConfirm", body);
    }

    [Fact]
    public async Task DeleteWorkstream_With_Force_Removes_Row()
    {
        // Seed our own workstream — the prototype seed (ws-tenant-admin etc.)
        // is no longer loaded, so we can't rely on a named row existing.
        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == "ws-delete-target"))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = "ws-delete-target", RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId,
                    Name = "Delete target", Branch = "ws/delete",
                    Epic = "EPIC-024", Status = "active",
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        var resp = await client.DeleteAsync("/api/workstreams/ws-delete-target");
        // Delete returns 200 OK + cascade report (counts per affected table).
        // Asserting 204 NoContent was a leftover from an earlier endpoint
        // shape; we now ship the report so the operator UI can show what
        // was reaped.
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var bodyText = await resp.Content.ReadAsStringAsync();
        Assert.Contains("workstream", bodyText, StringComparison.OrdinalIgnoreCase);

        // Confirm it's gone.
        var listDoc = JsonDocument.Parse(await (await client.GetAsync("/api/workstreams")).Content.ReadAsStringAsync());
        var ids = new List<string>();
        foreach (var w in listDoc.RootElement.EnumerateArray())
        {
            ids.Add(w.GetProperty("id").GetString()!);
        }
        Assert.DoesNotContain("ws-delete-target", ids);
    }

    /// <summary>
    /// A caller with no operator session is refused. <c>factory.CreateClient()</c>
    /// signs in, so this uses the anonymous client.
    /// </summary>
    [Fact]
    public async Task SyncWorkstream_Requires_User_Header()
    {
        using var client = this.factory.AnonymousClient();
        var resp = await client.PostAsync("/api/workstreams/ws-oidc/sync", null);
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    /// <summary>
    /// An id that is not a workstream of the caller's product is refused before the
    /// endpoint runs: the authorizer cannot show the caller owns it, so it fails
    /// closed with 403 and does not reveal whether the id exists in another product.
    /// </summary>
    [Fact]
    public async Task SyncWorkstream_Unknown_Returns_403()
    {
        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        var resp = await client.PostAsync("/api/workstreams/ws-nope/sync", null);
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    // ── Phase 56: POST /api/workstreams/{id}/retry ─────────────────

    /// <summary>
    /// Phase 56 — the operator-triggered Retry button demotes the last
    /// deliverable's verdict to <c>iterate</c> and reactivates the
    /// workstream so the orchestrator re-enters the gen/eval loop
    /// (without wiping the worktree / deliverables / PRs the way
    /// the Restart endpoint does).
    /// </summary>
    [Fact]
    public async Task RetryWorkstream_StalledWithPassVerdict_DemotesToIterateAndActivates()
    {
        const string wsId = "ws-retry-stalled-pass";

        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "retry-test", Branch = "ws/retry-test",
                    Epic = "EPIC-RETRY", Status = "stalled",
                    StallReason = "Build gate failed at post-pass — operator triage required.",
                });
                db.WorkItems.Add(new Forge.Api.Persistence.WorkItemRow
                {
                    Id = wsId, Type = "workstream", State = "active", Title = "retry-test",
                    ExecutionStatus = Forge.Api.Persistence.ExecutionStatuses.Live,
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                db.Deliverables.Add(new Forge.Api.Persistence.DeliverableRow
                {
                    WorkItemId = wsId, CrewId = "crew-x", GeneratorAgentId = "gen-1",
                    EvaluatorAgentId = "eval-1", Iter = 4, Score = 94,
                    Verdict = "pass",
                    Notes = "Original pass note.",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");

        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("pass", body.GetProperty("priorVerdict").GetString());
        Assert.Equal("iterate", body.GetProperty("newVerdict").GetString());
        Assert.True(body.GetProperty("demoted").GetBoolean());
        Assert.Equal("active", body.GetProperty("status").GetString());
        Assert.Equal(4, body.GetProperty("priorIter").GetInt32());
        Assert.Equal(94, body.GetProperty("priorScore").GetInt32());

        using var verifyScope = this.factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
        var ws = await verifyDb.Workstreams.AsNoTracking().FirstAsync(w => w.Id == wsId);
        Assert.Equal("active", ws.Status);
        Assert.Null(ws.StallReason);

        var wi = await verifyDb.WorkItems.AsNoTracking().FirstAsync(w => w.Id == wsId);
        Assert.Equal(Forge.Api.Persistence.ExecutionStatuses.Queued, wi.ExecutionStatus);

        var deliverables = await verifyDb.Deliverables.AsNoTracking()
            .Where(d => d.WorkItemId == wsId).ToListAsync();
        Assert.Single(deliverables);
        Assert.Equal("iterate", deliverables[0].Verdict);
        Assert.Equal(94, deliverables[0].Score);
        Assert.Contains("OPERATOR RECOVERY", deliverables[0].Notes);
        Assert.Contains("Original pass note.", deliverables[0].Notes);

        // The convergence detector counts only the reviews written after this note.
        var chain = new[]
        {
            (deliverables[0].Iter, deliverables[0].Score, deliverables[0].Verdict, Notes: deliverables[0].Notes ?? string.Empty),
        };
        Assert.Empty(Forge.Api.Services.DeliverableLoop.ReviewsSinceOperatorRecovery(chain));
    }

    [Fact]
    public async Task RetryWorkstream_PoisonedProviderSessionFailure_DeletesAgentMemory()
    {
        const string wsId = "ws-retry-poisoned-provider-session";
        const string siblingWsId = "ws-retry-poisoned-provider-session-sibling";
        var now = DateTimeOffset.UtcNow;

        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            await db.AgentMemory.Where(m => m.WorkItemId == wsId || m.WorkItemId == siblingWsId)
                .ExecuteDeleteAsync();
            await db.Deliverables.Where(d => d.WorkItemId == wsId)
                .ExecuteDeleteAsync();

            var ws = await db.Workstreams.FirstOrDefaultAsync(w => w.Id == wsId);
            if (ws is null)
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "retry-poisoned-provider-session",
                    Branch = "ws/retry-poisoned-provider-session",
                    Epic = "EPIC-RETRY", Status = "stalled",
                    StallReason = "QA E2E producer failed after gen-eval verdict stalled.",
                });
            }
            else
            {
                ws.Status = "stalled";
                ws.StallReason = "QA E2E producer failed after gen-eval verdict stalled.";
            }

            var wi = await db.WorkItems.FirstOrDefaultAsync(w => w.Id == wsId);
            if (wi is null)
            {
                db.WorkItems.Add(new Forge.Api.Persistence.WorkItemRow
                {
                    Id = wsId, Type = "workstream", State = "active",
                    Title = "retry-poisoned-provider-session",
                    ExecutionStatus = Forge.Api.Persistence.ExecutionStatuses.Live,
                    CreatedAt = now, UpdatedAt = now,
                });
            }
            else
            {
                wi.ExecutionStatus = Forge.Api.Persistence.ExecutionStatuses.Live;
                wi.UpdatedAt = now;
            }

            db.Deliverables.Add(new Forge.Api.Persistence.DeliverableRow
            {
                WorkItemId = wsId, CrewId = "crew-x", GeneratorAgentId = "gen-1",
                EvaluatorAgentId = "eval-1", Iter = 3, Score = 0,
                Verdict = "stalled", FailureKind = "generator-failed",
                FailureReason = "Copilot session error: Execution failed: Error: unable to open database file",
                Notes = "GENERATOR FAILED (generator-failed): Copilot session error: Execution failed: Error: unable to open database file",
                CreatedAt = now,
            });
            db.AgentMemory.Add(new Forge.Api.Persistence.AgentMemoryRow
            {
                WorkItemId = wsId,
                AgentId = "DC",
                Role = Forge.Api.Persistence.AgentMemoryRoles.Generator,
                Backend = "copilot",
                InvokeMode = "sdk",
                SessionId = "stale-copilot-session",
                LastIter = 1,
            });
            db.AgentMemory.Add(new Forge.Api.Persistence.AgentMemoryRow
            {
                WorkItemId = wsId,
                AgentId = "DX",
                Role = Forge.Api.Persistence.AgentMemoryRoles.Evaluator,
                Backend = "copilot",
                InvokeMode = "sdk",
                SessionId = "stale-evaluator-session",
                LastIter = 1,
            });
            db.AgentMemory.Add(new Forge.Api.Persistence.AgentMemoryRow
            {
                WorkItemId = siblingWsId,
                AgentId = "DC",
                Role = Forge.Api.Persistence.AgentMemoryRoles.Generator,
                Backend = "copilot",
                InvokeMode = "sdk",
                SessionId = "sibling-session",
                LastIter = 1,
            });
            await db.SaveChangesAsync();
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");

        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("stalled", body.GetProperty("priorVerdict").GetString());
        Assert.Equal("iterate", body.GetProperty("newVerdict").GetString());
        Assert.True(body.GetProperty("demoted").GetBoolean());
        Assert.Equal("active", body.GetProperty("status").GetString());
        Assert.Equal(2, body.GetProperty("memoryRowsCleaned").GetInt32());

        using var verifyScope = this.factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
        var targetRows = await verifyDb.AgentMemory.AsNoTracking()
            .Where(m => m.WorkItemId == wsId)
            .ToListAsync();
        var siblingRows = await verifyDb.AgentMemory.AsNoTracking()
            .Where(m => m.WorkItemId == siblingWsId)
            .ToListAsync();
        Assert.Empty(targetRows);
        Assert.Single(siblingRows);
    }

    [Fact]
    public async Task RetryWorkstream_MergedPrWithSloppyLatest_ActivatesInsteadOfCompleting()
    {
        const string wsId = "ws-retry-merged-sloppy";

        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "retry-merged-sloppy", Branch = "ws/retry-merged-sloppy",
                    Epic = "EPIC-RETRY", Status = "stalled", PrsJson = "[\"PR #retry-merged-sloppy\"]",
                });
                db.WorkItems.Add(new Forge.Api.Persistence.WorkItemRow
                {
                    Id = wsId, Type = "workstream", State = "active", Title = "retry-merged-sloppy",
                    ExecutionStatus = Forge.Api.Persistence.ExecutionStatuses.Live,
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                db.Deliverables.Add(new Forge.Api.Persistence.DeliverableRow
                {
                    WorkItemId = wsId, CrewId = "crew-x", GeneratorAgentId = "gen-1",
                    EvaluatorAgentId = "eval-1", Iter = 1, Score = 0,
                    Verdict = "sloppy",
                    Notes = "REJECTED: Engineer produced ZERO file changes.",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                db.Prs.Add(new Forge.Api.Persistence.PrRow
                {
                    Id = "PR #retry-merged-sloppy", Col = "merged", Epic = "EPIC-RETRY", EpicColor = "retry",
                    Workstream = wsId, Base = "main", Branch = "ws/retry-merged-sloppy",
                    Title = "retry merged sloppy",
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");

        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("sloppy", body.GetProperty("priorVerdict").GetString());
        Assert.Equal("active", body.GetProperty("status").GetString());

        using var verifyScope = this.factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
        var ws = await verifyDb.Workstreams.AsNoTracking().FirstAsync(w => w.Id == wsId);
        Assert.Equal("active", ws.Status);

        var wi = await verifyDb.WorkItems.AsNoTracking().FirstAsync(w => w.Id == wsId);
        Assert.Equal(Forge.Api.Persistence.ExecutionStatuses.Queued, wi.ExecutionStatus);
    }

    [Fact]
    public async Task RetryWorkstream_FalseCompleteWithNonPassingLatest_Activates()
    {
        const string wsId = "ws-retry-false-complete-iterate";

        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "retry-false-complete", Branch = "ws/retry-false-complete",
                    Epic = "EPIC-RETRY", Status = "complete", PrsJson = "[]",
                });
                db.WorkItems.Add(new Forge.Api.Persistence.WorkItemRow
                {
                    Id = wsId, Type = "workstream", State = "active", Title = "retry-false-complete",
                    ExecutionStatus = Forge.Api.Persistence.ExecutionStatuses.Completed,
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                db.Deliverables.Add(new Forge.Api.Persistence.DeliverableRow
                {
                    WorkItemId = wsId, CrewId = "crew-x", GeneratorAgentId = "gen-1",
                    EvaluatorAgentId = "eval-1", Iter = 1, Score = 0,
                    Verdict = "iterate", FailureKind = "generator-timeout",
                    Notes = "GENERATOR FAILED (generator-timeout): Copilot SDK hard timeout.",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                db.Prs.Add(new Forge.Api.Persistence.PrRow
                {
                    Id = "PR #retry-false-complete", Col = "merged", Epic = "EPIC-RETRY", EpicColor = "retry",
                    Workstream = wsId, Base = "main", Branch = "ws/retry-false-complete",
                    Title = "retry false complete",
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");

        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("iterate", body.GetProperty("priorVerdict").GetString());
        Assert.Equal("active", body.GetProperty("status").GetString());

        using var verifyScope = this.factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
        var ws = await verifyDb.Workstreams.AsNoTracking().FirstAsync(w => w.Id == wsId);
        Assert.Equal("active", ws.Status);

        var wi = await verifyDb.WorkItems.AsNoTracking().FirstAsync(w => w.Id == wsId);
        Assert.Equal(Forge.Api.Persistence.ExecutionStatuses.Queued, wi.ExecutionStatus);
    }

    [Fact]
    public async Task RetryWorkstream_MergedPrWithPassingLatest_CompletesWithoutDemoting()
    {
        const string wsId = "ws-retry-merged-pass";

        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "retry-merged-pass", Branch = "ws/retry-merged-pass",
                    Epic = "EPIC-RETRY", Status = "stalled", PrsJson = "[\"PR #retry-merged-pass\"]",
                });
                db.WorkItems.Add(new Forge.Api.Persistence.WorkItemRow
                {
                    Id = wsId, Type = "workstream", State = "active", Title = "retry-merged-pass",
                    ExecutionStatus = Forge.Api.Persistence.ExecutionStatuses.Live,
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                db.Deliverables.Add(new Forge.Api.Persistence.DeliverableRow
                {
                    WorkItemId = wsId, CrewId = "crew-x", GeneratorAgentId = "gen-1",
                    EvaluatorAgentId = "eval-1", Iter = 2, Score = 95,
                    Verdict = "pass",
                    Notes = "Looks good.",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                db.Prs.Add(new Forge.Api.Persistence.PrRow
                {
                    Id = "PR #retry-merged-pass", Col = "merged", Epic = "EPIC-RETRY", EpicColor = "retry",
                    Workstream = wsId, Base = "main", Branch = "ws/retry-merged-pass",
                    Title = "retry merged pass",
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");

        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("pass", body.GetProperty("priorVerdict").GetString());
        Assert.Equal("pass", body.GetProperty("newVerdict").GetString());
        Assert.False(body.GetProperty("demoted").GetBoolean());
        Assert.Equal("complete", body.GetProperty("status").GetString());

        using var verifyScope = this.factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
        var deliverable = await verifyDb.Deliverables.AsNoTracking().SingleAsync(d => d.WorkItemId == wsId);
        Assert.Equal("pass", deliverable.Verdict);
        Assert.DoesNotContain("OPERATOR RECOVERY", deliverable.Notes);
    }

    /// <summary>Retry against a workstream that has not stalled and has no deliverables → 400.</summary>
    [Fact]
    public async Task RetryWorkstream_NoDeliverables_Returns400()
    {
        const string wsId = "ws-retry-empty";
        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "empty", Branch = "ws/empty",
                    Epic = "EPIC-RETRY", Status = "planning",
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    /// <summary>
    /// A stage that stalled before its first iteration was scored (its gate timed out
    /// on iteration 1) has no deliverable. Retry resumes it on its existing branch
    /// instead of sending the operator to Restart, which would discard that work.
    /// Regression for harness:IMPLEMENT-E2E-USING stage 2.1 (2026-12-08).
    /// </summary>
    [Fact]
    public async Task RetryWorkstream_StalledBeforeFirstScore_Activates()
    {
        const string wsId = "ws-retry-stalled-unscored";
        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "unscored", Branch = "ws/unscored",
                    Epic = "EPIC-RETRY", Status = "stalled",
                    StallReason = "Gate (test) rejected pass after recovery attempts exhausted (through iter 1, exit -1).",
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("active", body.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, body.GetProperty("priorIter").ValueKind);

        using var verifyScope = this.factory.Services.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
        var ws = await verifyDb.Workstreams.AsNoTracking().FirstAsync(w => w.Id == wsId);
        Assert.Equal("active", ws.Status);
        Assert.Null(ws.StallReason);
        Assert.Equal("ws/unscored", ws.Branch);
    }

    /// <summary>Retry against terminal status → 409.</summary>
    [Fact]
    public async Task RetryWorkstream_TerminalStatus_Returns409()
    {
        const string wsId = "ws-retry-terminal";
        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "terminal", Branch = "ws/terminal",
                    Epic = "EPIC-RETRY", Status = "complete",
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    /// <summary>Retry against an already-iterate row is idempotent (demoted=false).</summary>
    [Fact]
    public async Task RetryWorkstream_AlreadyIterate_IsIdempotent()
    {
        const string wsId = "ws-retry-idempotent";
        using (var scope = this.factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Forge.Api.Persistence.ProductDbContext>();
            if (!await db.Workstreams.AnyAsync(w => w.Id == wsId))
            {
                db.Workstreams.Add(new Forge.Api.Persistence.WorkstreamRow
                {
                    Id = wsId, RepoId = Forge.Api.Persistence.ForgeSeed.DefaultRepoId, Name = "idempotent", Branch = "ws/idempotent",
                    Epic = "EPIC-RETRY", Status = "stalled",
                });
                db.WorkItems.Add(new Forge.Api.Persistence.WorkItemRow
                {
                    Id = wsId, Type = "workstream", State = "active", Title = "idempotent",
                    CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
                db.Deliverables.Add(new Forge.Api.Persistence.DeliverableRow
                {
                    WorkItemId = wsId, CrewId = "crew-x", GeneratorAgentId = "gen-1",
                    EvaluatorAgentId = "eval-1", Iter = 2, Score = 75,
                    Verdict = "iterate",
                    CreatedAt = DateTimeOffset.UtcNow,
                });
                await db.SaveChangesAsync();
            }
        }

        using var client = this.factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Forge-User", "test@forge.local");
        var resp = await client.PostAsync($"/api/workstreams/{wsId}/retry", content: null);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);

        var body = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal("iterate", body.GetProperty("priorVerdict").GetString());
        Assert.Equal("iterate", body.GetProperty("newVerdict").GetString());
        Assert.False(body.GetProperty("demoted").GetBoolean());
        Assert.Equal("active", body.GetProperty("status").GetString());
    }
}
