// -----------------------------------------------------------------------
// <copyright file="PlanAuthorship.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System.Text.Json;
using System.Text.RegularExpressions;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Tells an operator's revision of a plan stage apart from the edits Forge's own PRs
/// make to it.
///
/// <para>The text of a stage on the base branch changes for two kinds of reasons:</para>
/// <list type="bullet">
/// <item><b>Forge's own PRs</b> for the story: a workstream's PR records its evidence in
/// the stage it built (and in others: a lab retarget rewrites addresses across the plan),
/// an amend's PR does the same, and the plan agent's revision PR settles reported plan
/// gaps (<see cref="PlanGaps"/>, which notifies the stages it affects when it merges).</item>
/// <item><b>The operator's revision</b>: a commit or PR Forge did not open.</item>
/// </list>
/// <para>Only the second is something the operator reviews and applies
/// (<see cref="PlanRevisionService"/>) and the scheduler holds for them
/// (<see cref="PlanReconciler"/>). Comparing a workstream's stage hash with the current
/// one could not tell them apart: every finished stage whose own PR recorded its
/// evidence came back as "revised", and the review offered an amend of work that had
/// just shipped (hci:HUB-E2E, 2026-12-09: 19 finished stages relisted, one of them with
/// its amend still running).</para>
///
/// <para>How: walk the plan file's first-parent history on the base branch, newest
/// first, back to the commit where the stage read as the workstream last took it. Each
/// commit in between that changed the stage is credited by the PR number in its subject
/// (<c>… (#75)</c>, <c>Merge pull request #75</c>, <c>Merged PR 75:</c>) or by the branch
/// it merged. Forge's PRs are the ones recorded for this story's workstreams and plan
/// docs. When the walk does not reach the stage as taken, or a commit cannot be
/// credited to Forge, the change counts as the operator's: the review shows it rather
/// than hiding it.</para>
/// </summary>
public sealed class PlanAuthorship
{
    /// <summary>How far back the walk reads; a stage taken earlier than this counts as revised.</summary>
    public const int MaxCommits = 400;

