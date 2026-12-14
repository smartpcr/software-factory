// -----------------------------------------------------------------------
// <copyright file="WorkstreamE2eViewTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Net;
using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Services.Stories.E2e;
using Forge.Api.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static Forge.Api.Services.Stories.E2e.TestRunOutput;

/// <summary>
/// The QA / E2E tab's Gherkin view: <see cref="GherkinDocument"/> reads a stage's
/// feature, <see cref="TestRunOutput"/> reads the agents' test output (cargo libtest,
/// Pester, dotnet/Reqnroll, Go, cucumber), and <see cref="WorkstreamE2eView"/> binds
/// each scenario and step to its latest result, served by
/// <c>GET /api/workstreams/{id}/e2e</c>.
/// </summary>
public class WorkstreamE2eViewTests
{
    private const string Feature = """
        @story-hci:HUB-E2E @phase-lab-readiness @stage-stamp-probes
        Feature: Stamp probes (Stage 2.4)
          @gate   Pester tests run on any box.
          @lab    scenarios need the lab.

          Background:
            Given the harness module is imported

          @gate @id-counter-is-read-only
          Scenario: leftover counter is read-only
            Given Get-HubLeftoverCounts with the list calls mocked
            When it runs against the admin side
            Then no Remove-* cmdlet is called

          @lab @id-baseline-stable
          Scenario: rr0304 baseline recorded and stable
            Given the held probe lease on rr0304
            When HE-0.12 runs twice
              ```
              Get-HubLeftoverCounts -Env rr0304
              ```
            Then both reads give the same count
              | count | oldest     |
              | 3     | 2026-12-01 |

          Rule: outlines
            Scenario Outline: route <route> answers
              When GET <route> runs
              Then it answers <code>

              @smoke
              Examples: routes
                | route   | code |
                | /health | 200  |
                | /ready  | 200  |
        """;

    // ── Gherkin ─────────────────────────────────────────────────────────

    [Fact]
    public void Gherkin_reads_feature_background_scenarios_rules_and_examples()
    {
        var doc = GherkinDocument.Parse(Feature);

        Assert.Equal("Stamp probes (Stage 2.4)", doc.Title);
        Assert.Equal(new[] { "@story-hci:HUB-E2E", "@phase-lab-readiness", "@stage-stamp-probes" }, doc.Tags);
        // A description line starting "@gate   Pester…" is prose, not a tag line.
        Assert.Contains("@gate   Pester tests run on any box.", doc.Description);
        Assert.Equal("the harness module is imported", Assert.Single(doc.Background).Text);

        Assert.Equal(3, doc.Scenarios.Count);
        var counter = doc.Scenarios[0];
        Assert.Equal("leftover counter is read-only", counter.Title);
        Assert.Equal("counter-is-read-only", counter.Id);
        Assert.Equal(new[] { "Given", "When", "Then" }, counter.Steps.Select(s => s.Keyword));
        Assert.Null(counter.Rule);

        var baseline = doc.Scenarios[1];
        Assert.Equal("Get-HubLeftoverCounts -Env rr0304", baseline.Steps[1].DocString);
        var table = baseline.Steps[2].Table!;
        Assert.Equal(new[] { "count", "oldest" }, table[0]);
        Assert.Equal(new[] { "3", "2026-12-01" }, table[1]);

        var outline = doc.Scenarios[2];
        Assert.Equal("Scenario Outline", outline.Keyword);
        Assert.Equal("outlines", outline.Rule);
        var ex = Assert.Single(outline.Examples);
        Assert.Equal("routes", ex.Name);
        Assert.Equal(new[] { "@smoke" }, ex.Tags);
        Assert.Equal(new[] { "route", "code" }, ex.Header);
        Assert.Equal(2, ex.Rows.Count);
    }

    // ── Runner output ───────────────────────────────────────────────────

