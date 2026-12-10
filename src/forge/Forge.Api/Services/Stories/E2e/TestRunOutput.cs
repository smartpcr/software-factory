// -----------------------------------------------------------------------
// <copyright file="TestRunOutput.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories.E2e;

using System.Globalization;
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
/// trace (<c>Given …</c> followed by <c>-&gt; done.</c> / <c>-&gt; error</c>). The HUB-E2E
/// step helpers print that same trace from Rust, Pester and Go step definitions, so
/// it is also read inside a libtest <c>---- name stdout ----</c> block (failing tests,
/// or every test with <c>-- --show-output</c>), where it belongs to that test unless a
/// <c>Scenario:</c> line names another, and under a Pester <c>Describing</c> line.
/// Colour escapes are ignored.</para>
///
/// <para>A scenario binds to a test by <see cref="Key"/>: lower-case letters and
/// digits only, so "rr0304 baseline recorded and stable, as recorded", the Rust test
/// <c>rr0304_baseline_recorded_and_stable_as_recorded</c>, a Reqnroll method
/// <c>Rr0304BaselineRecordedAndStableAsRecorded</c> and a Pester
/// <c>Describe 'rr0304 baseline recorded and stable, as recorded'</c> are one key.</para>
///
/// <para><b>Durations</b> are read only where the runner prints them: a Pester
/// <c>It</c> (<c>355ms (336ms|19ms)</c>; a Describe is the sum of its Its), a
/// <c>dotnet test</c> result (<c>[12 ms]</c>), a Go result (<c>(0.01s)</c>), libtest
/// with <c>--report-time</c> (<c>ok &lt;0.012s&gt;</c>) and a Reqnroll step
/// (<c>-&gt; done. (0.1s)</c>). Plain libtest prints no time per test; a test it
/// reported as "running for over 60 seconds" gets that as a lower bound.</para>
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

    /// <summary>One check inside a test (a Pester <c>It</c> inside its Describe).</summary>
    public sealed record Check(string Name, string Status, long? DurationMs);

    /// <summary>
    /// One test's result in one run. <paramref name="DurationAtLeast"/> marks a lower
    /// bound (libtest's "has been running for over N seconds").
    /// </summary>
    public sealed record TestResult(
        string Runner, string Name, string Key, string Status, string? Detail,
        long? DurationMs = null, bool DurationAtLeast = false, IReadOnlyList<Check>? Checks = null);

    /// <summary>One Gherkin step's result, under the scenario it was printed for.</summary>
    public sealed record StepResult(string ScenarioKey, string Keyword, string Text, string Status, string? Detail, long? DurationMs = null);

    /// <summary>What one block of output held. <paramref name="DurationMs"/> is the runners' own total.</summary>
    public sealed record Run(string Runner, IReadOnlyList<TestResult> Tests, IReadOnlyList<StepResult> Steps, string? Summary, long? DurationMs = null);

    private const string TimeToken = @"\d+(?:\.\d+)?\s*(?:ms|s|m|h)";

    private static readonly Regex LibTest = new(
        @"^test (?<name>\S+) \.\.\. (?<res>ok|FAILED|ignored)(?: <(?<time>[\d.]+s)>)?(?:, (?<why>.+))?$", RegexOptions.Compiled);

    private static readonly Regex LibTestRunning = new(
        @"^test (?<name>\S+) has been running for over (?<sec>\d+) seconds$", RegexOptions.Compiled);

    private static readonly Regex LibTestSummary = new(
        @"^test result: (?:ok|FAILED)\. \d+ passed; \d+ failed; \d+ ignored.*$", RegexOptions.Compiled);

    private static readonly Regex LibTestFailureHeader = new(@"^---- (?<name>\S+) stdout ----$", RegexOptions.Compiled);

    private static readonly Regex PesterDescribe = new(@"^Describing (?<name>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex PesterIt = new(
        @"^\[(?<mark>[+\-!?])\] (?<name>.+?)(?:\s+(?<time>\d+(?:\.\d+)?(?:ms|s|m))(?: \(.*\))?)?\s*$", RegexOptions.Compiled);

    private static readonly Regex PesterSummary = new(@"^Tests (?:completed|Passed:).*", RegexOptions.Compiled);

    private static readonly Regex VsTest = new(
        @"^(?<res>Passed|Failed|Skipped)\s+(?<name>[^\s!\[(]+(?:\(.*?\))?)(?:\s+\[(?<time>[^\]]*)\])?\s*$", RegexOptions.Compiled);

    private static readonly Regex VsTestSummary = new(@"^(?:Passed|Failed)!\s+-\s+Failed:.*$", RegexOptions.Compiled);

    private static readonly Regex GoTest = new(@"^--- (?<res>PASS|FAIL|SKIP): (?<name>\S+)(?: \((?<time>[\d.]+s)\))?", RegexOptions.Compiled);

    private static readonly Regex CucumberScenario = new(@"^(?:[✔✘✓✗↷?-]\s*)?(?:Scenario(?: Outline)?|Example): (?<title>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex CucumberStep = new(
        @"^(?<mark>[✔✘✓✗↷?])\s+(?<kw>Given|When|Then|And|But|\*)\s+(?<text>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex PlainStep = new(@"^(?<kw>Given|When|Then|And|But|\*)\s+(?<text>.+?)\s*$", RegexOptions.Compiled);

    private static readonly Regex ReqnrollOutcome = new(@"^->\s*(?<res>done|error|skipped|No matching step definition found|pending)(?<rest>.*)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ParenTime = new(@"\((?<time>" + TimeToken + @")\)", RegexOptions.Compiled);

    private static readonly Regex SummaryTime = new(@"(?:finished in|completed in|Duration:)\s+(?<time>(?:" + TimeToken + @"\s*)+)", RegexOptions.Compiled);

    private static readonly Regex TimePart = new(@"(?<n>\d+(?:\.\d+)?)\s*(?<u>ms|s|m|h)\b", RegexOptions.Compiled);

    private static readonly Regex AnsiEscape = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);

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

    /// <summary>
    /// A printed duration in milliseconds: <c>355ms</c>, <c>1.05s</c>, <c>2 m 3 s</c>,
    /// <c>&lt; 1 ms</c> (read as 0); null when <paramref name="text"/> holds none.
    /// </summary>
    public static long? ParseDuration(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        double total = 0;
        var any = false;
        foreach (Match m in TimePart.Matches(text))
        {
            any = true;
            var n = double.Parse(m.Groups["n"].Value, CultureInfo.InvariantCulture);
            total += m.Groups["u"].Value switch
            {
                "ms" => n,
                "s" => n * 1000,
                "m" => n * 60_000,
                _ => n * 3_600_000,
            };
        }

        if (!any)
        {
            return null;
        }

        return text.TrimStart().StartsWith('<') ? 0 : (long)Math.Round(total);
    }

    /// <summary>Read the results in <paramref name="output"/>; null when it holds none.</summary>
    public static Run? Parse(string? output)
    {
        if (string.IsNullOrEmpty(output))
        {
            return null;
        }

        var lines = AnsiEscape.Replace(output, string.Empty).Replace("\r\n", "\n").Split('\n');
        var tests = new Dictionary<string, TestResult>(StringComparer.Ordinal);
        var steps = new List<StepResult>();
        var runners = new HashSet<string>(StringComparer.Ordinal);
        string? summary = null;
        long? runMs = null;

        void Put(string runner, string name, string status, string? detail, long? ms = null, bool atLeast = false,
            IReadOnlyList<Check>? checks = null, bool leaf = true)
        {
            // A Pester Describe is a title, not a qualified name: it keeps its dots.
            var key = Key(leaf ? LeafName(name) : name);
            if (key.Length == 0)
            {
                return;
            }

            runners.Add(runner);
            // Within one run a final result replaces "running" (keeping its lower bound
            // when the final line has no time); otherwise the first stands.
            if (!tests.TryGetValue(name, out var had))
            {
                tests[name] = new TestResult(runner, name, key, status, detail, ms, atLeast, checks);
            }
            else if (had.Status == Statuses.Running)
            {
                tests[name] = ms is null && status != Statuses.Running
                    ? new TestResult(runner, name, key, status, detail, had.DurationMs, had.DurationMs is not null, checks)
                    : new TestResult(runner, name, key, status, detail, ms, atLeast, checks);
            }
        }

        // Pester: the Describe a result line belongs to, and each Describe's Its.
        string? describe = null;
        var describeChecks = new Dictionary<string, List<Check>>(StringComparer.Ordinal);

        // Gherkin step trace: the scenario it belongs to, and a Reqnroll step awaiting its outcome.
        string? scenarioKey = null;
        (string Kw, string Text)? awaiting = null;

        // libtest captured output (a failing test's, or every test's with --show-output):
        // name -> its text. Only step-trace lines are read inside it; the rest is the
        // test's own output (a Pester run it started, say), not results of this run.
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
                scenarioKey = Key(LeafName(failureBlock));
                awaiting = null;
                continue;
            }

            if (failureBlock is not null)
            {
                if (line is "failures:" or "successes:" || line.StartsWith("test result:", StringComparison.Ordinal) || line.StartsWith("---- ", StringComparison.Ordinal))
                {
                    failureBlock = null;
                    scenarioKey = null;
                    awaiting = null;
                }
                else
                {
                    if (failureText[failureBlock].Length < 4000)
                    {
                        failureText[failureBlock].AppendLine(raw.TrimEnd());
                    }

                    ReadStepTrace(line);
                    continue;
                }
            }

            var m = LibTest.Match(line);
            if (m.Success)
            {
                var res = m.Groups["res"].Value;
                Put("cargo", m.Groups["name"].Value,
                    res == "ok" ? Statuses.Passed : res == "FAILED" ? Statuses.Failed : Statuses.Skipped,
                    m.Groups["why"].Success ? m.Groups["why"].Value : null,
                    ParseDuration(m.Groups["time"].Value));
                continue;
            }

            m = LibTestRunning.Match(line);
            if (m.Success)
            {
                Put("cargo", m.Groups["name"].Value, Statuses.Running, null,
                    long.Parse(m.Groups["sec"].Value, CultureInfo.InvariantCulture) * 1000, atLeast: true);
                continue;
            }

            if (LibTestSummary.IsMatch(line) || VsTestSummary.IsMatch(line) || PesterSummary.IsMatch(line))
            {
                // A filtered cargo run prints an empty result per test binary: keep only those that ran something.
                if (!line.Contains(" 0 passed; 0 failed; 0 ignored", StringComparison.Ordinal))
                {
                    summary = summary is null ? line : summary + "\n" + line;
                    if (SummaryTime.Match(line) is { Success: true } st && ParseDuration(st.Groups["time"].Value) is { } ms)
                    {
                        runMs = (runMs ?? 0) + ms;
                    }
                }

                continue;
            }

            m = PesterDescribe.Match(line);
            if (m.Success)
            {
                describe = m.Groups["name"].Value;
                describeChecks.TryAdd(describe, new List<Check>());
                // A step trace printed inside the Describe's It belongs to its scenario.
                scenarioKey = Key(describe);
                awaiting = null;
                continue;
            }

            m = PesterIt.Match(line);
            if (m.Success && describe is not null)
            {
                describeChecks[describe].Add(new Check(
                    m.Groups["name"].Value,
                    m.Groups["mark"].Value switch { "+" => Statuses.Passed, "-" => Statuses.Failed, _ => Statuses.Skipped },
                    ParseDuration(m.Groups["time"].Value)));
                continue;
            }

            m = GoTest.Match(line);
            if (m.Success)
            {
                var res = m.Groups["res"].Value;
                Put("go", m.Groups["name"].Value, res == "PASS" ? Statuses.Passed : res == "FAIL" ? Statuses.Failed : Statuses.Skipped, null,
                    ParseDuration(m.Groups["time"].Value));
                continue;
            }

            if (ReadScenarioOrOutcome(line))
            {
                continue;
            }

            m = VsTest.Match(line);
            if (m.Success)
            {
                var res = m.Groups["res"].Value;
                var name = m.Groups["name"].Value.Trim();
                Put("dotnet", name, res == "Passed" ? Statuses.Passed : res == "Failed" ? Statuses.Failed : Statuses.Skipped, null,
                    ParseDuration(m.Groups["time"].Value));
                // Reqnroll prints a test's step trace after its result line.
                scenarioKey = Key(LeafName(name));
                awaiting = null;
                continue;
            }

            ReadStepTrace(line);
        }

        // A Gherkin scenario header, a cucumber step or a Reqnroll-style step outcome.
        bool ReadScenarioOrOutcome(string line)
        {
            var m = CucumberScenario.Match(line);
            if (m.Success)
            {
                scenarioKey = Key(m.Groups["title"].Value);
                awaiting = null;
                return true;
            }

            m = CucumberStep.Match(line);
            if (m.Success && scenarioKey is not null)
            {
                var mark = m.Groups["mark"].Value;
                steps.Add(new StepResult(scenarioKey, m.Groups["kw"].Value, m.Groups["text"].Value,
                    mark is "✔" or "✓" ? Statuses.Passed : mark is "✘" or "✗" ? Statuses.Failed : mark == "↷" ? Statuses.Skipped : Statuses.Undefined,
                    null));
                runners.Add("cucumber");
                return true;
            }

            m = ReqnrollOutcome.Match(line);
            if (m.Success && awaiting is { } step && scenarioKey is not null)
            {
                var res = m.Groups["res"].Value.ToLowerInvariant();
                var rest = m.Groups["rest"].Value;
                var time = ParenTime.Match(rest);
                var detail = (m.Groups["res"].Value + (time.Success ? rest.Remove(time.Index, time.Length) : rest)).Trim().TrimEnd('.').Trim();
                steps.Add(new StepResult(scenarioKey, step.Kw, step.Text,
                    res == "done" ? Statuses.Passed
                        : res == "error" ? Statuses.Failed
                        : res == "skipped" ? Statuses.Skipped
                        : res == "pending" ? Statuses.Pending
                        : Statuses.Undefined,
                    res == "done" ? null : detail,
                    time.Success ? ParseDuration(time.Groups["time"].Value) : null));
                runners.Add("reqnroll");
                awaiting = null;
                return true;
            }

            return false;
        }

        // Any step-trace line: a header, an outcome, or a step awaiting its outcome.
        void ReadStepTrace(string line)
        {
            if (!ReadScenarioOrOutcome(line) && scenarioKey is not null && PlainStep.Match(line) is { Success: true } m)
            {
                awaiting = (m.Groups["kw"].Value, m.Groups["text"].Value);
            }
        }

        foreach (var (name, checks) in describeChecks)
        {
            if (checks.Count == 0)
            {
                continue;
            }

            var failed = checks.Where(c => c.Status == Statuses.Failed).Select(c => c.Name).Distinct(StringComparer.Ordinal).ToList();
            var timed = checks.Where(c => c.DurationMs is not null).ToList();
            Put("pester", name,
                failed.Count > 0 ? Statuses.Failed : checks.Any(c => c.Status == Statuses.Passed) ? Statuses.Passed : Statuses.Skipped,
                failed.Count > 0 ? "failed: " + string.Join("; ", failed) : null,
                timed.Count > 0 ? timed.Sum(c => c.DurationMs!.Value) : null,
                checks: checks,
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
        return new Run(runner, tests.Values.ToList(), steps, summary, runMs);
    }
}
