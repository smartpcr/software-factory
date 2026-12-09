// -----------------------------------------------------------------------
// <copyright file="TestRunOutput.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories.E2e;

using System.Text;
using System.Text.RegularExpressions;

/// <summary>
/// Reads test results out of a test runner's console output, as an agent's shell
/// call recorded it, so the E2E view can put a result on each Gherkin scenario.
///
/// <para>Runners read: Rust's libtest (<c>test path::name ... ok|FAILED|ignored</c>),
/// Pester 5 (<c>Describing …</c> then <c>[+]</c>/<c>[-]</c>/<c>[!]</c> per <c>It</c>),
/// <c>dotnet test</c> (<c>Passed|Failed|Skipped Name</c>) and Go
/// (<c>--- PASS|FAIL|SKIP: TestName</c>). Step lines are read where a Gherkin runner
/// prints them: cucumber's <c>✔ Given …</c> / <c>✘ When …</c>, and Reqnroll's step
/// trace (<c>Given …</c> followed by <c>-&gt; done.</c> / <c>-&gt; error</c>).</para>
///
/// <para>A scenario binds to a test by <see cref="Key"/>: lower-case letters and
/// digits only, so "rr0304 baseline recorded and stable, as recorded", the Rust test
/// <c>rr0304_baseline_recorded_and_stable_as_recorded</c>, a Reqnroll method
/// <c>Rr0304BaselineRecordedAndStableAsRecorded</c> and a Pester
/// <c>Describe 'rr0304 baseline recorded and stable, as recorded'</c> are one key.</para>
/// </summary>
public static class TestRunOutput
{
    /// <summary>Statuses, in the order a later, worse one wins within one run.</summary>
    public static class Statuses
    {
        public const string Passed = "passed";
        public const string Failed = "failed";
        public const string Skipped = "skipped";
        public const string Pending = "pending";
        public const string Undefined = "undefined";
        public const string Running = "running";
        public const string NotRun = "not-run";
    }

    /// <summary>One test's result in one run.</summary>
    public sealed record TestResult(string Runner, string Name, string Key, string Status, string? Detail);

    /// <summary>One Gherkin step's result, under the scenario it was printed for.</summary>
    public sealed record StepResult(string ScenarioKey, string Keyword, string Text, string Status, string? Detail);

    /// <summary>What one block of output held.</summary>
    public sealed record Run(string Runner, IReadOnlyList<TestResult> Tests, IReadOnlyList<StepResult> Steps, string? Summary);

    private static readonly Regex LibTest = new(
        @"^test (?<name>\S+) \.\.\. (?<res>ok|FAILED|ignored)(?:, (?<why>.+))?$", RegexOptions.Compiled);

    private static readonly Regex LibTestRunning = new(
        @"^test (?<name>\S+) has been running for over \d+ seconds$", RegexOptions.Compiled);

    private static readonly Regex LibTestSummary = new(
        @"^test result: (?:ok|FAILED)\. \d+ passed; \d+ failed; \d+ ignored.*$", RegexOptions.Compiled);

    private static readonly Regex LibTestFailureHeader = new(@"^---- (?<name>\S+) stdout ----$", RegexOptions.Compiled);