    [Fact]
    public void Cargo_libtest_results_reasons_failures_and_summary()
    {
        var run = Parse("""
            running 4 tests
            test suite::leftover_counter_is_read_only ... ok
            test suite::rr0304_baseline_recorded_and_stable ... ignored, lab-only: HUB_E2E_ENV_FILE unset
            test suite::route_health_answers ... FAILED
            test suite::slow_one has been running for over 60 seconds

            failures:

            ---- suite::route_health_answers stdout ----
            thread 'main' panicked: expected 200, got 503

            failures:
                suite::route_health_answers

            test result: FAILED. 1 passed; 1 failed; 1 ignored; 0 measured; 0 filtered out; finished in 1.20s
            test result: ok. 0 passed; 0 failed; 0 ignored; 0 measured; 5 filtered out; finished in 0.00s
            """)!;

        Assert.Equal("cargo", run.Runner);
        var byName = run.Tests.ToDictionary(t => LeafName(t.Name), t => t);
        Assert.Equal(Statuses.Passed, byName["leftover_counter_is_read_only"].Status);
        Assert.Equal(Statuses.Skipped, byName["rr0304_baseline_recorded_and_stable"].Status);
        Assert.Equal("lab-only: HUB_E2E_ENV_FILE unset", byName["rr0304_baseline_recorded_and_stable"].Detail);
        Assert.Equal(Statuses.Failed, byName["route_health_answers"].Status);
        Assert.Contains("expected 200, got 503", byName["route_health_answers"].Detail);
        Assert.Equal(Statuses.Running, byName["slow_one"].Status);
        // The filtered-out binaries' empty result lines are dropped from the summary.
        Assert.Equal("test result: FAILED. 1 passed; 1 failed; 1 ignored; 0 measured; 0 filtered out; finished in 1.20s", run.Summary);
    }

    [Fact]
    public void Pester_describes_take_the_worst_of_their_its()
    {
        var run = Parse("""
            Describing leftover counter is read-only
              [+] never calls Remove-* 12ms (10ms|2ms)
              [+] never calls Invoke-RestMethod 3ms (2ms|1ms)
            Describing baseline.stable
              [+] reads twice 5ms (4ms|1ms)
              [-] counts match 7ms (6ms|1ms)
            Describing prerequisites gap known
              [!] lab only 1ms (1ms|0ms)
            Tests completed in 2.1s
            Tests Passed: 3, Failed: 1, Skipped: 1
            """)!;

        Assert.Equal("pester", run.Runner);
        var byKey = run.Tests.ToDictionary(t => t.Key, t => t);
        Assert.Equal(Statuses.Passed, byKey[Key("leftover counter is read-only")].Status);
        // A Describe title keeps its dots: it is not a qualified name.
        Assert.Equal(Statuses.Failed, byKey[Key("baseline.stable")].Status);
        Assert.Equal("failed: counts match", byKey[Key("baseline.stable")].Detail);
        Assert.Equal(Statuses.Skipped, byKey[Key("prerequisites gap known")].Status);
    }

    [Fact]
    public void Dotnet_reqnroll_step_trace_gives_each_step_its_own_result()
    {
        var run = Parse("""
              Passed LeftoverCounterIsReadOnly [12 ms]
              Standard Output Messages:
             Given Get-HubLeftoverCounts with the list calls mocked
             -> done. (0.1s)
             When it runs against the admin side
             -> done. (0.2s)
             Then no Remove-* cmdlet is called
             -> error: a Remove call was made
              Skipped Route.Tests.RouteAnswers("/ready") [1 ms]
            Failed!  - Failed:     1, Passed:     1, Skipped:     1, Total:     3
            """)!;

        Assert.Contains("dotnet", run.Runner);
        Assert.Contains("reqnroll", run.Runner);
        Assert.Equal(Statuses.Passed, run.Tests.Single(t => t.Key == Key("LeftoverCounterIsReadOnly")).Status);
        Assert.Equal(Statuses.Skipped, run.Tests.Single(t => t.Key == "routeanswers").Status);
        Assert.Equal(3, run.Steps.Count);
        Assert.All(run.Steps, s => Assert.Equal(Key("LeftoverCounterIsReadOnly"), s.ScenarioKey));
        Assert.Equal(new[] { Statuses.Passed, Statuses.Passed, Statuses.Failed }, run.Steps.Select(s => s.Status));
        Assert.Equal("error: a Remove call was made", run.Steps[2].Detail);
    }

    [Fact]
    public void Go_and_cucumber_output()
    {
        var go = Parse("""
            === RUN   TestServiceRoutes
            --- PASS: TestServiceRoutes (0.01s)
            --- FAIL: TestServiceRoutesUpdateRunsStartsARun (0.02s)
            --- SKIP: TestLabOnly (0.00s)
            """)!;
        Assert.Equal("go", go.Runner);
        Assert.Equal(new[] { Statuses.Passed, Statuses.Failed, Statuses.Skipped }, go.Tests.Select(t => t.Status));

        var cucumber = Parse("""
            Scenario: leftover counter is read-only
              ✔ Given Get-HubLeftoverCounts with the list calls mocked
              ✘ When it runs against the admin side
              ↷ Then no Remove-* cmdlet is called
            """)!;
        Assert.Equal("cucumber", cucumber.Runner);
        Assert.Empty(cucumber.Tests);
        Assert.Equal(new[] { Statuses.Passed, Statuses.Failed, Statuses.Skipped }, cucumber.Steps.Select(s => s.Status));
        Assert.Null(Parse("cargo build\n   Compiling hci-api v0.1.0\n    Finished dev"));
    }

