// -----------------------------------------------------------------------
// <copyright file="GherkinDocument.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories.E2e;

using System.Text;

/// <summary>
/// A Gherkin <c>.feature</c> file read for display: the feature, its background,
/// rules and scenarios (with outlines' examples), each step with its keyword, text,
/// doc string or data table, and the line it is on. Enough of Gherkin for the E2E
/// view to show a stage's acceptance scenarios and put a run result on each one; it
/// does not validate the file (the stage's own runner does that).
/// </summary>
public sealed class GherkinDocument
{
    private static readonly string[] StepKeywords = { "Given", "When", "Then", "And", "But", "*" };

    /// <summary>One step: <c>Given</c>, <c>When</c>, <c>Then</c>, <c>And</c>, <c>But</c> or <c>*</c>.</summary>
    public sealed record Step(string Keyword, string Text, int Line, string? DocString, IReadOnlyList<IReadOnlyList<string>>? Table);

    /// <summary>An outline's <c>Examples:</c> block.</summary>
    public sealed record Examples(string Name, IReadOnlyList<string> Tags, IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows);

    /// <summary>A <c>Scenario</c> or <c>Scenario Outline</c> (also <c>Example</c> / <c>Scenario Template</c>).</summary>
    public sealed record Scenario(
        string Keyword, string Title, string? Rule, IReadOnlyList<string> Tags, string Description, int Line,
        IReadOnlyList<Step> Steps, IReadOnlyList<Examples> Examples)
    {
        /// <summary>The scenario's <c>@id-…</c> tag value, if it has one.</summary>
        public string? Id => this.Tags.Select(t => t.TrimStart('@')).FirstOrDefault(t => t.StartsWith("id-", StringComparison.Ordinal))?[3..];
    }

    public string Title { get; private init; } = string.Empty;

    public IReadOnlyList<string> Tags { get; private init; } = Array.Empty<string>();

    public string Description { get; private init; } = string.Empty;

    public IReadOnlyList<Step> Background { get; private init; } = Array.Empty<Step>();

    public IReadOnlyList<Scenario> Scenarios { get; private init; } = Array.Empty<Scenario>();

    /// <summary>Read <paramref name="text"/>; never throws, a malformed file reads as far as it can.</summary>
    public static GherkinDocument Parse(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var featureTitle = string.Empty;
        var featureTags = new List<string>();
        var featureDescription = new StringBuilder();
        var background = new List<Step>();
        var scenarios = new List<Scenario>();

        var pendingTags = new List<string>();
        string? rule = null;

        // The block being read: "feature", "background", "scenario", "examples", or "rule".
        var block = string.Empty;
        string? scKeyword = null, scTitle = null;
        var scTags = new List<string>();
        var scDescription = new StringBuilder();
        var scLine = 0;
        var scSteps = new List<Step>();
        var scExamples = new List<Examples>();
        string? exName = null;
        var exTags = new List<string>();
        List<string>? exHeader = null;
        var exRows = new List<IReadOnlyList<string>>();

        List<Step>? stepsTarget = null;
        string? stepKeyword = null, stepText = null;
        var stepLine = 0;
        StringBuilder? doc = null;
        string? docFence = null;
        List<IReadOnlyList<string>>? table = null;

        void FlushStep()
        {
            if (stepKeyword is not null && stepsTarget is not null)
            {
                stepsTarget.Add(new Step(stepKeyword, stepText ?? string.Empty, stepLine, doc?.ToString().TrimEnd('\n'), table));
            }

            stepKeyword = null;
            stepText = null;
            doc = null;
            table = null;
        }

        void FlushExamples()
        {
            if (exName is not null)
            {
                scExamples.Add(new Examples(exName, exTags.ToList(), exHeader ?? new List<string>(), exRows.ToList()));
            }

            exName = null;
            exTags.Clear();
            exHeader = null;
            exRows.Clear();
        }

        void FlushScenario()
        {
            FlushStep();
            FlushExamples();
            if (scTitle is not null)
            {
                scenarios.Add(new Scenario(scKeyword ?? "Scenario", scTitle, rule, scTags.ToList(), scDescription.ToString().Trim(), scLine, scSteps.ToList(), scExamples.ToList()));
            }

            scKeyword = null;
            scTitle = null;
            scTags.Clear();
            scDescription.Clear();
            scSteps.Clear();
            scExamples.Clear();
        }

        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            var line = raw.Trim();
            var lineNo = i + 1;

            if (docFence is not null)
            {
                // Inside a doc string: everything up to the closing fence belongs to it.
                if (line == docFence)
                {
                    docFence = null;
                }
                else
                {
                    doc!.Append(line).Append('\n');
                }

                continue;
            }

            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            // A tag line holds only tags (a description may start a line with "@gate  …").
            var tokens = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).TakeWhile(t => !t.StartsWith('#')).ToList();
            if (tokens.Count > 0 && tokens.All(t => t.StartsWith('@') && t.Length > 1))
            {
                FlushStep();
                pendingTags.AddRange(tokens);
                continue;
            }