    private static readonly Regex PrNumberInSubject = new(
        @"\(#(?<n>\d+)\)\s*$|^Merge pull request #(?<n>\d+)\b|^Merged PR (?<n>\d+):",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex MergedBranchInSubject = new(
        @"^Merge (?:remote-tracking )?branch '(?:origin/)?(?<b>[^']+)'",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex PrNumberInId = new(@"[#!](?<n>\d+)\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IStoryGitOps git;
    private readonly RepoRow? repo;
    private readonly string baseBranch;
    private readonly string planPath;
    private readonly HashSet<string> forgePrNumbers;
    private readonly HashSet<string> forgeBranches;
    private readonly Dictionary<string, IReadOnlyDictionary<string, PlanParser.CanonicalStage>> stagesAt = new(StringComparer.Ordinal);
    private IReadOnlyList<FileCommit>? commits;

    private PlanAuthorship(
        IStoryGitOps git, RepoRow? repo, string baseBranch, string planPath, HashSet<string> forgePrNumbers, HashSet<string> forgeBranches)
    {
        this.git = git;
        this.repo = repo;
        this.baseBranch = baseBranch;
        this.planPath = planPath;
        this.forgePrNumbers = forgePrNumbers;
        this.forgeBranches = forgeBranches;
    }

    /// <summary>The PR numbers Forge opened for this story (as text), for tests and logs.</summary>
    public IReadOnlyCollection<string> ForgePrNumbers => this.forgePrNumbers;

    /// <summary>Collect the PRs and branches Forge used for <paramref name="spawn"/>'s story.</summary>
    public static async Task<PlanAuthorship> ForSpawnAsync(
        ProductDbContext db, IStoryGitOps git, StorySpawnRow spawn, RepoRow? repo, string baseBranch, string planPath, CancellationToken ct)
    {
        var rows = await db.Workstreams.AsNoTracking()
            .Where(w => w.StorySpawnId == spawn.Id)
            .Select(w => new { w.Id, w.Branch, w.PrsJson })
            .ToListAsync(ct);
        var rowIds = rows.Select(r => r.Id).ToList();
        var docPrefix = $"plan-doc:{spawn.Id}:";

        var prIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in rows)
        {
            foreach (var id in ReadIds(r.PrsJson))
            {
                prIds.Add(id);
            }
        }

        var recorded = await db.Prs.AsNoTracking()
            .Where(p => (p.WorkItemId != null && (p.WorkItemId == spawn.StoryId || rowIds.Contains(p.WorkItemId) || p.WorkItemId.StartsWith(docPrefix)))
                || rowIds.Contains(p.Workstream))
            .Select(p => new { p.Id, p.RepoId })
            .ToListAsync(ct);
        foreach (var p in recorded)
        {
            // PR numbers are per repo; the plan lives in the spawn's repo.
            if (!string.IsNullOrEmpty(p.RepoId) && !string.IsNullOrEmpty(spawn.RepoId)
                && !string.Equals(p.RepoId, spawn.RepoId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            prIds.Add(p.Id);
        }

        var numbers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in prIds)
        {
            var m = PrNumberInId.Match(id);
            if (m.Success)
            {
                numbers.Add(m.Groups["n"].Value);
            }
        }

        var branches = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in rows.Where(r => !string.IsNullOrEmpty(r.Branch)))
        {
            branches.Add(r.Branch);
        }

        if (!string.IsNullOrEmpty(spawn.PlanBranch))
        {
            branches.Add(spawn.PlanBranch);
        }

        return new PlanAuthorship(git, repo, baseBranch, planPath, numbers, branches);
    }

    /// <summary>Whether <paramref name="commit"/> is the merge of a PR or branch Forge opened for this story.</summary>
    public bool IsForge(FileCommit commit)
    {
        var pr = PrNumberInSubject.Match(commit.Subject);
        if (pr.Success)
        {
            return this.forgePrNumbers.Contains(pr.Groups["n"].Value);
        }

        var merged = MergedBranchInSubject.Match(commit.Subject);
        return merged.Success && this.forgeBranches.Contains(merged.Groups["b"].Value);
    }

    /// <summary>
    /// Whether every change to stage <paramref name="stageAnchor"/> since it read as
    /// <paramref name="taken"/> (a <see cref="PlanScope.Hash"/> of the brief built by
    /// <paramref name="scopeOf"/>) came from Forge's own PRs. False when an operator's
    /// commit changed it, or when the history does not reach the stage as taken.
    /// </summary>
    public async Task<bool> OnlyForgeChangedAsync(
        string stageAnchor, string? taken, Func<PlanParser.CanonicalStage, string?> scopeOf, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(taken))
        {
            return false;
        }

        var history = await this.CommitsAsync(ct);
        if (history.Count == 0)
        {
            return false;
        }

        var after = await this.ScopeAtAsync(history[0].Sha, stageAnchor, scopeOf, ct);
        for (var i = 0; i < history.Count; i++)
        {
            if (string.Equals(after, taken, StringComparison.Ordinal))
            {
                return true;
            }

            if (i + 1 >= history.Count)
            {
                // The file's first commit, or the end of the window: the stage as taken
                // is not in the history read.
                return false;
            }

            var before = await this.ScopeAtAsync(history[i + 1].Sha, stageAnchor, scopeOf, ct);
            if (!string.Equals(before, after, StringComparison.Ordinal) && !this.IsForge(history[i]))
            {
                return false;
            }

            after = before;
        }

        return false;
    }

    private static IEnumerable<string> ReadIds(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Array.Empty<string>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private async Task<IReadOnlyList<FileCommit>> CommitsAsync(CancellationToken ct) =>
        this.commits ??= await this.git.ListFileCommitsAsync(this.repo, this.baseBranch, this.planPath, MaxCommits, ct);

    private async Task<string?> ScopeAtAsync(
        string sha, string stageAnchor, Func<PlanParser.CanonicalStage, string?> scopeOf, CancellationToken ct)
    {
        if (!this.stagesAt.TryGetValue(sha, out var stages))
        {
            var text = await this.git.ReadFileAtCommitAsync(this.repo, sha, this.planPath, ct);
            var map = new Dictionary<string, PlanParser.CanonicalStage>(StringComparer.Ordinal);
            if (!string.IsNullOrEmpty(text))
            {
                try
                {
                    foreach (var s in PlanParser.Parse(text).AllStages())
                    {
                        map.TryAdd(s.Anchor, s);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // An old revision that no longer parses has no stages to compare.
                }
            }

            stages = map;
            this.stagesAt[sha] = stages;
        }

        if (!stages.TryGetValue(stageAnchor, out var stage))
        {
            return null;
        }

        var scope = scopeOf(stage);
        return scope is null ? null : PlanScope.Hash(scope);
    }
}