    // ── Binding ─────────────────────────────────────────────────────────

    [Fact]
    public void Bind_takes_the_latest_finished_result_and_marks_inherited_steps()
    {
        var at = DateTimeOffset.Parse("2026-12-09T20:00:00Z");
        var runs = new List<WorkstreamE2eView.RecordedRun>
        {
            Recorded(1, at, "generator", """
                test e2e::leftover_counter_is_read_only ... FAILED
                test e2e::rr0304_baseline_recorded_and_stable ... ignored, lab-only
                """),
            // Later: the counter now passes; the baseline is only reported as still running.
            Recorded(2, at.AddMinutes(5), "evaluator", """
                test e2e::leftover_counter_is_read_only ... ok
                test e2e::rr0304_baseline_recorded_and_stable has been running for over 60 seconds
                """),
            Recorded(3, at.AddMinutes(6), "evaluator", "test e2e::driver_self_check ... ok"),
        };
        var bound = new HashSet<string>(StringComparer.Ordinal);

        var view = WorkstreamE2eView.Bind("e2e/stamp.feature", GherkinDocument.Parse(Feature), runs, bound);

        var counter = view.Scenarios[0];
        Assert.Equal(Statuses.Passed, counter.Status);
        Assert.Equal("evaluator", counter.RunRole);
        Assert.Equal(at.AddMinutes(5), counter.RunAt);
        Assert.All(counter.Steps, s => Assert.True(s.Inherited));
        Assert.All(counter.Steps, s => Assert.Equal(Statuses.Passed, s.Status));

        // "running" in a later run does not hide the earlier finished skip.
        var baseline = view.Scenarios[1];
        Assert.Equal(Statuses.Skipped, baseline.Status);
        Assert.Equal("lab-only", baseline.Detail);

        Assert.Equal(Statuses.NotRun, view.Scenarios[2].Status);
        Assert.Equal(Statuses.Passed, Assert.Single(view.Background).Status);
        Assert.DoesNotContain(Key("driver_self_check"), bound);
    }

    [Fact]
    public void Bind_uses_the_id_tag_and_a_step_s_own_result()
    {
        var runs = new List<WorkstreamE2eView.RecordedRun>
        {
            // The test is named after the @id- tag, not the title.
            Recorded(1, DateTimeOffset.UtcNow, "evaluator", """
                  Failed CounterIsReadOnly [5 ms]
                 Given Get-HubLeftoverCounts with the list calls mocked
                 -> done.
                 When it runs against the admin side
                 -> done.
                 Then no Remove-* cmdlet is called
                 -> error: Remove-Item was called
                """),
        };

        var view = WorkstreamE2eView.Bind("f.feature", GherkinDocument.Parse(Feature), runs, new HashSet<string>());

        var counter = view.Scenarios[0];
        Assert.Equal(Statuses.Failed, counter.Status);
        Assert.Equal(new[] { Statuses.Passed, Statuses.Passed, Statuses.Failed }, counter.Steps.Select(s => s.Status));
        Assert.All(counter.Steps, s => Assert.False(s.Inherited));
        Assert.Equal("error: Remove-Item was called", counter.Steps[2].Detail);
        // Nothing passed: the background is not shown as passed.
        Assert.Equal(Statuses.NotRun, Assert.Single(view.Background).Status);
    }

