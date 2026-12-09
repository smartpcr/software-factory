// -----------------------------------------------------------------------
// <copyright file="DeferredGaps.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Work a stage passed without: each bullet of the evaluator's
/// <c>Deferred (outside this stage):</c> list on a passing verdict becomes a
/// local work item under the story, and the story does not close while one is
/// open.
/// <para>
/// Before this, a deferral lived only in the verdict notes. harness:DSH-M4
/// stage 7.3-e2e (2026-12-04) passed at 92 with its own suite red, deferring
/// tool timeouts, process cleanup, spill recovery and background jobs as
/// product gaps; no stage owned them, and three days later stage 10.5-e2e
/// found the same tests still failing on main.
/// </para>
/// <para>
/// The items are inert: no assignee, so the lead auto-dispatcher never runs
/// them. The operator closes one when the gap is fixed or accepted. Only
/// passes recorded from now on are tracked; earlier verdicts keep their notes.
/// </para>
/// </summary>
public static class DeferredGaps
{
    /// <summary>The <see cref="WorkItemRow.Type"/> of a deferred-gap item.</summary>
    public const string ItemType = "deferred";

    /// <summary>The heading the evaluator writes the list under (see ExternalBlockerReviewRule).</summary>
    public const string Heading = "Deferred (outside this stage):";

    private const int MaxTitle = 160;

    private static readonly string[] ClosedStates = { "closed", "resolved", "removed", "done" };

    private static readonly Regex Bullet = new(@"^\s*[-*]\s+(?:\[[ xX]\]\s+)?(?<text>.+)$", RegexOptions.Compiled);

    /// <summary>
    /// The bullets of the deferred list in <paramref name="notes"/>, each with
    /// its continuation lines joined. Empty when there is no list. The list
    /// ends at the first line that is neither a bullet nor indented
    /// continuation text (the "Why this score" or "Open question" line).
    /// </summary>
    /// <param name="notes">The verdict notes.</param>
    public static IReadOnlyList<string> Parse(string? notes)
    {
        var items = new List<string>();
        if (string.IsNullOrEmpty(notes)) return items;
        var start = notes.IndexOf(Heading, StringComparison.OrdinalIgnoreCase);
        if (start < 0) return items;

        StringBuilder? current = null;
        var headingLine = true;
        foreach (var raw in notes[(start + Heading.Length)..].Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (headingLine)
            {
                // Text after the heading on its line is a deferral only when it
                // is a bullet ("... stage): - X"), never prose ("... stage): none").
                headingLine = false;
                var inline = Bullet.Match(line.Trim());
                if (inline.Success) current = new StringBuilder(inline.Groups["text"].Value.Trim());
                continue;
            }

            if (line.Trim().Length == 0)
            {
                if (current is not null) Flush();
                continue;
            }

            var m = Bullet.Match(line);
            if (m.Success)
            {
                if (current is not null) Flush();
                current = new StringBuilder(m.Groups["text"].Value.Trim());
                continue;
            }

            if (current is not null && char.IsWhiteSpace(line[0]))
            {
                current.Append(' ').Append(line.Trim());
                continue;
            }

            break;
        }

        if (current is not null) Flush();
        return items;

        void Flush()
        {
            var text = Regex.Replace(current!.ToString(), @"\s+", " ").Trim();
            if (text.Length > 0) items.Add(text);
            current = null;
        }
    }

