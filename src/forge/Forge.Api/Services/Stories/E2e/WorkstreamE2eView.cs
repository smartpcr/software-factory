// -----------------------------------------------------------------------
// <copyright file="WorkstreamE2eView.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories.E2e;

using System.Collections.Concurrent;
using System.Text.Json;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// A stage's E2E acceptance as the workstream view's QA / E2E tab shows it: the
/// stage's Gherkin feature, with each scenario and step bound to the latest result
/// the stage's E2E runs produced.
///
/// <para><b>Where each part comes from.</b> The feature file is read from the E2E
/// workstream's branch while it is open, else from the base branch: a <c>.feature</c>
/// named <c>{phase}_{stage}</c> or tagged <c>@phase-…</c> and <c>@stage-…</c>. The
/// results are the test runs the E2E agents ran in their shell calls (generator and
/// evaluator), recorded in the workstream's transcript, read by
/// <see cref="TestRunOutput"/>. A scenario binds to a test whose name, or whose
/// scenario's <c>@id-</c> tag, has the same <see cref="TestRunOutput.Key"/>; the
/// latest finished result wins. A step takes its own result when the runner printed
/// one, and otherwise shows the scenario's result, marked as inherited.</para>
///
/// <para>An impl workstream shows its stage's E2E companion. Nothing here writes.</para>
/// </summary>
public static class WorkstreamE2eView
{
    private const int MaxEvents = 1500;
    private const int MaxFeatureScan = 300;
    private const int MaxHistory = 12;
    private const int MinLooseWords = 3;
    private const int FeatureCacheLimit = 512;

    // "{clone}|{tree sha}|{stage anchor}" -> the stage's feature files in that tree. A tree sha
    // names fixed content, so an entry never goes stale; the cache is only emptied when full.
    private static readonly ConcurrentDictionary<string, IReadOnlyList<(string Path, string Text)>> featureCache = new(StringComparer.Ordinal);

    /// <summary>A step; <paramref name="DurationMs"/> only when the runner timed the step itself.</summary>
    public sealed record StepView(
        string Keyword, string Text, int Line, string? DocString, IReadOnlyList<IReadOnlyList<string>>? Table,
        string Status, bool Inherited, string? Detail, long? DurationMs = null);

    public sealed record ExamplesView(string Name, IReadOnlyList<string> Tags, IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows);

    public sealed record ScenarioView(
        string Keyword, string Title, string? Rule, IReadOnlyList<string> Tags, string Description, int Line,
        string Status, string? Detail, string? TestName, string? Runner, DateTimeOffset? RunAt, string? RunRole,
        IReadOnlyList<StepView> Steps, IReadOnlyList<ExamplesView> Examples, IReadOnlyList<ResultView> History,
        TimingView? Duration, IReadOnlyList<CheckView> Checks);

    /// <summary>One finished result for a scenario, from one run.</summary>
    public sealed record ResultView(string Status, DateTimeOffset At, string? Role, string? Runner, long? DurationMs, bool DurationAtLeast);

    /// <summary>
    /// How long the scenario took. From the result shown (<paramref name="SameRun"/>), else
    /// from the latest run that timed it; <paramref name="AtLeast"/> marks a lower bound.
    /// </summary>
    public sealed record TimingView(long Ms, bool AtLeast, DateTimeOffset At, string? Role, string? Runner, bool SameRun);

    /// <summary>A check the runner timed inside the scenario (a Pester <c>It</c>).</summary>
    public sealed record CheckView(string Name, string Status, long? DurationMs);

    public sealed record FeatureView(
        string Path, string Title, IReadOnlyList<string> Tags, string Description,
        IReadOnlyList<StepView> Background, IReadOnlyList<ScenarioView> Scenarios);

    public sealed record RunView(
        long EventId, DateTimeOffset At, string? Role, string? AgentId, string Runner, string? Command, string? Summary,
        int Passed, int Failed, int Skipped, int Other, long? DurationMs);