    [Fact]
    public void Cargo_show_output_blocks_give_each_step_its_own_result_and_time()
    {
        // `cargo test -- --show-output`: a passing test's captured trace is under
        // "successes:", a failing one's under "failures:". A Pester run inside a block
        // is the test's own output, not results of this run.
        var run = Parse("""
            running 2 tests
            test suite::leftover_counter_is_read_only ... ok
            test suite::rr0304_baseline_recorded_and_stable ... FAILED

            successes:

            ---- suite::leftover_counter_is_read_only stdout ----
            Describing leftover counter is read-only
              Given Get-HubLeftoverCounts with the list calls mocked
              -> done. (0.012s)
              When it runs against the admin side
              -> done. (1.250s)
            TRACKER: not a step
              Then no Remove-* cmdlet is called
              -> done. (0.004s)
              [+] leftover counter is read-only 1.3s (1.2s|100ms)

            successes:
                suite::leftover_counter_is_read_only

            failures:

            ---- suite::rr0304_baseline_recorded_and_stable stdout ----
            Scenario: rr0304 baseline recorded and stable
              Given the held probe lease on rr0304
              -> done. (0.100s)
              When HE-0.12 runs twice
              -> error: Expected 2, but got 3. (2.500s)
            thread 'x' panicked at driver.rs:1:1:
            Expected 2, but got 3.

            failures:
                suite::rr0304_baseline_recorded_and_stable

            test result: FAILED. 1 passed; 1 failed; 0 ignored; 0 measured; 0 filtered out; finished in 3.90s
            """)!;

        Assert.Equal(new[] { "cargo", "reqnroll" }, run.Runner.Split('+'));
        Assert.Equal(2, run.Tests.Count);
        Assert.DoesNotContain(run.Tests, t => t.Runner == "pester");
        var counter = run.Steps.Where(s => s.ScenarioKey == Key("leftover_counter_is_read_only")).ToList();
        Assert.Equal(new[] { "Given", "When", "Then" }, counter.Select(s => s.Keyword));
        Assert.All(counter, s => Assert.Equal(Statuses.Passed, s.Status));
        Assert.Equal(new long?[] { 12, 1250, 4 }, counter.Select(s => s.DurationMs));
        var baseline = run.Steps.Where(s => s.ScenarioKey == Key("rr0304 baseline recorded and stable")).ToList();
        Assert.Equal(new[] { Statuses.Passed, Statuses.Failed }, baseline.Select(s => s.Status));
        Assert.Equal("error: Expected 2, but got 3", baseline[1].Detail);
        Assert.Equal(2500, baseline[1].DurationMs);
        // The failing test still carries its captured output, trace included.
        var failed = run.Tests.Single(t => t.Status == Statuses.Failed);
        Assert.Contains("-> error: Expected 2, but got 3. (2.500s)", failed.Detail);
        Assert.Contains("panicked at driver.rs", failed.Detail);
    }

    [Fact]
    public void Pester_step_trace_under_a_describe_belongs_to_its_scenario_and_colour_is_ignored()
    {
        var run = Parse(
            "\u001b[32mDescribing leftover counter is read-only\u001b[0m\n"
            + "  Given Get-HubLeftoverCounts with the list calls mocked\n"
            + "  -> done. (0.012s)\n"
            + "  When it runs against the admin side\n"
            + "  -> skipped: lab-only: HUB_E2E_ENV_FILE unset\n"
            + "\u001b[33m  [!] leftover counter is read-only 15ms (10ms|5ms)\u001b[0m\n")!;

        var steps = run.Steps.Where(s => s.ScenarioKey == Key("leftover counter is read-only")).ToList();
        Assert.Equal(new[] { Statuses.Passed, Statuses.Skipped }, steps.Select(s => s.Status));
        Assert.Equal("skipped: lab-only: HUB_E2E_ENV_FILE unset", steps[1].Detail);
        Assert.Equal(Statuses.Skipped, run.Tests.Single(t => t.Runner == "pester").Status);
    }

    [Fact]
    public void Bind_marks_steps_after_a_failed_step_not_reached()
    {
        var runs = new List<WorkstreamE2eView.RecordedRun>
        {
            Recorded(1, DateTimeOffset.UtcNow, "evaluator", """
                test suite::leftover_counter_is_read_only ... FAILED

                failures:

                ---- suite::leftover_counter_is_read_only stdout ----
                  Given Get-HubLeftoverCounts with the list calls mocked
                  -> error: the mock did not load (0.020s)

                failures:
                    suite::leftover_counter_is_read_only
                """),
        };

        var view = WorkstreamE2eView.Bind("f.feature", GherkinDocument.Parse(Feature), runs, new HashSet<string>());

        var counter = view.Scenarios[0];
        Assert.Equal(Statuses.Failed, counter.Status);
        Assert.Equal(new[] { Statuses.Failed, Statuses.NotRun, Statuses.NotRun }, counter.Steps.Select(s => s.Status));
        Assert.Equal(20, counter.Steps[0].DurationMs);
        Assert.All(counter.Steps.Skip(1), s => Assert.StartsWith("not reached", s.Detail));
    }

