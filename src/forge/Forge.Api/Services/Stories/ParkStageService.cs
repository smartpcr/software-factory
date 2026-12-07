// -----------------------------------------------------------------------
// <copyright file="ParkStageService.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using Forge.Api.Persistence;
using Forge.Api.Services;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Follows through on a park answer that waits for product work nobody owns. Before
/// this, such an answer only stalled the workstream: harness:DSH-M4 stage 10.2 was
/// parked on "Pause until a product workstream wires it" (2026-12-06) while no stage
/// in the plan did that work, so it would have waited forever.
///
/// <para>When the asking agent attached a <see cref="QuestionOptions.ParkStageProposal"/>
/// to the chosen park option, <see cref="LandAsync"/> adds the stage to the
/// implementation plan (<see cref="ParkStagePlan"/>) through a PR into the branch the
/// plan lives on, merges it when the spawn auto-merges, and reconciles so the stage
/// becomes a workstream and the parked stage depends on it. <see cref="ReleaseAsync"/>
/// retries the parked workstream once the new stage and its E2E are complete.</para>
///
/// <para>State lives on the question (<see cref="QuestionOptions.ParkStageState"/>), so
/// each step runs once: a landed stage is not proposed again, and a workstream is
/// retried once.</para>
/// </summary>
public sealed class ParkStageService
{
    private readonly IServiceScopeFactory scopes;
    private readonly IStoryGitOps git;
    private readonly IStoryProviderOps provider;
    private readonly PlanReconciler reconciler;
    private readonly ILogger<ParkStageService>? logger;

    public ParkStageService(
        IServiceScopeFactory scopes,
        IStoryGitOps git,
        IStoryProviderOps provider,
        PlanReconciler reconciler,
        ILogger<ParkStageService>? logger = null)
    {
        this.scopes = scopes;
        this.git = git;
        this.provider = provider;
        this.reconciler = reconciler;
        this.logger = logger;
    }

