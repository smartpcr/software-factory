// -----------------------------------------------------------------------
// <copyright file="SwarmRubric.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Swarm;

using System;
using System.Collections.Generic;
using System.Linq;
using Forge.Api.Persistence;

/// <summary>
/// Generates a 0-100 performance rubric per agent from the scored iterations
/// (deliverables) in a window. A generator is judged on the work it produced,
/// an evaluator on whether its reviews moved the work forward; an agent that
/// did both gets the two blended by how many iterations it did on each side.
/// Every dimension is reported with its evidence, and a dimension with no
/// evidence in the window is left out of the average rather than scored zero.
/// </summary>
public static class SwarmRubric
{
    /// <summary>Fewer scored iterations than this on a side and that side is not graded.</summary>
    public const int MinRows = 3;

    public sealed record Rows(
        IReadOnlyList<DeliverableRow> Window,
        IReadOnlyList<DeliverableRow> Finals,
        IReadOnlyDictionary<string, List<DeliverableRow>> History,
        double? MedianCostPerPass,
        double? MedianCostPerReview);

    /// <summary>A final verdict the generator is accountable for: passed, or gave up without converging.</summary>
    public static bool IsDecided(DeliverableRow r) => IsPass(r) || string.Equals(r.Verdict, "stalled-no-convergence", StringComparison.OrdinalIgnoreCase);

    public static bool IsPass(DeliverableRow r) => string.Equals(r.Verdict, "pass", StringComparison.OrdinalIgnoreCase);