    [Fact]
    public void Bind_loosely_matches_a_test_whose_words_appear_in_order_in_the_title()
    {
        var doc = GherkinDocument.Parse("""
            Feature: loose
              Scenario: Hub catalog has the group in order (A11)
                Given the catalog
              Scenario: Azure modules visible to Windows PowerShell, rehearsed off the lab
                Given the modules
              Scenario: Azure modules visible to Windows PowerShell, as recorded
                Given the record
              Scenario: route answers on health and ready
                Given the routes
            """);
        var runs = new List<WorkstreamE2eView.RecordedRun>
        {
            Recorded(1, DateTimeOffset.UtcNow, "evaluator", """
                test e2e::hub_catalog_has_the_group_in_order ... ok
                test e2e::azure_modules_visible_rehearsed_off_the_lab ... ok
                test e2e::azure_modules_visible_as_recorded ... FAILED
                test e2e::route_answers_on_health ... ok
                test e2e::route_answers_on_ready ... ok
                test e2e::feature_file_maps_every_scenario ... ok
                """),
        };
        var bound = new HashSet<string>(StringComparer.Ordinal);

        var view = WorkstreamE2eView.Bind("f.feature", doc, runs, bound);

        Assert.Equal(new[] { Statuses.Passed, Statuses.Passed, Statuses.Failed }, view.Scenarios.Take(3).Select(s => s.Status));
        Assert.EndsWith("azure_modules_visible_rehearsed_off_the_lab", view.Scenarios[1].TestName);
        // Two tests fit equally well: neither is guessed.
        Assert.Equal(Statuses.NotRun, view.Scenarios[3].Status);
        Assert.Contains(Key("hub_catalog_has_the_group_in_order"), bound);
        Assert.DoesNotContain(Key("route_answers_on_health"), bound);
    }

    [Fact]
    public void Bind_keeps_each_scenario_s_result_history_newest_first()
    {
        var at = DateTimeOffset.Parse("2026-12-08T06:50:00Z");
        var runs = new List<WorkstreamE2eView.RecordedRun>
        {
            Recorded(1, at, "generator", "test e2e::leftover_counter_is_read_only ... ok"),
            Recorded(2, at.AddMinutes(1), "evaluator", "test e2e::leftover_counter_is_read_only ... ok"),
            Recorded(3, at.AddMinutes(2), "evaluator", "test e2e::leftover_counter_is_read_only ... FAILED"),
        };

        var counter = WorkstreamE2eView.Bind("f.feature", GherkinDocument.Parse(Feature), runs, new HashSet<string>()).Scenarios[0];

        Assert.Equal(Statuses.Failed, counter.Status);
        Assert.Equal(new[] { Statuses.Failed, Statuses.Passed, Statuses.Passed }, counter.History.Select(h => h.Status));
        Assert.Equal(new[] { "evaluator", "evaluator", "generator" }, counter.History.Select(h => h.Role));
    }

    // ── Durations ───────────────────────────────────────────────────────

    [Theory]
    [InlineData("355ms", 355L)]
    [InlineData("1.05s", 1050L)]
    [InlineData("2 m 3 s", 123_000L)]
    [InlineData("12 ms", 12L)]
    [InlineData("< 1 ms", 0L)]
    [InlineData("0.012s", 12L)]
    [InlineData("", null)]
    [InlineData("soon", null)]
    public void ParseDuration_reads_the_runners_formats(string text, long? ms) =>
        Assert.Equal(ms, ParseDuration(text));