    /// <summary>
    /// Add the stages proposed with the park answers in force on <paramref name="workstreamId"/>.
    /// Returns a sentence for the stall reason naming what Forge did, or null when no
    /// answer carried a proposal. Never throws for a landing failure: the failure is
    /// recorded on the question and named in the returned sentence, and the workstream
    /// stays parked as before.
    /// </summary>
    public async Task<string?> LandAsync(string workstreamId, CancellationToken ct)
    {
        using var scope = this.scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var ws = await db.Workstreams.FirstOrDefaultAsync(w => w.Id == workstreamId, ct);
        if (ws?.StorySpawnId is null || string.IsNullOrEmpty(ws.PlanAnchor)) return null;
        var spawn = await db.StorySpawns.FirstOrDefaultAsync(s => s.Id == ws.StorySpawnId, ct);
        if (spawn is null) return null;

        var rows = await db.DeliverableQuestions.Where(q => q.WorkItemId == workstreamId).ToListAsync(ct);
        var notes = new List<string>();
        var merged = false;
        foreach (var byId in rows.GroupBy(q => q.ExternalId, StringComparer.OrdinalIgnoreCase))
        {
            var latest = byId.OrderByDescending(q => q.Iter).ThenByDescending(q => q.Id).First();
            var answer = latest.Answer?.Trim();
            if (string.IsNullOrEmpty(answer)) continue;
            var proposal = byId.OrderByDescending(q => q.Id)
                .Select(q => QuestionOptions.ReadParkStage(q.ExplanationJson))
                .FirstOrDefault(p => p is not null && string.Equals(p.Choice, answer, StringComparison.OrdinalIgnoreCase));
            if (proposal is null) continue;

            var prior = StateOf(byId);
            if (prior is { Error: null, Anchor: not null })
            {
                notes.Add(Describe(proposal, prior));
                continue;
            }

            var state = await this.TryLandAsync(db, spawn, ws.PlanAnchor, latest.ExternalId, proposal, ct);
            latest.ExplanationJson = QuestionOptions.WithParkStageState(latest.ExplanationJson, state);
            merged |= state.Merged;
            notes.Add(Describe(proposal, state));
        }

        if (notes.Count == 0) return null;
        await db.SaveChangesAsync(ct);
        if (merged)
        {
            try
            {
                await this.reconciler.ReconcileAsync(spawn.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                this.logger?.LogWarning(ex, "Park stage: reconcile after landing failed for {SpawnId}; the scheduler retries it.", spawn.Id);
            }
        }
        return string.Join(" ", notes);
    }

    /// <summary>
    /// Retry each parked workstream of <paramref name="spawnId"/> whose park-answer stages
    /// are all complete with their E2E. Returns the workstreams retried.
    /// </summary>
    public async Task<IReadOnlyList<string>> ReleaseAsync(string spawnId, CancellationToken ct)
    {
        using var scope = this.scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var stalled = await db.Workstreams
            .Where(w => w.StorySpawnId == spawnId && w.Status == WorkstreamStatuses.Stalled)
            .ToListAsync(ct);
        if (stalled.Count == 0) return Array.Empty<string>();
        var ids = stalled.Select(w => w.Id).ToList();
        var questions = await db.DeliverableQuestions.Where(q => ids.Contains(q.WorkItemId)).ToListAsync(ct);
        var byAnchor = await db.Workstreams
            .Where(w => w.StorySpawnId == spawnId && w.PlanAnchor != null)
            .Select(w => new { w.PlanAnchor, w.Status })
            .ToListAsync(ct);

        var retried = new List<string>();
        foreach (var ws in stalled)
        {
            var pending = questions.Where(q => q.WorkItemId == ws.Id)
                .GroupBy(q => q.ExternalId, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Latest: g.OrderByDescending(q => q.Iter).ThenByDescending(q => q.Id).First(), State: StateOf(g)))
                .Where(p => p.State is { Error: null, Anchor: not null, RetriedAt: null })
                .ToList();
            if (pending.Count == 0) continue;
            if (!pending.All(p => IsDone(byAnchor.Select(b => (b.PlanAnchor!, b.Status)), p.State!.Anchor!))) continue;

            var actor = pending.Select(p => p.Latest.AnsweredBy).FirstOrDefault(a => !string.IsNullOrEmpty(a)) ?? "forge";
            var actions = scope.ServiceProvider.GetRequiredService<IOperatorActionService>() as OperatorActionService;
            if (actions is null) return retried;
            var outcome = await actions.RetryAuthorizedAsync(ws.Id, actor, ct);
            if (!outcome.Ok)
            {
                this.logger?.LogWarning("Park stage: retry of {WsId} after its stages completed was refused: {Outcome}", ws.Id, outcome);
                continue;
            }

            var now = DateTimeOffset.UtcNow;
            foreach (var p in pending)
            {
                p.Latest.ExplanationJson = QuestionOptions.WithParkStageState(p.Latest.ExplanationJson, p.State! with { RetriedAt = now });
            }
            await db.SaveChangesAsync(ct);
            this.logger?.LogInformation("Park stage: retried {WsId}; the stages it waited for are complete ({Anchors}).",
                ws.Id, string.Join(", ", pending.Select(p => p.State!.Anchor)));
            retried.Add(ws.Id);
        }
        return retried;
    }

    /// <summary>A stage is done when its row is complete and so is its E2E row, if it has one.</summary>
    internal static bool IsDone(IEnumerable<(string Anchor, string? Status)> rows, string anchor)
    {
        var list = rows.ToList();
        var impl = list.FirstOrDefault(r => r.Anchor == anchor);
        if (impl.Anchor is null || impl.Status != "complete") return false;
        var e2e = list.FirstOrDefault(r => r.Anchor == CrewStoryArtifactStrategy.QaE2eAnchorFor(anchor));
        return e2e.Anchor is null || e2e.Status == "complete";
    }

    private static QuestionOptions.ParkStageState? StateOf(IEnumerable<DeliverableQuestionRow> rows) =>
        rows.OrderByDescending(q => q.Id).Select(q => QuestionOptions.ReadParkStageState(q.ExplanationJson)).FirstOrDefault(s => s is not null);

    private static string Describe(QuestionOptions.ParkStageProposal proposal, QuestionOptions.ParkStageState state) => state switch
    {
        { Error: { } error } => $"Forge could not add the stage '{proposal.Title}' to the plan: {error}.",
        { PrId: null } => $"The plan already has the stage '{proposal.Title}'; this workstream retries itself when it and its E2E complete.",
        { Merged: true } => $"Forge added the stage '{proposal.Title}' to the plan ({state.PrId}, merged); this workstream retries itself when it and its E2E complete.",
        _ => $"Forge opened {state.PrId} adding the stage '{proposal.Title}' to the plan; merge it, and this workstream retries itself when the stage and its E2E complete.",
    };

