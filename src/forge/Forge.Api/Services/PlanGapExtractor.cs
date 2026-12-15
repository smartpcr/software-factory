// -----------------------------------------------------------------------
// <copyright file="PlanGapExtractor.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using System.Text.RegularExpressions;

/// <summary>
/// Reads the plan gaps an implementation agent reported. Questions belong to the
/// plan phase: once implementation starts an agent cannot ask the operator, so
/// when the plan does not settle something the stage needs (a prerequisite
/// nobody owns, an undecided value or path), the agent reports it under a
/// <c>## Plan Gaps</c> heading and Forge reopens the plan to settle it.
///
/// <para>An agent that writes <c>## Open Questions</c> out of habit is reporting
/// the same thing, so those count as gaps too. Each such bullet is kept whole, so
/// the question keeps the sentence that says what it is about.</para>
///
/// <para>A step the plan already names as the operator's (renew a lab reservation,
/// land a patch in another repository) that simply has not been done is not a plan
/// gap: the agent reports it under <c>## Waiting On Operator</c>
/// (<see cref="ExtractOperatorWaits"/>), and only that workstream stalls until the
/// operator does it and clicks Retry. Revising the plan cannot do an operator's
/// step; hci:HUB-E2E (2026-12-08) revised the plan for an expired reservation and
/// the revision invented the renewal.</para>
/// </summary>
public static class PlanGapExtractor
{
    /// <summary>Longest gap text kept; the rest of a runaway bullet is cut.</summary>
    internal const int MaxGapChars = 1500;

    private static readonly Regex GapsHeading = new(
        @"^#{1,6}\s*Plan\s+Gaps?\s*:?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private static readonly Regex OperatorWaitHeading = new(
        @"^#{1,6}\s*Waiting\s+On\s+(?:The\s+)?Operator\s*:?\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    /// <summary>
    /// Where the gaps section ends: the next heading, a code fence, or the agent's
    /// closing <c>DONE</c> line (harness:DSH-M5 stage 1.4, 2026-12-10: "DONE" was read
    /// as part of the last gap).
    /// </summary>
    private static readonly Regex NextHeading = new(
        @"^(?:#{1,6}\s+\S|\s*```|\s*DONE\s*$)",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex ListItem = new(
        @"^\s*(?:\d{1,3}[\.\)]|[-*+])\s+",
        RegexOptions.Compiled | RegexOptions.Multiline);

    /// <summary>
    /// A word or phrase that only says when, or in what state, there is no gap: "None
    /// yet.", "None identified so far." (harness:DSH-M5 stage 3.12, 2026-12-14: "None
    /// yet." ended an iteration before the evaluator and opened a plan revision). The
    /// list is fixed on purpose: "none" followed by any few words would also drop a
    /// short real gap such as "None owns the lab lease.", and nobody sees a dropped gap.
    /// </summary>
    private const string NoGapQualifier =
        @"(?:new|found|known|identified|open|remaining|outstanding|yet|currently|today"
        + @"|so\s+far|for\s+now|right\s+now|to\s+report|at\s+this\s+time|at\s+present|this\s+iteration)";

    /// <summary>"None", "N/A", "Nothing" or "No ... gaps", with up to three qualifiers after it.</summary>
    private const string NoGapPhrase =
        @"(?:none|n/?a|nothing|no(?:ne)?(?:\s+" + NoGapQualifier + @"){0,2}\s+(?:plan\s+)?gaps?)"
        + @"(?:\s+" + NoGapQualifier + @"){0,3}";

    private static readonly Regex NoGap = new(
        "^" + NoGapPhrase + @"[\s\.!_\-]*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// An item that opens with "none" and goes on to explain is not a gap either:
    /// harness:DSH-M5 stage 1.4 (2026-12-10) wrote "None new. A `self`-gate timeout on
    /// Windows would become one.", and the stage paused for a plan revision. The phrase
    /// must end at a sentence break, so "None of the stages owns the lab" stays a gap.
    /// </summary>
    private static readonly Regex NoGapLead = new(
        "^" + NoGapPhrase + @"\s*(?:[\.;:!,]|\s[\u2014\u2013-]\s|[\u2014\u2013]|\(|$)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The gaps in <paramref name="generatorText"/>, one string each, in the order
    /// written. Empty when the agent reported none.
    /// </summary>
    public static IReadOnlyList<string> Extract(string? generatorText)
    {
        if (string.IsNullOrWhiteSpace(generatorText)) return Array.Empty<string>();

        var gaps = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var gap in FromSection(generatorText, GapsHeading))
        {
            if (seen.Add(gap)) gaps.Add(gap);
        }

        // An Open Questions bullet is kept whole: cut down to its question
        // sentence it can read "Is that acceptable?" with nothing to refer to.
        foreach (var question in OpenQuestionsExtractor.ExtractWithContext(generatorText))
        {
            var text = Clean(question);
            if (text.Length > 0 && seen.Add(text)) gaps.Add(text);
        }

        return gaps;
    }

    /// <summary>
    /// The operator steps <paramref name="generatorText"/> reports as named by the plan
    /// but not done yet, one string each, in the order written. Empty when none.
    /// </summary>
    public static IReadOnlyList<string> ExtractOperatorWaits(string? generatorText)
    {
        if (string.IsNullOrWhiteSpace(generatorText)) return Array.Empty<string>();
        return FromSection(generatorText, OperatorWaitHeading).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<string> FromSection(string text, Regex headingPattern)
    {
        var heading = headingPattern.Match(text);
        if (!heading.Success) yield break;

        var start = heading.Index + heading.Length;
        var next = NextHeading.Match(text, start);
        var body = text[start..(next.Success ? next.Index : text.Length)];

        var items = ListItem.Matches(body);
        if (items.Count == 0)
        {
            var whole = Clean(body);
            if (whole.Length > 0) yield return whole;
            yield break;
        }

        for (var i = 0; i < items.Count; i++)
        {
            var from = items[i].Index + items[i].Length;
            var to = i + 1 < items.Count ? items[i + 1].Index : body.Length;
            var item = Clean(body[from..to]);
            if (item.Length > 0) yield return item;
        }
    }

    private static string Clean(string raw)
    {
        var text = Regex.Replace(raw, @"\s+", " ").Trim();
        if (text.Length == 0 || NoGap.IsMatch(text) || NoGapLead.IsMatch(text)) return string.Empty;
        return text.Length > MaxGapChars ? text[..MaxGapChars].TrimEnd() + "…" : text;
    }
}