    [Fact]
    public void Each_runner_s_printed_times_are_kept()
    {
        var pester = Parse("""
            Describing leftover counter is read-only
              [+] never calls Remove-* 355ms (336ms|19ms)
              [-] never calls Invoke-RestMethod 1.05s (1.04s|10ms)
            Tests completed in 2.1s
            """)!;
        var describe = Assert.Single(pester.Tests);
        Assert.Equal(1405L, describe.DurationMs);
        Assert.Equal(new long?[] { 355, 1050 }, describe.Checks!.Select(c => c.DurationMs));
        Assert.Equal(new[] { Statuses.Passed, Statuses.Failed }, describe.Checks!.Select(c => c.Status));
        Assert.Equal(2100L, pester.DurationMs);

        var dotnet = Parse("""
              Passed LeftoverCounterIsReadOnly [12 ms]
             Given Get-HubLeftoverCounts with the list calls mocked
             -> done. (0.1s)
             Then no Remove-* cmdlet is called
             -> error: a Remove call was made (0.25s)
            """)!;
        Assert.Equal(12L, Assert.Single(dotnet.Tests).DurationMs);
        Assert.Equal(new long?[] { 100, 250 }, dotnet.Steps.Select(s => s.DurationMs));
        Assert.Equal("error: a Remove call was made", dotnet.Steps[1].Detail);

        Assert.Equal(20L, Assert.Single(Parse("--- PASS: TestServiceRoutes (0.02s)")!.Tests).DurationMs);
        Assert.Equal(12L, Assert.Single(Parse("test e2e::x_y_z ... ok <0.012s>")!.Tests).DurationMs);

        // Plain libtest: no time per test, only the lower bound of a slow one and the binary's total.
        var cargo = Parse("""
            test e2e::slow_one has been running for over 60 seconds
            test e2e::fast_one ... ok
            test e2e::slow_one ... ok
            test result: ok. 2 passed; 0 failed; 0 ignored; 0 measured; 0 filtered out; finished in 76.80s
            """)!;
        var slow = cargo.Tests.Single(t => t.Key == "slowone");
        Assert.Equal((Statuses.Passed, 60_000L, true), (slow.Status, slow.DurationMs, slow.DurationAtLeast));
        Assert.Null(cargo.Tests.Single(t => t.Key == "fastone").DurationMs);
        Assert.Equal(76_800L, cargo.DurationMs);
    }

    [Fact]
    public void Bind_times_a_scenario_from_its_result_else_from_the_latest_timed_run()
    {
        var at = DateTimeOffset.Parse("2026-12-09T12:00:00Z");
        var runs = new List<WorkstreamE2eView.RecordedRun>
        {
            Recorded(1, at, "generator", """
                Describing leftover counter is read-only
                  [+] never calls Remove-* 300ms (290ms|10ms)
                  [+] lists only 200ms (190ms|10ms)
                """),
            // The latest result is cargo's, which prints no time per test.
            Recorded(2, at.AddMinutes(30), "evaluator", """
                test e2e::leftover_counter_is_read_only ... ok
                test e2e::rr0304_baseline_recorded_and_stable has been running for over 60 seconds
                test e2e::rr0304_baseline_recorded_and_stable ... FAILED
                """),
        };

        var view = WorkstreamE2eView.Bind("f.feature", GherkinDocument.Parse(Feature), runs, new HashSet<string>());

        var counter = view.Scenarios[0];
        Assert.Equal("cargo", counter.Runner);
        Assert.Equal(500L, counter.Duration!.Ms);
        Assert.False(counter.Duration.SameRun);
        Assert.Equal(("pester", "generator", at), (counter.Duration.Runner, counter.Duration.Role, counter.Duration.At));
        Assert.Equal(new[] { "never calls Remove-*", "lists only" }, counter.Checks.Select(c => c.Name));
        Assert.Equal(new long?[] { null, 500 }, counter.History.Select(h => h.DurationMs));

        var baseline = view.Scenarios[1];
        Assert.Equal((60_000L, true, true), (baseline.Duration!.Ms, baseline.Duration.AtLeast, baseline.Duration.SameRun));
        Assert.Null(view.Scenarios[2].Duration);
        Assert.All(counter.Steps, s => Assert.Null(s.DurationMs));
    }

    // ── Endpoint ────────────────────────────────────────────────────────