    public sealed record OtherTestView(string Name, string Status, string? Detail, DateTimeOffset At);

    public sealed record Counts(int Passed, int Failed, int Skipped, int Pending, int Undefined, int Running, int NotRun);

    public sealed record View(
        string WorkstreamId,
        string? E2eWorkstreamId,
        string? E2eName,
        string? E2eStatus,
        string? StageAnchor,
        string? SourceRef,
        IReadOnlyList<FeatureView> Features,
        Counts Scenarios,
        IReadOnlyList<RunView> Runs,
        IReadOnlyList<OtherTestView> OtherTests,
        string? Note);

    /// <summary>Build the view for workstream <paramref name="workstreamId"/>; null when there is no such workstream.</summary>
    public static async Task<View?> BuildAsync(ProductDbContext db, IStoryGitOps git, string workstreamId, CancellationToken ct)
    {
        var row = await db.Workstreams.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workstreamId, ct);
        if (row is null)
        {
            return null;
        }

        var empty = new Counts(0, 0, 0, 0, 0, 0, 0);
        if (string.IsNullOrEmpty(row.PlanAnchor) || string.IsNullOrEmpty(row.StorySpawnId))
        {
            return new View(row.Id, null, null, null, null, null, Array.Empty<FeatureView>(), empty,
                Array.Empty<RunView>(), Array.Empty<OtherTestView>(), "This workstream is not a plan stage, so it has no E2E scenarios.");
        }

        var stageAnchor = PlanReconciler.StageAnchorOf(row.PlanAnchor);
        var e2e = row.Category == WorkstreamCategories.QaE2e ? row : await CompanionAsync(db, row, stageAnchor, ct);
        if (e2e is null)
        {
            return new View(row.Id, null, null, null, stageAnchor, null, Array.Empty<FeatureView>(), empty,
                Array.Empty<RunView>(), Array.Empty<OtherTestView>(), "This stage has no E2E workstream: its plan stage lists no test scenarios.");
        }

        var spawn = await db.StorySpawns.AsNoTracking().FirstOrDefaultAsync(s => s.Id == row.StorySpawnId, ct);
        var repo = spawn?.RepoId is null ? null : await db.Repos.AsNoTracking().FirstOrDefaultAsync(r => r.Id == spawn.RepoId, ct);
        var baseBranch = string.IsNullOrEmpty(spawn?.BaseBranch) ? "main" : spawn!.BaseBranch;

        var (sourceRef, files) = await FindFeaturesAsync(git, repo, stageAnchor, e2e.Branch, baseBranch, ct);
        var runs = await ReadRunsAsync(db, e2e.Id, ct);