    private static readonly Regex PesterDescribe = new(@"^Describing (?<name>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex PesterIt = new(@"^\[(?<mark>[+\-!?])\] (?<name>.+?)(?:\s+\d+(?:\.\d+)?m?s(?: \(.*\))?)?\s*$", RegexOptions.Compiled);

    private static readonly Regex PesterSummary = new(@"^Tests (?:completed|Passed:).*", RegexOptions.Compiled);

    private static readonly Regex VsTest = new(
        @"^(?<res>Passed|Failed|Skipped)\s+(?<name>[^\s!\[(]+(?:\(.*?\))?)(?:\s+\[[^\]]*\])?\s*$", RegexOptions.Compiled);

    private static readonly Regex VsTestSummary = new(@"^(?:Passed|Failed)!\s+-\s+Failed:.*$", RegexOptions.Compiled);

    private static readonly Regex GoTest = new(@"^--- (?<res>PASS|FAIL|SKIP): (?<name>\S+)", RegexOptions.Compiled);

    private static readonly Regex CucumberScenario = new(@"^(?:[✔✘✓✗↷?-]\s*)?(?:Scenario(?: Outline)?|Example): (?<title>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex CucumberStep = new(
        @"^(?<mark>[✔✘✓✗↷?])\s+(?<kw>Given|When|Then|And|But|\*)\s+(?<text>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex PlainStep = new(@"^(?<kw>Given|When|Then|And|But|\*)\s+(?<text>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex ReqnrollOutcome = new(@"^->\s*(?<res>done|error|skipped|No matching step definition found|pending)(?<rest>.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>The binding key of a scenario title, an <c>@id-</c> tag or a test name: lower-case letters and digits.</summary>
    public static string Key(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
        }

        return sb.ToString();
    }

    /// <summary>The last segment of a qualified test name, without parameters: <c>a::b::c</c>, <c>A.B.C(x)</c>, <c>TestA/sub</c>.</summary>
    public static string LeafName(string name)
    {
        var n = name;
        var paren = n.IndexOf('(');
        if (paren > 0)
        {
            n = n[..paren];
        }

        var cut = Math.Max(n.LastIndexOf("::", StringComparison.Ordinal) is var c && c >= 0 ? c + 2 : 0,
            Math.Max(n.LastIndexOf('.') + 1, n.LastIndexOf('/') + 1));
        return n[cut..];
    }

    /// <summary>Read the results in <paramref name="output"/>; null when it holds none.</summary>
    public static Run? Parse(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return null;
        }

        var lines = output.Replace("\r\n", "\n").Split('\n');
        var tests = new Dictionary<string, TestResult>(StringComparer.Ordinal);
        var steps = new List<StepResult>();
        var runners = new HashSet<string>(StringComparer.Ordinal);
        string? summary = null;

        void Put(string runner, string name, string status, string? detail, bool leaf = true)
        {
            // A Pester Describe is a title, not a qualified name: it keeps its dots.
            var key = Key(leaf ? LeafName(name) : name);
            if (key.Length == 0)
            {
                return;
            }

            runners.Add(runner);
            // Within one run a final result replaces "running"; otherwise the first stands.
            if (!tests.TryGetValue(name, out var had) || had.Status == Statuses.Running)
            {
                tests[name] = new TestResult(runner, name, key, status, detail);
            }
        }

        // Pester: the Describe a result line belongs to.
        string? describe = null;
        var describeStatus = new Dictionary<string, (bool Pass, bool Fail, bool Skip, List<string> Failed)>(StringComparer.Ordinal);

        // Gherkin step trace: the scenario it belongs to, and a Reqnroll step awaiting its outcome.
        string? scenarioKey = null;
        (string Kw, string Text)? awaiting = null;

        // libtest failure output: name -> its captured stdout.
        string? failureBlock = null;
        var failureText = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            var fh = LibTestFailureHeader.Match(line);
            if (fh.Success)
            {
                failureBlock = fh.Groups["name"].Value;
                failureText[failureBlock] = new StringBuilder();
                continue;
            }

            if (failureBlock is not null)
            {
                if (line == "failures:" || line.StartsWith("test result:", StringComparison.Ordinal) || line.StartsWith("---- ", StringComparison.Ordinal))
                {
                    failureBlock = null;
                }
                else if (failureText[failureBlock].Length < 4000)
                {
                    failureText[failureBlock].AppendLine(raw.TrimEnd());
                    continue;
                }
            }

            var m = LibTest.Match(line);
            if (m.Success)
            {
                var res = m.Groups["res"].Value;
                Put("cargo", m.Groups["name"].Value,
                    res == "ok" ? Statuses.Passed : res == "FAILED" ? Statuses.Failed : Statuses.Skipped,
                    m.Groups["why"].Success ? m.Groups["why"].Value : null);
                continue;
            }

            m = LibTestRunning.Match(line);
            if (m.Success)
            {
                Put("cargo", m.Groups["name"].Value, Statuses.Running, null);
                continue;
            }

            if (LibTestSummary.IsMatch(line) || VsTestSummary.IsMatch(line) || PesterSummary.IsMatch(line))
            {
                // A filtered cargo run prints an empty result per test binary: keep only those that ran something.
                if (!line.Contains(" 0 passed; 0 failed; 0 ignored", StringComparison.Ordinal))
                {
                    summary = summary is null ? line : summary + "\n" + line;
                }

                continue;
            }

            m = PesterDescribe.Match(line);
            if (m.Success)
            {
                describe = m.Groups["name"].Value;
                describeStatus.TryAdd(describe, (false, false, false, new List<string>()));
                continue;
            }

            m = PesterIt.Match(line);
            if (m.Success && describe is not null)
            {
                var s = describeStatus[describe];
                switch (m.Groups["mark"].Value)
                {
                    case "+": s.Pass = true; break;
                    case "-": s.Fail = true; s.Failed.Add(m.Groups["name"].Value); break;
                    default: s.Skip = true; break;
                }

                describeStatus[describe] = s;
                continue;
            }

            m = GoTest.Match(line);
            if (m.Success)
            {
                var res = m.Groups["res"].Value;
                Put("go", m.Groups["name"].Value, res == "PASS" ? Statuses.Passed : res == "FAIL" ? Statuses.Failed : Statuses.Skipped, null);
                continue;
            }

            m = CucumberScenario.Match(line);
            if (m.Success)
            {
                scenarioKey = Key(m.Groups["title"].Value);
                awaiting = null;
                continue;
            }

            m = CucumberStep.Match(line);
            if (m.Success && scenarioKey is not null)
            {
                var mark = m.Groups["mark"].Value;
                steps.Add(new StepResult(scenarioKey, m.Groups["kw"].Value, m.Groups["text"].Value,
                    mark is "✔" or "✓" ? Statuses.Passed : mark is "✘" or "✗" ? Statuses.Failed : mark == "↷" ? Statuses.Skipped : Statuses.Undefined,
                    null));
                runners.Add("cucumber");
                continue;
            }

            m = ReqnrollOutcome.Match(line);
            if (m.Success && awaiting is { } step && scenarioKey is not null)
            {
                var res = m.Groups["res"].Value.ToLowerInvariant();
                steps.Add(new StepResult(scenarioKey, step.Kw, step.Text,
                    res == "done" ? Statuses.Passed
                        : res == "error" ? Statuses.Failed
                        : res == "skipped" ? Statuses.Skipped
                        : res == "pending" ? Statuses.Pending
                        : Statuses.Undefined,
                    res == "done" ? null : (m.Groups["res"].Value + m.Groups["rest"].Value).Trim()));
                runners.Add("reqnroll");
                awaiting = null;
                continue;
            }

            m = VsTest.Match(line);
            if (m.Success)
            {
                var res = m.Groups["res"].Value;
                var name = m.Groups["name"].Value.Trim();
                Put("dotnet", name, res == "Passed" ? Statuses.Passed : res == "Failed" ? Statuses.Failed : Statuses.Skipped, null);
                // Reqnroll prints a test's step trace after its result line.
                scenarioKey = Key(LeafName(name));
                awaiting = null;
                continue;
            }

            m = PlainStep.Match(line);
            if (m.Success && scenarioKey is not null)
            {
                awaiting = (m.Groups["kw"].Value, m.Groups["text"].Value);
            }
        }

        foreach (var (name, s) in describeStatus)
        {
            if (!s.Pass && !s.Fail && !s.Skip)
            {
                continue;
            }

            Put("pester", name,
                s.Fail ? Statuses.Failed : s.Pass ? Statuses.Passed : Statuses.Skipped,
                s.Fail ? "failed: " + string.Join("; ", s.Failed.Distinct(StringComparer.Ordinal)) : null,
                leaf: false);
        }

        // A failed libtest test carries its captured output.
        foreach (var (name, text) in failureText)
        {
            if (tests.TryGetValue(name, out var t) && t.Status == Statuses.Failed && text.Length > 0)
            {
                tests[name] = t with { Detail = text.ToString().TrimEnd() };
            }
        }

        if (tests.Count == 0 && steps.Count == 0)
        {
            return null;
        }

        var runner = runners.Count == 0 ? "unknown" : string.Join("+", runners.OrderBy(r => r, StringComparer.Ordinal));
        return new Run(runner, tests.Values.ToList(), steps, summary);
    }
}