    [Fact]
    public async Task Endpoint_shows_an_impl_stage_its_e2e_companion_bound_to_the_runs()
    {
        using var f = new ForgeWebApplicationFactory();
        using var client = f.CreateClient();

        // Named after neither {phase}_{stage}: found by its @phase- / @stage- tags.
        await SeedStageAsync(f, new Dictionary<string, string>
        {
            ["tests/e2e/other.feature"] = OtherFeature,
            ["tests/e2e/stamp.feature"] = Feature,
        }, branchE2e: false);

        var resp = await client.GetAsync($"/api/workstreams/{ImplId}/e2e");

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(E2eId, root.GetProperty("e2eWorkstreamId").GetString());
        Assert.Equal("origin/main", root.GetProperty("sourceRef").GetString());
        var feature = Assert.Single(root.GetProperty("features").EnumerateArray());
        Assert.Equal("tests/e2e/stamp.feature", feature.GetProperty("path").GetString());
        var scenarios = feature.GetProperty("scenarios").EnumerateArray().ToList();
        Assert.Equal("passed", scenarios[0].GetProperty("status").GetString());
        Assert.Equal("passed", scenarios[0].GetProperty("steps")[0].GetProperty("status").GetString());
        Assert.True(scenarios[0].GetProperty("steps")[0].GetProperty("inherited").GetBoolean());
        Assert.Equal("skipped", scenarios[1].GetProperty("status").GetString());
        Assert.Equal("lab-only", scenarios[1].GetProperty("detail").GetString());
        Assert.Equal("not-run", scenarios[2].GetProperty("status").GetString());
        var counts = root.GetProperty("scenarios");
        Assert.Equal(1, counts.GetProperty("passed").GetInt32());
        Assert.Equal(1, counts.GetProperty("skipped").GetInt32());
        Assert.Equal(1, counts.GetProperty("notRun").GetInt32());
        var run = Assert.Single(root.GetProperty("runs").EnumerateArray());
        Assert.Equal("cargo test --features e2e", run.GetProperty("command").GetString());
        Assert.Equal("evaluator", run.GetProperty("role").GetString());
    }

    [Fact]
    public async Task Endpoint_refresh_with_no_new_commit_only_resolves_the_branch_and_a_new_commit_is_read()
    {
        using var f = new ForgeWebApplicationFactory();
        using var client = f.CreateClient();
        var (git, repo) = await SeedStageAsync(f, new Dictionary<string, string>
        {
            ["tests/e2e/other.feature"] = OtherFeature,
            ["tests/e2e/stamp.feature"] = Feature,
        }, branchE2e: true);

        // First load searches the E2E branch's tree: resolve, ls-tree, grep, and a read
        // of each of the two files that mention the stage tag. Found there, so main is not read.
        var before = git.TreeReads;
        var first = await GetTitlesAsync(client);
        Assert.Equal(5, git.TreeReads - before);
        Assert.Equal("origin/" + E2eBranch, first.SourceRef);
        Assert.Contains("leftover counter is read-only", first.Titles);

        // Nothing new on the branch: only the branch is resolved, and the view is the same.
        before = git.TreeReads;
        var second = await GetTitlesAsync(client);
        Assert.Equal(1, git.TreeReads - before);
        Assert.Equal(first.Titles, second.Titles);

        // A commit gives the branch a new tree, which is searched again.
        await git.CommitFilesAsync(repo, E2eBranch, "e2e", new Dictionary<string, string>
        {
            ["tests/e2e/stamp.feature"] = Feature.Replace("leftover counter is read-only", "leftover counter stays read-only", StringComparison.Ordinal),
        }, "rename scenario", default);
        var third = await GetTitlesAsync(client);
        Assert.Contains("leftover counter stays read-only", third.Titles);
        Assert.DoesNotContain("leftover counter is read-only", third.Titles);
    }

    [Fact]
    public async Task Endpoint_does_not_search_the_base_branch_again_when_it_has_the_e2e_branch_tree()
    {
        using var f = new ForgeWebApplicationFactory();
        using var client = f.CreateClient();

        // No feature for this stage yet; other.feature has the stage tag but not the phase tag.
        var (git, _) = await SeedStageAsync(f, new Dictionary<string, string>
        {
            ["tests/e2e/other.feature"] = OtherFeature,
        }, branchE2e: true);

        var before = git.TreeReads;
        var view = await GetTitlesAsync(client);

        // E2E branch: resolve, ls-tree, grep, read other.feature. Main: resolve only, same tree.
        Assert.Equal(5, git.TreeReads - before);
        Assert.Empty(view.Titles);
        Assert.Equal("origin/main", view.SourceRef);
    }

    private const string StageAnchor = "phase-lab-readiness/stage-stamp-probes";
    private const string ImplId = "ws-e2e-view-impl";
    private const string E2eId = "ws-e2e-view-impl-e2e";
    private const string E2eBranch = "ws/" + E2eId;
    private const string OtherFeature = "@phase-other @stage-stamp-probes\nFeature: Other\n  Scenario: x\n    Given y\n";

