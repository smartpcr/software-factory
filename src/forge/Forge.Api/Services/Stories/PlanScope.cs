// -----------------------------------------------------------------------
// <copyright file="PlanScope.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// The scope of a plan stage: what its brief asks for, without the progress that
/// stage PRs record in the plan. A stage PR ticks its own boxes and appends dated
/// evidence ("-- done 2026-12-07 PST: ...", "Status 2026-12-08: ..."); neither is a
/// revision of the stage. <see cref="Hash"/> ignores both, so only a change to what
/// the stage asks for is a plan revision the workstream has not taken on yet
/// (<see cref="PlanRevisionService"/>).
/// </summary>
public static class PlanScope
{
    // Dated progress and evidence that stage PRs append to a step. Everything from
    // the first marker to the end of the line is progress, not scope.
    private static readonly Regex Evidence = new(
        @"(\s+--\s+(done|blocked|pass|passed|open|fail|failed)\s+\d{4}-\d{2}-\d{2}"
        + @"|\s*\(?\b(Status|Done|Rechecked|Passed|Re-run|Revised|Checked)\s+\d{4}-\d{2}-\d{2}).*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Tick = new(@"^-\s*\[[ xX]\]\s*", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex InlineTick = new(@"`\[[xX ]\]\s", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex StageNumber = new(@"\bStage \d+\.\d+\b", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>
    /// Normalized scope lines of a workstream brief (the reconciler's stage or E2E
    /// description): tick marks and dated evidence removed, stage numbers dropped (a
    /// stage inserted earlier renumbers the rest without changing their scope),
    /// blank lines dropped, whitespace collapsed.
    /// </summary>
    public static IReadOnlyList<string> Lines(string? brief)
    {
        var lines = new List<string>();
        if (string.IsNullOrWhiteSpace(brief))
        {
            return lines;
        }

        foreach (var raw in brief.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            line = Tick.Replace(line, "- ");
            line = InlineTick.Replace(line, "`[ ] ");
            line = Evidence.Replace(line, string.Empty);
            line = StageNumber.Replace(line, "Stage");
            line = Spaces.Replace(line, " ").Trim();
            if (line.Length > 0)
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    /// <summary>Scope hash of a brief: SHA-256 (first 16 hex chars) of its <see cref="Lines"/>.</summary>
    public static string Hash(string? brief)
    {
        var joined = string.Join("\n", Lines(brief));
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        return Convert.ToHexString(bytes)[..16].ToLowerInvariant();
    }

    /// <summary>One line of a scope diff: <c>-</c> removed, <c>+</c> added.</summary>
    public sealed record DiffLine(char Op, string Text);

    /// <summary>
    /// Line diff between two briefs' scope lines (longest common subsequence),
    /// returning only the removed and added lines in order. Briefs are short (a
    /// stage has at most 20 steps), so the quadratic table is cheap.
    /// </summary>
    public static IReadOnlyList<DiffLine> Diff(string? before, string? after)
    {
        var a = Lines(before);
        var b = Lines(after);
        var lcs = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
        {
            for (var j = b.Count - 1; j >= 0; j--)
            {
                lcs[i, j] = string.Equals(a[i], b[j], StringComparison.Ordinal)
                    ? lcs[i + 1, j + 1] + 1
                    : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
            }
        }

        var diff = new List<DiffLine>();
        int x = 0, y = 0;
        while (x < a.Count && y < b.Count)
        {
            if (string.Equals(a[x], b[y], StringComparison.Ordinal))
            {
                x++;
                y++;
            }
            else if (lcs[x + 1, y] >= lcs[x, y + 1])
            {
                diff.Add(new DiffLine('-', a[x++]));
            }
            else
            {
                diff.Add(new DiffLine('+', b[y++]));
            }
        }

        while (x < a.Count)
        {
            diff.Add(new DiffLine('-', a[x++]));
        }

        while (y < b.Count)
        {
            diff.Add(new DiffLine('+', b[y++]));
        }

        return diff;
    }
}
