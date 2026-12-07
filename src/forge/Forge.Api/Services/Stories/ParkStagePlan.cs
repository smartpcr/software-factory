// -----------------------------------------------------------------------
// <copyright file="ParkStagePlan.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using System.Text;
using System.Text.RegularExpressions;
using Forge.Api.Services;

/// <summary>
/// The plan edit behind a park answer that waits for product work nobody owns: add
/// the proposed stage at the end of the parked stage's phase and make the parked
/// stage depend on it. The new stage takes the parked stage's own dependencies, so it
/// can start as soon as the parked stage could have, and it comes before the parked
/// stage in the dependency order, so the edit cannot create a cycle. Pure text in,
/// text out; <see cref="ParkStageService"/> lands the result.
/// </summary>
public static class ParkStagePlan
{
    /// <summary>The edited plan and the new stage's anchor, or why the edit was refused.</summary>
    public sealed record Result(string? PlanMarkdown, string? StageAnchor, bool Changed, string? Error)
    {
        public static Result Refused(string error) => new(null, null, false, error);
    }

    private static readonly Regex StartStageMarker = new(@"none\s*(?:—|--|-)\s*start\s+stage", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Add <paramref name="proposal"/> to <paramref name="planMarkdown"/> for the parked
    /// stage <paramref name="parkedAnchor"/>. Idempotent: when a stage with the same
    /// anchor exists and the parked stage already depends on it, returns the plan
    /// unchanged with <see cref="Result.Changed"/> false.
    /// </summary>
    public static Result Insert(string planMarkdown, string parkedAnchor, QuestionOptions.ParkStageProposal proposal, string questionId)
    {
        var plan = PlanParser.Parse(planMarkdown);
        if (plan.ParseErrors.Count > 0) return Result.Refused($"the plan does not parse: {string.Join(", ", plan.ParseErrors)}");
        var stages = plan.AllStages().ToList();
        var parked = stages.FirstOrDefault(s => s.Anchor == parkedAnchor);
        if (parked is null) return Result.Refused($"the plan has no stage {parkedAnchor}");

        var newline = planMarkdown.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = planMarkdown.Split('\n').Select(l => l.TrimEnd('\r')).ToList();

        var title = proposal.Title.Trim();
        var phaseAnchor = parkedAnchor[..parkedAnchor.IndexOf('/')];
        var existing = stages.FirstOrDefault(s => s.Anchor.StartsWith(phaseAnchor + "/", StringComparison.Ordinal)
            && string.Equals(s.Name, title, StringComparison.OrdinalIgnoreCase));
        if (stages.Any(s => string.Equals(s.Name, title, StringComparison.OrdinalIgnoreCase)) && existing is null)
            return Result.Refused($"another phase already has a stage named '{title}'");

        var changed = false;
        string newAnchor;
        if (existing is not null)
        {
            newAnchor = existing.Anchor;
        }
        else
        {
            var number = stages.Where(s => s.PhaseNumber == parked.PhaseNumber).Max(s => s.StageNumber) + 1;
            var phaseStart = lines.FindIndex(l => Regex.IsMatch(l, $@"^#\s+Phase\s+{parked.PhaseNumber}\s*:"));
            if (phaseStart < 0) return Result.Refused($"phase {parked.PhaseNumber} has no heading");
            var phaseEnd = lines.FindIndex(phaseStart + 1, l => Regex.IsMatch(l, @"^#\s+Phase\s+\d+\s*:"));
            if (phaseEnd < 0) phaseEnd = lines.Count;
            while (phaseEnd > phaseStart && string.IsNullOrWhiteSpace(lines[phaseEnd - 1])) phaseEnd--;

            var block = new List<string> { string.Empty, $"## Stage {parked.PhaseNumber}.{number}: {title}", string.Empty, "### Implementation Steps" };
            block.Add($"Added by Forge: the operator answered \"{proposal.Choice}\" to question `{questionId}` on stage "
                + $"{parked.PhaseNumber}.{parked.StageNumber} ({parked.Name}), which waits for this stage.");
            block.AddRange(proposal.Steps.Select(s => "- [ ] " + StripBullet(s)));
            block.AddRange(new[] { string.Empty, "### Dependencies" });
            var parkedDeps = DependencyLines(lines, parked);
            block.AddRange(parkedDeps.Count > 0 ? parkedDeps : new List<string> { "- " + PlanParser.StartStageMarker });
            block.AddRange(new[] { string.Empty, "### Test Scenarios" });
            block.AddRange(proposal.Scenarios.Select(s => "- [ ] " + StripBullet(s)));
            lines.InsertRange(phaseEnd, block);
            changed = true;
            newAnchor = $"{phaseAnchor}/stage-{PlanParser.Slug(title)}";
        }

        if (!parked.Dependencies.Contains(newAnchor, StringComparer.Ordinal))
        {
            if (!AddDependency(lines, parked, newAnchor)) return Result.Refused($"stage {parkedAnchor} has no Dependencies section to extend");
            changed = true;
        }

        if (!changed) return new Result(planMarkdown, newAnchor, false, null);

        var edited = string.Join(newline, lines);
        var check = PlanParser.Parse(edited);
        if (check.ParseErrors.Count > 0) return Result.Refused($"the edited plan does not parse: {string.Join(", ", check.ParseErrors)}");
        var checkStages = check.AllStages().ToList();
        if (checkStages.All(s => s.Anchor != newAnchor)) return Result.Refused($"the edited plan has no stage {newAnchor}");
        if (checkStages.First(s => s.Anchor == parkedAnchor).Dependencies.All(d => d != newAnchor))
            return Result.Refused($"the edited plan does not make {parkedAnchor} depend on {newAnchor}");
        try { _ = DecompositionDepsResolver.ResolveAll(check); }
        catch (InvalidOperationException ex) { return Result.Refused($"the edited plan's dependencies do not resolve: {ex.Message}"); }
        return new Result(edited, newAnchor, true, null);
    }

    private static string StripBullet(string s) => Regex.Replace(s.Trim(), @"^(?:[-*+]\s+)?(?:\[[ xX]\]\s+)?", string.Empty);

    /// <summary>The lines of a stage, from its heading to the next stage or phase heading.</summary>
    private static (int Start, int End) StageSpan(List<string> lines, PlanParser.CanonicalStage stage)
    {
        var start = lines.FindIndex(l => Regex.IsMatch(l, $@"^##\s+Stage\s+{stage.PhaseNumber}\.{stage.StageNumber}\s*:"));
        if (start < 0) return (-1, -1);
        var end = lines.FindIndex(start + 1, l => Regex.IsMatch(l, @"^#{1,2}\s"));
        return (start, end < 0 ? lines.Count : end);
    }

    /// <summary>The span of a stage's <c>### Dependencies</c> list, after its heading.</summary>
    private static (int Heading, int End) DependencySpan(List<string> lines, PlanParser.CanonicalStage stage)
    {
        var (start, end) = StageSpan(lines, stage);
        if (start < 0) return (-1, -1);
        var heading = lines.FindIndex(start, end - start, l => Regex.IsMatch(l, @"^###\s+Dependencies\s*$"));
        if (heading < 0) return (-1, -1);
        var listEnd = lines.FindIndex(heading + 1, end - heading - 1, l => Regex.IsMatch(l, @"^#{1,3}\s"));
        return (heading, listEnd < 0 ? end : listEnd);
    }

    private static List<string> DependencyLines(List<string> lines, PlanParser.CanonicalStage stage)
    {
        var (heading, end) = DependencySpan(lines, stage);
        if (heading < 0) return new List<string>();
        return lines.Skip(heading + 1).Take(end - heading - 1).Where(l => Regex.IsMatch(l, @"^\s*[-*+]\s+\S")).ToList();
    }

    private static bool AddDependency(List<string> lines, PlanParser.CanonicalStage stage, string anchor)
    {
        var (heading, end) = DependencySpan(lines, stage);
        if (heading < 0) return false;
        for (var i = end - 1; i > heading; i--)
        {
            if (StartStageMarker.IsMatch(lines[i])) lines.RemoveAt(i);
        }
        (_, end) = DependencySpan(lines, stage);
        var last = end - 1;
        while (last > heading && string.IsNullOrWhiteSpace(lines[last])) last--;
        lines.Insert(last + 1, "- " + anchor);
        return true;
    }
}