    private async Task<QuestionOptions.ParkStageState> TryLandAsync(
        ProductDbContext db, StorySpawnRow spawn, string parkedAnchor, string questionId, QuestionOptions.ParkStageProposal proposal, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        try
        {
            var repo = spawn.RepoId is null ? null : await db.Repos.AsNoTracking().FirstOrDefaultAsync(r => r.Id == spawn.RepoId, ct);
            if (repo is null) return new(null, null, false, now, null, "the story has no repository");
            var planPath = $"{StoryPaths.PlanDocDir(repo.PlanDocBaseDir, spawn.StoryId)}/implementation-plan.md";

            // Edit the plan where the reconciler reads it: the plan branch until the plan
            // PR merges, then the base branch (PlanReconciler.ReconcileAsync).
            var target = PlanDocStateHelpers.FindDocBranch(spawn, "implementation-plan");
            var planMd = await this.git.ReadFileAsync(repo, target, planPath, ct);
            if (planMd is null)
            {
                target = string.IsNullOrEmpty(spawn.BaseBranch) ? "main" : spawn.BaseBranch;
                planMd = await this.git.ReadFileAsync(repo, target, planPath, ct);
            }
            if (planMd is null) return new(null, null, false, now, null, $"{planPath} is on neither the plan branch nor the base");

            var edit = ParkStagePlan.Insert(planMd, parkedAnchor, proposal, questionId);
            if (edit.Error is not null) return new(null, null, false, now, null, edit.Error);
            if (!edit.Changed) return new(edit.StageAnchor, null, false, now, null, null);

            var slug = PlanParser.Slug(questionId);
            var branch = $"forge/park-stage/{StoryPaths.Safe(spawn.StoryId)}/{slug}";
            await this.git.EnsureBranchAsync(repo, branch, target, ct);
            await this.git.CommitFilesAsync(
                repo, branch, $"park-stage-{StoryPaths.Safe(spawn.StoryId)}-{slug}",
                new Dictionary<string, string> { [planPath] = edit.PlanMarkdown! },
                $"[docs] add stage '{proposal.Title}' for the answer to {questionId}", ct);
            var prId = await this.provider.OpenPrAsync(new StoryPrRequest(
                Branch: branch,
                BaseBranch: target,
                Title: $"[docs] {spawn.StoryId}: add stage '{proposal.Title}'",
                Body: PrBody(parkedAnchor, questionId, proposal),
                Repo: repo,
                WorkItemId: null,
                Workstream: null,
                Epic: spawn.StoryId,
                AutoMerge: spawn.AutoMerge), ct);
            var merged = false;
            if (spawn.AutoMerge)
            {
                // Same pair as the orchestrator's ApproveAndMergeAsync: the provider
                // merges the PR, the git merge brings the clone's base up to date.
                await this.provider.MergePrAsync(prId, ct);
                await this.git.MergeAsync(repo, branch, target, ct);
                merged = true;
            }
            await this.git.RemoveWorktreeAsync(repo, branch, ct);
            this.logger?.LogInformation(
                "Park stage: added {Anchor} for the answer to {QuestionId} on {Parked} ({PrId}, merged={Merged}).",
                edit.StageAnchor, questionId, parkedAnchor, prId, merged);
            return new(edit.StageAnchor, prId, merged, now, null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            this.logger?.LogWarning(ex, "Park stage: adding '{Title}' for {QuestionId} on {Parked} failed.", proposal.Title, questionId, parkedAnchor);
            return new(null, null, false, now, null, ex.Message);
        }
    }

    private static string PrBody(string parkedAnchor, string questionId, QuestionOptions.ParkStageProposal proposal) =>
        $"""
        ## Why

        Stage `{parkedAnchor}` asked `{questionId}`, and the operator answered "{proposal.Choice}". That answer waits for product work that no stage in the plan does, so Forge adds the stage the asking agent proposed.

        ## What this adds

        **{proposal.Title}**, at the end of the parked stage's phase, with the parked stage's own dependencies. The parked stage now depends on it, and Forge retries the parked workstream once this stage and its E2E complete.

        {string.Join("\n", proposal.Steps.Select(s => "- " + s))}

        🤖 Generated by Forge
        """;
}