            if (stepKeyword is not null && (line.StartsWith("\"\"\"", StringComparison.Ordinal) || line.StartsWith("```", StringComparison.Ordinal)))
            {
                docFence = line[..3];
                doc = new StringBuilder();
                continue;
            }

            if (line.StartsWith('|'))
            {
                var cells = Cells(line);
                if (block == "examples")
                {
                    if (exHeader is null)
                    {
                        exHeader = cells;
                    }
                    else
                    {
                        exRows.Add(cells);
                    }
                }
                else if (stepKeyword is not null)
                {
                    table ??= new List<IReadOnlyList<string>>();
                    table.Add(cells);
                }

                continue;
            }

            if (TryHeader(line, "Feature", out var featureName))
            {
                featureTitle = featureName;
                featureTags.AddRange(pendingTags);
                pendingTags.Clear();
                block = "feature";
                continue;
            }

            if (TryHeader(line, "Rule", out var ruleName))
            {
                FlushScenario();
                rule = ruleName;
                pendingTags.Clear();
                block = "rule";
                continue;
            }

            if (TryHeader(line, "Background", out _))
            {
                FlushScenario();
                block = "background";
                stepsTarget = background;
                pendingTags.Clear();
                continue;
            }

            string? keyword = null;
            string title = string.Empty;
            foreach (var k in new[] { "Scenario Outline", "Scenario Template", "Scenario", "Example" })
            {
                if (TryHeader(line, k, out var t))
                {
                    keyword = k;
                    title = t;
                    break;
                }
            }

            if (keyword is not null)
            {
                FlushScenario();
                scKeyword = keyword;
                scTitle = title;
                scTags.AddRange(pendingTags);
                pendingTags.Clear();
                scLine = lineNo;
                block = "scenario";
                stepsTarget = scSteps;
                continue;
            }

            if (TryHeader(line, "Examples", out var exTitle) || TryHeader(line, "Scenarios", out exTitle))
            {
                FlushStep();
                FlushExamples();
                exName = exTitle;
                exTags.AddRange(pendingTags);
                pendingTags.Clear();
                block = "examples";
                continue;
            }

            var stepKw = StepKeywords.FirstOrDefault(k => line.StartsWith(k + " ", StringComparison.Ordinal) || line == k);
            if (stepKw is not null && block is "background" or "scenario")
            {
                FlushStep();
                stepKeyword = stepKw;
                stepText = line[stepKw.Length..].Trim();
                stepLine = lineNo;
                continue;
            }

            // Free text: a description of the feature or the scenario.
            if (block == "feature")
            {
                featureDescription.Append(line).Append('\n');
            }
            else if (block == "scenario" && scSteps.Count == 0 && stepKeyword is null)
            {
                scDescription.Append(line).Append('\n');
            }
        }

        FlushScenario();
        if (block == "background")
        {
            FlushStep();
        }

        return new GherkinDocument
        {
            Title = featureTitle,
            Tags = featureTags,
            Description = featureDescription.ToString().Trim(),
            Background = background,
            Scenarios = scenarios,
        };
    }

    private static bool TryHeader(string line, string keyword, out string title)
    {
        if (line.StartsWith(keyword, StringComparison.Ordinal) && line.Length > keyword.Length && line[keyword.Length] == ':')
        {
            title = line[(keyword.Length + 1)..].Trim();
            return true;
        }

        title = string.Empty;
        return false;
    }

    private static List<string> Cells(string line)
    {
        var inner = line.Trim();
        if (inner.StartsWith('|'))
        {
            inner = inner[1..];
        }

        if (inner.EndsWith('|'))
        {
            inner = inner[..^1];
        }

        return inner.Split('|').Select(c => c.Trim()).ToList();
    }
}
