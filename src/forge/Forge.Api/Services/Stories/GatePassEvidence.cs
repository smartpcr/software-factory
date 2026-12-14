// -----------------------------------------------------------------------
// <copyright file="GatePassEvidence.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// The last per-iteration gate chain that passed for a work item: the commit it
/// ran on and the commands it ran. The evaluator is shown it while the worktree
/// still holds that code, so it does not have to run the gates again to learn
/// their result.
/// <para>
/// Before this the review prompt carried a gate result only when a gate failed.
/// harness:DSH-M5 stage 2.4, 2026-12-13: Forge's build gate passed at 4:32 PM
/// (975 seconds) and its test gate at 4:40 PM on commit 0e6532d5. The evaluator,
/// told nothing, ran the 15-minute build gate itself; its turn was ended after
/// 14 minutes of waiting and its answer could not be parsed (score 0). The next
/// two reviews kept "provide a completed passing result" open at score 88, the
/// generator had nothing left to change, and the stage stopped at 5:17 PM for
/// three iterations without a file change.
/// </para>
/// </summary>
/// <param name="HeadSha">The commit the chain ran on.</param>
/// <param name="Iter">The iteration whose chain it was, when known.</param>
/// <param name="BuildCommand">The build gate command, or null when none is configured.</param>
/// <param name="TestCommand">The test gate command, or null when none is configured.</param>
public sealed record GatePassEvidence(string HeadSha, int? Iter, string? BuildCommand, string? TestCommand)
{
    /// <summary>The transcript event that records a passed chain and its commit.</summary>
    public const string Kind = "task.gate.chain-passed";

    /// <summary>Events that mean a later gate run failed, so an older pass no longer stands.</summary>
    public static readonly IReadOnlyList<string> FailureKinds = new[]
    {
        "task.gate-failed.detected",
        "task.build-gate.failed",
        "task.quality-gate.failed",
        "task.test-gate.failed",
    };

    /// <summary>
    /// The review prompt section that states the pass, or null when there is
    /// nothing to state: no pass on record, no gate command, or a worktree head
    /// that is neither the commit the chain ran on nor
    /// <paramref name="recordsOnlyHeadSha"/> (the head Forge skipped the gates
    /// for because everything since the pass is a record).
    /// </summary>
    /// <param name="pass">The last passed chain, or null.</param>
    /// <param name="headSha">The worktree's current head.</param>
    /// <param name="recordsOnlyHeadSha">The head covered by a records-only gate skip, or null.</param>
    public static string? EvaluatorNote(GatePassEvidence? pass, string? headSha, string? recordsOnlyHeadSha = null)
    {
        if (pass is null || string.IsNullOrWhiteSpace(pass.HeadSha) || string.IsNullOrWhiteSpace(headSha))
        {
            return null;
        }

        var hasBuild = !string.IsNullOrWhiteSpace(pass.BuildCommand);
        var hasTest = !string.IsNullOrWhiteSpace(pass.TestCommand);
        if (!hasBuild && !hasTest)
        {
            return null;
        }

        var sameCommit = SameCommit(headSha, pass.HeadSha);
        var recordsSince = !sameCommit && SameCommit(headSha, recordsOnlyHeadSha);
        if (!sameCommit && !recordsSince)
        {
            return null;
        }

        var sb = new StringBuilder();
        sb.AppendLine("## Gate status — GROUND TRUTH (from Forge's per-iteration gate chain)");
        sb.AppendLine();
        sb.Append("Forge ran its gate chain on commit `").Append(Short(pass.HeadSha)).Append('`');
        if (pass.Iter is { } iter)
        {
            sb.Append(" in iteration ").Append(iter);
        }

        sb.AppendLine(" and no stage failed.");
        sb.AppendLine(recordsSince
            ? $"The worktree head is now `{Short(headSha)}`; the commits since that run changed only records (lane evidence), no code."
            : "The worktree head is still that commit.");
        sb.AppendLine();
        if (hasBuild)
        {
            sb.Append("- Build gate: `").Append(pass.BuildCommand!.Trim()).AppendLine("`");
        }

        if (hasTest)
        {
            sb.Append("- Test gate: `").Append(pass.TestCommand!.Trim())
                .AppendLine("` (Forge may narrow it to the changed modules or the impacted tests, or skip it when no test is impacted; the log shows what ran)");
        }

        sb.AppendLine();
        sb.AppendLine("The logs are the newest `build-*` and `test-*` files under `.forge/logs/` in the worktree.");
        sb.AppendLine("Take this as the result of Forge's own run of those commands, whether or not your tools can open the logs.");
        sb.AppendLine("Do not run the same commands again to confirm it: a full run can outlast your review turn,");
        sb.AppendLine("and a review that ends without its JSON verdict is scored 0. Do not list \"provide a passing");
        sb.AppendLine("run\" of these commands as an open item. Checks of your own choosing are unaffected.");
        sb.AppendLine();
        return sb.ToString();
    }

    /// <summary>Reads a <see cref="Kind"/> event's payload; null when it names no commit.</summary>
    /// <param name="payloadJson">The event payload.</param>
    public static GatePassEvidence? Parse(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var sha = Text(root, "headSha");
            if (string.IsNullOrWhiteSpace(sha))
            {
                return null;
            }

            int? iter = root.TryGetProperty("iter", out var i) && i.ValueKind == JsonValueKind.Number && i.TryGetInt32(out var n)
                ? n
                : null;
            return new GatePassEvidence(sha, iter, Text(root, "buildCommand"), Text(root, "testCommand"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The passed chain a new run of <paramref name="workItemId"/> can still rely
    /// on: the newest gate event when it is a pass, null when a gate failed after it
    /// or none is recorded. The caller still compares the commit with the worktree.
    /// </summary>
    /// <param name="db">The product database.</param>
    /// <param name="workItemId">The work item.</param>
    /// <param name="ct">Cancels the read.</param>
    public static async Task<GatePassEvidence?> FindLatestAsync(ProductDbContext db, string workItemId, CancellationToken ct)
    {
        var kinds = FailureKinds.Append(Kind).ToList();
        var row = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && kinds.Contains(e.Kind))
            .OrderByDescending(e => e.Id)
            .FirstOrDefaultAsync(ct);
        return row is null || !string.Equals(row.Kind, Kind, StringComparison.Ordinal) ? null : Parse(row.PayloadJson);
    }

    private static bool SameCommit(string? a, string? b) =>
        !string.IsNullOrWhiteSpace(a) && !string.IsNullOrWhiteSpace(b)
        && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string Short(string sha) => sha.Trim() is { Length: > 8 } s ? s[..8] : sha.Trim();

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}