    public static Rows Prepare(IReadOnlyList<DeliverableRow> all, IReadOnlyList<DeliverableRow> window)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        var history = all.GroupBy(r => r.WorkItemId, cmp)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).ToList(), cmp);
        var finals = window.GroupBy(r => r.WorkItemId, cmp)
            .Select(g => g.OrderBy(r => r.CreatedAt).ThenBy(r => r.Id).Last())
            .ToList();
        var perPass = window.Select(r => r.GeneratorAgentId).Distinct(cmp)
            .Select(id => CostPerPass(id, window, finals))
            .Where(c => c is not null).Select(c => c!.Value).ToList();
        var perReview = window.GroupBy(r => r.EvaluatorAgentId, cmp)
            .Select(g => g.Average(r => (double)r.EvalCostUsd)).ToList();
        return new Rows(window, finals, history, Median(perPass), Median(perReview));
    }

    public static SwarmRubricResult Score(string agentId, Rows rows)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        var genRows = rows.Window.Where(r => cmp.Equals(r.GeneratorAgentId, agentId)).ToList();
        var evalRows = rows.Window.Where(r => cmp.Equals(r.EvaluatorAgentId, agentId)).ToList();
        var parts = new List<SwarmRubricPart>();
        var sides = new List<(double Score, int Weight, string Side)>();

        if (genRows.Count > 0)
        {
            var finals = rows.Finals.Where(r => cmp.Equals(r.GeneratorAgentId, agentId)).ToList();
            var decided = finals.Where(IsDecided).ToList();
            var passed = finals.Where(IsPass).ToList();
            var failures = genRows.Count(r => r.FailureKind?.StartsWith("generator-", StringComparison.OrdinalIgnoreCase) == true);
            var costPerPass = CostPerPass(agentId, rows.Window, rows.Finals);
            var gen = new List<SwarmRubricPart>
            {
                Part("quality", "Quality", "generator", 0.35, finals.Count > 0 ? finals.Average(r => r.Score) : null,
                    finals.Count > 0 ? $"average final score {finals.Average(r => r.Score):F0} on {finals.Count} item(s)" : "no finished iteration in the window"),
                Part("delivery", "Delivery", "generator", 0.25, decided.Count > 0 ? 100.0 * passed.Count / decided.Count : null,
                    decided.Count > 0 ? $"{passed.Count} of {decided.Count} decided item(s) passed" : "nothing passed or stalled yet"),
                Part("convergence", "Convergence", "generator", 0.15, passed.Count > 0 ? IterScore(passed.Average(r => r.Iter)) : null,
                    passed.Count > 0 ? $"passed after {passed.Average(r => r.Iter):F1} iteration(s) on average" : "no pass in the window"),
                Part("reliability", "Reliability", "generator", 0.10, 100.0 * (genRows.Count - failures) / genRows.Count,
                    $"{failures} of {genRows.Count} iteration(s) timed out, went inactive or were filtered"),
                Part("cost", "Cost", "generator", 0.15, Relative(rows.MedianCostPerPass, costPerPass),
                    costPerPass is { } c ? $"${c:F2} per pass vs ${rows.MedianCostPerPass ?? 0:F2} median" : "no pass to price"),
            };
            parts.AddRange(gen);
            if (genRows.Count >= MinRows && Weighted(gen) is { } g)
            {
                sides.Add((g, genRows.Count, "generator"));
            }
        }

        if (evalRows.Count > 0)
        {
            var lifts = evalRows.Where(r => string.Equals(r.Verdict, "iterate", StringComparison.OrdinalIgnoreCase))
                .Select(r => Next(rows, r) is { } next ? next.Score - r.Score : (int?)null)
                .Where(l => l is not null).Select(l => (double)l!.Value).ToList();
            var finals = rows.Finals.Where(r => cmp.Equals(r.EvaluatorAgentId, agentId)).ToList();
            var decided = finals.Where(IsDecided).ToList();
            var passed = finals.Where(IsPass).ToList();
            var perReview = evalRows.Average(r => (double)r.EvalCostUsd);
            var ev = new List<SwarmRubricPart>
            {
                Part("feedback", "Feedback lift", "evaluator", 0.40, lifts.Count > 0 ? Math.Clamp(50 + (2.5 * lifts.Average()), 0, 100) : null,
                    lifts.Count > 0 ? $"next iteration scored {lifts.Average():+0.0;-0.0;0} on average after {lifts.Count} review(s) asking for changes" : "no follow-up iteration to measure"),
                Part("outcome", "Outcome", "evaluator", 0.30, decided.Count > 0 ? 100.0 * passed.Count / decided.Count : null,
                    decided.Count > 0 ? $"{passed.Count} of {decided.Count} reviewed item(s) reached a pass" : "nothing passed or stalled yet"),
                Part("convergence", "Convergence", "evaluator", 0.15, passed.Count > 0 ? IterScore(passed.Average(r => r.Iter)) : null,
                    passed.Count > 0 ? $"items passed after {passed.Average(r => r.Iter):F1} iteration(s) on average" : "no pass in the window"),
                Part("cost", "Cost", "evaluator", 0.15, Relative(rows.MedianCostPerReview, perReview),
                    $"${perReview:F2} per review vs ${rows.MedianCostPerReview ?? 0:F2} median"),
            };
            parts.AddRange(ev);
            if (evalRows.Count >= MinRows && Weighted(ev) is { } e)
            {
                sides.Add((e, evalRows.Count, "evaluator"));
            }
        }

        if (sides.Count == 0)
        {
            return new SwarmRubricResult(null, "—", "insufficient-data", parts);
        }

        var score = (int)Math.Round(sides.Sum(s => s.Score * s.Weight) / sides.Sum(s => s.Weight));
        var basis = sides.Count == 2 ? "both" : sides[0].Side;
        return new SwarmRubricResult(score, Grade(score), basis, parts);
    }

    public static string Grade(int score) => score >= 90 ? "A" : score >= 80 ? "B" : score >= 70 ? "C" : score >= 60 ? "D" : "F";

    /// <summary>100 when the work passed on its first iteration, 15 points less for each extra one.</summary>
    public static double IterScore(double avgIter) => Math.Clamp(100 - (15 * (avgIter - 1)), 0, 100);

    private static DeliverableRow? Next(Rows rows, DeliverableRow r)
    {
        if (!rows.History.TryGetValue(r.WorkItemId, out var list))
        {
            return null;
        }

        var i = list.FindIndex(x => x.Id == r.Id);
        return i >= 0 && i + 1 < list.Count ? list[i + 1] : null;
    }

    private static double? CostPerPass(string agentId, IReadOnlyList<DeliverableRow> window, IReadOnlyList<DeliverableRow> finals)
    {
        var cmp = StringComparer.OrdinalIgnoreCase;
        var passedIds = finals.Where(r => IsPass(r) && cmp.Equals(r.GeneratorAgentId, agentId)).Select(r => r.WorkItemId).ToHashSet(cmp);
        if (passedIds.Count == 0)
        {
            return null;
        }

        var cost = window.Where(r => cmp.Equals(r.GeneratorAgentId, agentId) && passedIds.Contains(r.WorkItemId)).Sum(r => (double)r.GenCostUsd);
        return cost / passedIds.Count;
    }

    /// <summary>100 at or below the median cost, falling in proportion above it.</summary>
    private static double? Relative(double? median, double? own) =>
        median is not { } m || own is not { } o ? null : o <= 0 ? 100 : Math.Clamp(100 * m / o, 0, 100);

    private static double? Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }

        values.Sort();
        var mid = values.Count / 2;
        return values.Count % 2 == 1 ? values[mid] : (values[mid - 1] + values[mid]) / 2;
    }

    private static double? Weighted(IReadOnlyList<SwarmRubricPart> parts)
    {
        var scored = parts.Where(p => p.Score is not null).ToList();
        var weight = scored.Sum(p => p.Weight);
        return weight <= 0 ? null : scored.Sum(p => p.Weight * p.Score!.Value) / weight;
    }

    private static SwarmRubricPart Part(string key, string label, string side, double weight, double? score, string detail) =>
        new(key, label, side, weight, score is { } s ? (int)Math.Round(s) : null, detail);
}