    /// <summary>
    /// The item id for one deferral of a workstream: stable for the same text,
    /// so a later pass that repeats a deferral does not open it twice.
    /// </summary>
    /// <param name="workstreamId">The stage's workstream (and work item) id.</param>
    /// <param name="text">The deferral text.</param>
    public static string ItemId(string workstreamId, string text)
    {
        var normalized = Regex.Replace(text.ToLowerInvariant(), @"[^a-z0-9]+", " ").Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)))[..10].ToLowerInvariant();
        return $"{workstreamId}--deferred-{hash}";
    }

    /// <summary>
    /// Records the deferrals of a passing verdict of <paramref name="workItemId"/>
    /// as open items under its story. A work item that is not a story stage
    /// (no workstream row, or no parent story) records nothing. Returns the
    /// number of items opened.
    /// </summary>
    /// <param name="db">The product database.</param>
    /// <param name="workItemId">The stage's work item id.</param>
    /// <param name="iter">The passing iteration.</param>
    /// <param name="score">Its score.</param>
    /// <param name="notes">Its verdict notes.</param>
    /// <param name="ct">Cancels the database calls.</param>
    public static async Task<int> RecordAsync(
        ProductDbContext db, string workItemId, int iter, int score, string? notes, CancellationToken ct)
    {
        var deferrals = Parse(notes);
        if (deferrals.Count == 0) return 0;

        var ws = await db.Workstreams.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId, ct);
        var stage = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId, ct);
        if (ws is null || stage is null || string.IsNullOrEmpty(stage.ParentId)) return 0;

        var ids = deferrals.Select(d => ItemId(workItemId, d)).ToList();
        var existing = await db.WorkItems.Where(w => ids.Contains(w.Id)).Select(w => w.Id).ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var opened = 0;
        for (var i = 0; i < deferrals.Count; i++)
        {
            if (existing.Contains(ids[i])) continue;
            var text = deferrals[i];
            db.WorkItems.Add(new WorkItemRow
            {
                Id = ids[i],
                ParentId = stage.ParentId,
                FeatureRef = stage.FeatureRef ?? stage.ParentId,
                RepoId = stage.RepoId,
                Provider = "local",
                Track = stage.Track,
                Type = ItemType,
                State = "active",
                Title = text.Length > MaxTitle ? text[..(MaxTitle - 3)] + "..." : text,
                DescriptionMd =
                    $"Deferred by the evaluator when stage **{ws.Name}** (`{workItemId}`) passed at iteration {iter} "
                    + $"with score {score}:\n\n> {text}\n\n"
                    + "The stage shipped without this. The story does not close while this item is open: close it "
                    + "once the gap is fixed, or when you accept shipping without it.",
                Priority = "med",
                TagsJson = "[\"deferred-gap\"]",
                CreatedAt = now,
                UpdatedAt = now,
            });
            existing.Add(ids[i]);
            opened++;
        }

        if (opened > 0) await db.SaveChangesAsync(ct);
        return opened;
    }

    /// <summary>The open deferred-gap items under <paramref name="storyId"/>.</summary>
    /// <param name="db">The product database.</param>
    /// <param name="storyId">The story work item id.</param>
    /// <param name="ct">Cancels the query.</param>
    /// <summary>
    /// Closes the open deferred items of <paramref name="stageWorkstreamId"/> once
    /// <paramref name="verifiedBy"/>, an E2E re-run of that stage, passed with its
    /// scenarios green: they waited for exactly that. Saves nothing; returns the count.
    /// </summary>
    public static async Task<int> CloseForVerifiedStageAsync(
        ProductDbContext db, string stageWorkstreamId, string verifiedBy, CancellationToken ct)
    {
        var prefix = $"{stageWorkstreamId}--deferred-";
        var open = await db.WorkItems
            .Where(w => w.Type == ItemType && w.Id.StartsWith(prefix) && !ClosedStates.Contains(w.State))
            .ToListAsync(ct);
        var now = DateTimeOffset.UtcNow;
        foreach (var item in open)
        {
            item.State = "resolved";
            item.DescriptionMd += $"\n\nResolved {now:yyyy-MM-dd}: the E2E re-run `{verifiedBy}` passed with this stage's scenarios green.";
            item.UpdatedAt = now;
        }

        return open.Count;
    }

    public static Task<List<WorkItemRow>> OpenAsync(ProductDbContext db, string storyId, CancellationToken ct) =>
        db.WorkItems.AsNoTracking()
            .Where(w => w.ParentId == storyId && w.Type == ItemType && !ClosedStates.Contains(w.State))
            .OrderBy(w => w.Id)
            .ToListAsync(ct);
}