        var features = new List<FeatureView>();
        var bound = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, text) in files)
        {
            features.Add(Bind(path, GherkinDocument.Parse(text), runs, bound));
        }

        var all = features.SelectMany(f => f.Scenarios).ToList();
        var counts = new Counts(
            all.Count(s => s.Status == TestRunOutput.Statuses.Passed),
            all.Count(s => s.Status == TestRunOutput.Statuses.Failed),
            all.Count(s => s.Status == TestRunOutput.Statuses.Skipped),
            all.Count(s => s.Status == TestRunOutput.Statuses.Pending),
            all.Count(s => s.Status == TestRunOutput.Statuses.Undefined),
            all.Count(s => s.Status == TestRunOutput.Statuses.Running),
            all.Count(s => s.Status == TestRunOutput.Statuses.NotRun));

        // Tests the runs reported that no scenario binds to (a driver's own checks).
        var other = new Dictionary<string, OtherTestView>(StringComparer.Ordinal);
        foreach (var run in runs)
        {
            foreach (var t in run.Parsed.Tests.Where(t => !bound.Contains(t.Key)))
            {
                if (t.Status != TestRunOutput.Statuses.Running || !other.ContainsKey(t.Key))
                {
                    other[t.Key] = new OtherTestView(t.Name, t.Status, t.Detail, run.At);
                }
            }
        }

        string? note = null;
        if (features.Count == 0)
        {
            note = $"No .feature file for this stage on {(sourceRef ?? "the E2E branch or the base branch")}: "
                + "the E2E workstream has not written it yet, or it is named and tagged differently "
                + $"(looked for {ExpectedFileName(stageAnchor)}.feature, or tags @{PhaseTag(stageAnchor)} and @{StageTag(stageAnchor)}).";
        }
        else if (runs.Count == 0)
        {
            note = "No test run recorded for this E2E workstream yet: every scenario shows as not run.";
        }

        return new View(
            row.Id, e2e.Id, e2e.Name, e2e.Status, stageAnchor, sourceRef, features, counts,
            runs.Select(r => new RunView(
                r.EventId, r.At, r.Role, r.AgentId, r.Parsed.Runner, r.Command, r.Parsed.Summary,
                r.Parsed.Tests.Count(t => t.Status == TestRunOutput.Statuses.Passed),
                r.Parsed.Tests.Count(t => t.Status == TestRunOutput.Statuses.Failed),
                r.Parsed.Tests.Count(t => t.Status == TestRunOutput.Statuses.Skipped),
                r.Parsed.Tests.Count(t => t.Status is not (TestRunOutput.Statuses.Passed or TestRunOutput.Statuses.Failed or TestRunOutput.Statuses.Skipped)),
                r.Parsed.DurationMs))
                .Reverse()
                .ToList(),
            other.Values.OrderBy(o => o.Name, StringComparer.Ordinal).ToList(),
            note);
    }

    internal static string ExpectedFileName(string stageAnchor)
    {
        var (phase, stage) = Slugs(stageAnchor);
        return $"{phase}_{stage}".Replace('-', '_');
    }

    internal static string PhaseTag(string stageAnchor) => "phase-" + Slugs(stageAnchor).Phase;

    internal static string StageTag(string stageAnchor) => "stage-" + Slugs(stageAnchor).Stage;

    /// <summary>Bind one feature's scenarios and steps to the runs (oldest first).</summary>
    internal static FeatureView Bind(string path, GherkinDocument doc, IReadOnlyList<RecordedRun> runs, ISet<string> bound)
    {
        var scenarios = new List<ScenarioView>();
        var stepResultsByText = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var anyPassed = false;
        var keysOf = KeysFor(doc.Scenarios, runs, bound);

        for (var i = 0; i < doc.Scenarios.Count; i++)
        {
            var sc = doc.Scenarios[i];
            var keys = keysOf[i];

            // The latest finished result; "running" only when nothing finished.
            (TestRunOutput.TestResult Result, RecordedRun Run)? final = null, any = null;
            IReadOnlyList<TestRunOutput.StepResult>? steps = null;
            var history = new List<ResultView>();
            (TestRunOutput.TestResult Result, RecordedRun Run)? timed = null;
            foreach (var run in runs)
            {
                foreach (var t in run.Parsed.Tests.Where(t => keys.Contains(t.Key)))
                {
                    any = (t, run);
                    if (t.Status != TestRunOutput.Statuses.Running)
                    {
                        final = (t, run);
                        history.Add(new ResultView(t.Status, run.At, run.Role, t.Runner, t.DurationMs, t.DurationAtLeast));
                        if (t.DurationMs is not null)
                        {
                            timed = (t, run);
                        }
                    }
                }

                var s = run.Parsed.Steps.Where(x => keys.Contains(x.ScenarioKey)).ToList();
                if (s.Count > 0)
                {
                    steps = s;
                }
            }

            var hit = final ?? any;
            if (hit is not null)
            {
                foreach (var k in keys)
                {
                    bound.Add(k);
                }
            }

            var status = hit?.Result.Status ?? (steps is { Count: > 0 } ? Worst(steps.Select(x => x.Status)) : TestRunOutput.Statuses.NotRun);
            anyPassed |= status == TestRunOutput.Statuses.Passed;

            var stepViews = new List<StepView>();
            var used = new HashSet<int>();
            // Once a printed step failed or skipped, the steps after it that printed
            // nothing never ran: the trace stops there.
            var stopped = false;
            foreach (var st in sc.Steps)
            {
                var own = steps?
                    .Select((x, i) => (x, i))
                    .FirstOrDefault(p => !used.Contains(p.i) && TestRunOutput.Key(p.x.Text) == TestRunOutput.Key(st.Text));
                if (own is { x: not null } o)
                {
                    used.Add(o.i);
                    stepViews.Add(new StepView(st.Keyword, st.Text, st.Line, st.DocString, st.Table, o.x.Status, false, o.x.Detail, o.x.DurationMs));
                    Track(stepResultsByText, st.Text, o.x.Status);
                    stopped |= o.x.Status != TestRunOutput.Statuses.Passed;
                }
                else if (stopped)
                {
                    stepViews.Add(new StepView(st.Keyword, st.Text, st.Line, st.DocString, st.Table, TestRunOutput.Statuses.NotRun, false,
                        "not reached: an earlier step did not pass"));
                }
                else
                {
                    stepViews.Add(new StepView(st.Keyword, st.Text, st.Line, st.DocString, st.Table, status, true, null));
                }
            }

            // The time of the result shown; else of the latest run that timed this scenario.
            var shown = hit?.Result.DurationMs is not null ? hit : timed;
            var duration = shown is { } d
                ? new TimingView(d.Result.DurationMs!.Value, d.Result.DurationAtLeast, d.Run.At, d.Run.Role, d.Result.Runner,
                    hit is { } h && ReferenceEquals(h.Run, d.Run) && ReferenceEquals(h.Result, d.Result))
                : null;
            var checks = (hit?.Result.Checks ?? shown?.Result.Checks ?? Array.Empty<TestRunOutput.Check>())
                .Select(c => new CheckView(c.Name, c.Status, c.DurationMs))
                .ToList();

            scenarios.Add(new ScenarioView(
                sc.Keyword, sc.Title, sc.Rule, sc.Tags, sc.Description, sc.Line,
                status, hit?.Result.Detail, hit?.Result.Name, hit?.Result.Runner, hit?.Run.At, hit?.Run.Role,
                stepViews,
                sc.Examples.Select(e => new ExamplesView(e.Name, e.Tags, e.Header, e.Rows)).ToList(),
                Enumerable.Reverse(history).Take(MaxHistory).ToList(),
                duration,
                checks));
        }

        // A background runs before every scenario: its own step results when printed,
        // else it passed wherever a scenario passed.
        var background = doc.Background.Select(st =>
            stepResultsByText.TryGetValue(TestRunOutput.Key(st.Text), out var seen)
                ? new StepView(st.Keyword, st.Text, st.Line, st.DocString, st.Table, Worst(seen), false, null)
                : new StepView(st.Keyword, st.Text, st.Line, st.DocString, st.Table,
                    anyPassed ? TestRunOutput.Statuses.Passed : TestRunOutput.Statuses.NotRun, true, null))
            .ToList();

        return new FeatureView(path, doc.Title, doc.Tags, doc.Description, background, scenarios);
    }

    /// <summary>
    /// The test keys each scenario binds to. Exactly: its title or its <c>@id-</c>
    /// tag. Else loosely: a test no scenario binds exactly whose name's words appear
    /// in order in the title (at least <see cref="MinLooseWords"/> of them), because
    /// step-definition names often drop a clause or a "(A11)" reference, e.g.
    /// "Azure modules visible to Windows PowerShell, rehearsed off the lab" run as
    /// <c>azure_modules_visible_rehearsed_off_the_lab</c>. The longest such name wins;
    /// a tie binds nothing, and a test binds at most one scenario.
    /// </summary>
    internal static List<HashSet<string>> KeysFor(IReadOnlyList<GherkinDocument.Scenario> scenarios, IReadOnlyList<RecordedRun> runs, ISet<string> bound)
    {
        var tests = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in runs.SelectMany(r => r.Parsed.Tests))
        {
            tests.TryAdd(t.Key, t.Name);
        }

        var keysOf = scenarios.Select(sc =>
        {
            var keys = new HashSet<string>(StringComparer.Ordinal) { TestRunOutput.Key(sc.Title) };
            if (sc.Id is { } id)
            {
                keys.Add(TestRunOutput.Key(id));
            }

            keys.Remove(string.Empty);
            return keys;
        }).ToList();

        var claimed = new HashSet<string>(keysOf.SelectMany(k => k).Where(tests.ContainsKey), StringComparer.Ordinal);
        claimed.UnionWith(bound);
        var free = tests.Where(t => !claimed.Contains(t.Key))
            .Select(t => (t.Key, Words: Words(TestRunOutput.LeafName(t.Value))))
            .Where(t => t.Words.Count >= MinLooseWords)
            .ToList();

        for (var i = 0; i < scenarios.Count; i++)
        {
            if (keysOf[i].Any(tests.ContainsKey))
            {
                continue;
            }

            var title = Words(scenarios[i].Title);
            var fits = free.Where(t => !claimed.Contains(t.Key) && IsSubsequence(t.Words, title)).ToList();
            if (fits.Count == 0)
            {
                continue;
            }

            var best = fits.Max(t => t.Words.Count);
            var top = fits.Where(t => t.Words.Count == best).ToList();
            if (top.Count == 1)
            {
                keysOf[i].Add(top[0].Key);
                claimed.Add(top[0].Key);
            }
        }

        return keysOf;
    }

    private static List<string> Words(string text) =>
        System.Text.RegularExpressions.Regex.Split(text, "[^A-Za-z0-9]+")
            .Select(w => w.ToLowerInvariant())
            .Where(w => w.Length > 0)
            .ToList();

    private static bool IsSubsequence(IReadOnlyList<string> part, IReadOnlyList<string> whole)
    {
        var j = 0;
        for (var i = 0; i < whole.Count && j < part.Count; i++)
        {
            if (whole[i] == part[j])
            {
                j++;
            }
        }

        return j == part.Count;
    }

    /// <summary>A test run found in one shell call's output.</summary>
    internal sealed record RecordedRun(long EventId, DateTimeOffset At, string? Role, string? AgentId, string? Command, TestRunOutput.Run Parsed);

    private static void Track(Dictionary<string, List<string>> map, string text, string status)
    {
        var key = TestRunOutput.Key(text);
        if (!map.TryGetValue(key, out var list))
        {
            map[key] = list = new List<string>();
        }

        list.Add(status);
    }

    private static string Worst(IEnumerable<string> statuses)
    {
        var all = statuses.ToList();
        foreach (var s in new[]
        {
            TestRunOutput.Statuses.Failed, TestRunOutput.Statuses.Undefined, TestRunOutput.Statuses.Pending,
            TestRunOutput.Statuses.Running, TestRunOutput.Statuses.Skipped, TestRunOutput.Statuses.Passed,
        })
        {
            if (all.Contains(s))
            {
                return s;
            }
        }

        return TestRunOutput.Statuses.NotRun;
    }

    private static (string Phase, string Stage) Slugs(string stageAnchor)
    {
        var slash = stageAnchor.IndexOf('/');
        var phase = slash > 0 ? stageAnchor[..slash] : stageAnchor;
        var stage = slash > 0 ? stageAnchor[(slash + 1)..] : string.Empty;
        return (phase.StartsWith("phase-", StringComparison.Ordinal) ? phase[6..] : phase,
            stage.StartsWith("stage-", StringComparison.Ordinal) ? stage[6..] : stage);
    }

    private static async Task<WorkstreamRow?> CompanionAsync(ProductDbContext db, WorkstreamRow row, string stageAnchor, CancellationToken ct)
    {
        var candidates = await db.Workstreams.AsNoTracking()
            .Where(w => w.StorySpawnId == row.StorySpawnId && w.Category == WorkstreamCategories.QaE2e && w.PlanAnchor != null)
            .ToListAsync(ct);
        var live = candidates.Where(w => w.Status is not ("cancelled" or WorkstreamStatuses.Historic)
            && PlanReconciler.StageAnchorOf(w.PlanAnchor!) == stageAnchor).ToList();

        // An amend's own E2E amend first, then the stage's E2E.
        return live.FirstOrDefault(w => w.PlanAnchor == row.PlanAnchor + CrewStoryArtifactStrategy.QaE2eAnchorSuffix)
            ?? live.FirstOrDefault(w => w.PlanAnchor == stageAnchor + CrewStoryArtifactStrategy.QaE2eAnchorSuffix)
            ?? live.FirstOrDefault();
    }

    /// <summary>
    /// Finds the stage's feature files on the E2E branch, else on the base branch. Reads the
    /// clone's own <c>origin/</c> refs and fetches nothing: the E2E agents push from this
    /// clone, which moves <c>origin/{e2e branch}</c>, and the orchestrator fetches the base
    /// branch. Each branch resolves to a tree sha, and what a tree holds for a stage is
    /// cached under that sha, so a refresh with nothing new costs one <c>rev-parse</c> per
    /// branch. A branch whose tree was already searched is not searched again.
    /// </summary>
    /// <remarks>
    /// Every git call on a clone waits its turn behind the orchestrator's (one at a time per
    /// clone, <see cref="Forge.Api.Services.Git.SharedRepoGitGate"/>), so the number of calls
    /// sets how long the tab takes. The search used to fetch each branch and run one
    /// <c>git show</c> per <c>.feature</c> file on every refresh: about 126 calls for a stage
    /// with no feature yet in a repo of 61 features (hci:HUB-E2E-PORT stage 7.4, 2026-12-14:
    /// 10 to more than 30 seconds a load). Now a tree not searched before takes an
    /// <c>ls-tree</c>, one <c>git grep</c> when no file has the stage's name, and a read per match.
    /// </remarks>
    private static async Task<(string? Ref, List<(string Path, string Text)> Files)> FindFeaturesAsync(
        IStoryGitOps git, RepoRow? repo, string stageAnchor, string? e2eBranch, string baseBranch, CancellationToken ct)
    {
        string? lastRef = null;
        var searched = new HashSet<string>(StringComparer.Ordinal);

        foreach (var branch in new[] { e2eBranch, baseBranch }.Where(b => !string.IsNullOrEmpty(b)).Distinct(StringComparer.Ordinal))
        {
            var gitRef = $"origin/{branch}";
            string? tree;
            try
            {
                tree = await git.ResolveTreeAsync(repo, gitRef, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                tree = null;
            }

            if (tree is null)
            {
                continue;
            }

            lastRef = gitRef;
            if (!searched.Add(tree))
            {
                continue;
            }

            var key = $"{repo?.CloneRoot ?? repo?.Id}|{tree}|{stageAnchor}";
            if (!featureCache.TryGetValue(key, out var found))
            {
                found = await SearchTreeAsync(git, repo, tree, stageAnchor, ct);
                if (found is null)
                {
                    // A git error: try the next branch, and search this tree again next time.
                    continue;
                }

                if (featureCache.Count >= FeatureCacheLimit)
                {
                    featureCache.Clear();
                }

                featureCache[key] = found;
            }

            if (found.Count > 0)
            {
                return (gitRef, found.ToList());
            }
        }

        return (lastRef, new List<(string, string)>());
    }

    /// <summary>The stage's feature files in <paramref name="tree"/>: by name, else by its phase and stage tags; null on a git error.</summary>
    private static async Task<IReadOnlyList<(string Path, string Text)>?> SearchTreeAsync(
        IStoryGitOps git, RepoRow? repo, string tree, string stageAnchor, CancellationToken ct)
    {
        var expected = ExpectedFileName(stageAnchor);
        var phaseTag = "@" + PhaseTag(stageAnchor);
        var stageTag = "@" + StageTag(stageAnchor);
        try
        {
            var paths = await git.ListTreeFilesAsync(repo, tree, ct);
            if (paths is null)
            {
                return null;
            }

            var found = new List<(string, string)>();
            foreach (var path in paths.Where(p => p.EndsWith(".feature", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileNameWithoutExtension(p).Equals(expected, StringComparison.OrdinalIgnoreCase)))
            {
                if (await git.ReadFileAtCommitAsync(repo, tree, path, ct) is { } text)
                {
                    found.Add((path, text));
                }
            }

            if (found.Count > 0)
            {
                return found;
            }

            // git grep finds the files that mention the stage tag; HasTag then checks both
            // tags as whole words (@stage-a must not match @stage-ab).
            var tagged = await git.GrepTreeFilesAsync(repo, tree, stageTag, ".feature", ct);
            if (tagged is null)
            {
                return null;
            }

            foreach (var path in tagged.Take(MaxFeatureScan))
            {
                if (await git.ReadFileAtCommitAsync(repo, tree, path, ct) is { } text
                    && HasTag(text, stageTag) && HasTag(text, phaseTag))
                {
                    found.Add((path, text));
                }
            }

            return found;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static bool HasTag(string text, string tag)
    {
        var at = 0;
        while ((at = text.IndexOf(tag, at, StringComparison.Ordinal)) >= 0)
        {
            var end = at + tag.Length;
            if (end == text.Length || char.IsWhiteSpace(text[end]))
            {
                return true;
            }

            at = end;
        }

        return false;
    }

    private static async Task<List<RecordedRun>> ReadRunsAsync(ProductDbContext db, string workItemId, CancellationToken ct)
    {
        var events = await db.TaskTranscriptEvents.AsNoTracking()
            .Where(e => e.WorkItemId == workItemId && (e.Kind == "task.toolresult" || e.Kind == "task.toolcall"))
            .OrderByDescending(e => e.Id)
            .Take(MaxEvents)
            .ToListAsync(ct);
        events.Reverse();

        var commands = new Dictionary<string, string>(StringComparer.Ordinal);
        var runs = new List<RecordedRun>();
        foreach (var e in events)
        {
            string? role = null, toolCallId = null, content = null, command = null;
            try
            {
                using var doc = JsonDocument.Parse(e.PayloadJson);
                var root = doc.RootElement;
                role = Str(root, "role");
                toolCallId = Str(root, "toolCallId");
                if (Str(root, "toolPayload") is { Length: > 0 } tp && tp.TrimStart().StartsWith('{'))
                {
                    using var inner = JsonDocument.Parse(tp);
                    content = Str(inner.RootElement, "content") ?? Str(inner.RootElement, "detailedContent");
                    command = Str(inner.RootElement, "command");
                }
            }
            catch (JsonException)
            {
                continue;
            }

            if (e.Kind == "task.toolcall")
            {
                if (toolCallId is not null && command is not null)
                {
                    commands[toolCallId] = command;
                }

                continue;
            }

            var parsed = TestRunOutput.Parse(content);
            if (parsed is null)
            {
                continue;
            }

            runs.Add(new RecordedRun(e.Id, e.At, role, e.AgentId,
                toolCallId is not null && commands.TryGetValue(toolCallId, out var cmd) ? cmd : null, parsed));
        }

        return runs;
    }

    private static string? Str(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