    /// <summary>
    /// A stage with an impl and an E2E workstream, one recorded E2E run, and
    /// <paramref name="mainFiles"/> on main; with <paramref name="branchE2e"/> the E2E branch
    /// is cut from main, so both have the same tree.
    /// </summary>
    private static async Task<(InMemoryStoryGitOps Git, RepoRow Repo)> SeedStageAsync(
        ForgeWebApplicationFactory f, IReadOnlyDictionary<string, string> mainFiles, bool branchE2e)
    {
        using var scope = f.Services.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDbContext>();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        var git = (InMemoryStoryGitOps)scope.ServiceProvider.GetRequiredService<IStoryGitOps>();
        var product = await control.Products.FirstAsync();
        var repo = new RepoRow
        {
            Id = "repo-e2e-view",
            ProductId = product.Id,
            Kind = "local",
            RemoteUrl = "file://e2e-view",
            DisplayName = "e2e-view",
            DefaultBranch = "main",
            CloneRoot = Path.Combine(Path.GetTempPath(), $"e2e-view-{Guid.NewGuid():N}"),
        };
        db.Repos.Add(repo);
        db.WorkItems.Add(new WorkItemRow
        {
            Id = "WI-e2e-view",
            Provider = "ado",
            Track = "dev",
            Type = "feature",
            State = "active",
            Title = "e2e view",
            Priority = "med",
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        db.StorySpawns.Add(new StorySpawnRow
        {
            Id = "spawn-e2e-view",
            StoryId = "WI-e2e-view",
            StoryTitle = "e2e view",
            Phase = StorySpawnPhases.Implement,
            PlanBranch = "story/WI-e2e-view/plan",
            BaseBranch = "main",
            DecompositionApproved = true,
            RepoId = repo.Id,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            StoryPoints = 3,
        });
        db.Workstreams.Add(Ws(ImplId, StageAnchor, WorkstreamCategories.Impl, repo.Id));
        db.Workstreams.Add(Ws(E2eId, StageAnchor + CrewStoryArtifactStrategy.QaE2eAnchorSuffix, WorkstreamCategories.QaE2e, repo.Id));
        db.TaskTranscriptEvents.Add(Event(E2eId, "task.toolcall", new { role = "evaluator", toolCallId = "c1", toolPayload = JsonSerializer.Serialize(new { command = "cargo test --features e2e" }) }));
        db.TaskTranscriptEvents.Add(Event(E2eId, "task.toolresult", new
        {
            role = "evaluator",
            toolCallId = "c1",
            toolPayload = JsonSerializer.Serialize(new
            {
                content = "test e2e::leftover_counter_is_read_only ... ok\n"
                    + "test e2e::rr0304_baseline_recorded_and_stable ... ignored, lab-only\n"
                    + "test result: ok. 1 passed; 0 failed; 1 ignored; 0 measured; 0 filtered out; finished in 0.10s",
            }),
        }));
        await control.SaveChangesAsync();
        await db.SaveChangesAsync();

        await git.EnsureBranchAsync(repo, "main", "main", default);
        await git.CommitFilesAsync(repo, "main", "seed", new Dictionary<string, string>(mainFiles), "seed feature", default);
        if (branchE2e)
        {
            await git.EnsureBranchAsync(repo, E2eBranch, "main", default);
        }

        return (git, repo);
    }

    private static async Task<(string? SourceRef, List<string> Titles)> GetTitlesAsync(HttpClient client)
    {
        var resp = await client.GetAsync($"/api/workstreams/{ImplId}/e2e");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        using var json = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var titles = root.GetProperty("features").EnumerateArray()
            .SelectMany(x => x.GetProperty("scenarios").EnumerateArray())
            .Select(x => x.GetProperty("title").GetString()!)
            .ToList();
        return (root.GetProperty("sourceRef").GetString(), titles);
    }

    private static WorkstreamE2eView.RecordedRun Recorded(long id, DateTimeOffset at, string role, string output) =>
        new(id, at, role, null, null, Parse(output)!);

    private static WorkstreamRow Ws(string id, string anchor, string category, string repoId) => new()
    {
        Id = id,
        Name = id,
        Epic = "WI-e2e-view",
        Branch = $"ws/{id}",
        Base = "main",
        Status = "active",
        RepoId = repoId,
        StorySpawnId = "spawn-e2e-view",
        PlanAnchor = anchor,
        Category = category,
        PrsJson = "[]",
        AgentsJson = "[]",
        CardsJson = "[]",
        DepsJson = "[]",
    };

    private static TaskTranscriptEventRow Event(string workItemId, string kind, object payload) => new()
    {
        WorkItemId = workItemId,
        Kind = kind,
        At = DateTimeOffset.UtcNow,
        PayloadJson = JsonSerializer.Serialize(payload),
    };
}
