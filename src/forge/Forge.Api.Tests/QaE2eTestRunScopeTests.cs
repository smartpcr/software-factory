// -----------------------------------------------------------------------
// <copyright file="QaE2eTestRunScopeTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// qa-e2e agents run only their stage's suite and only the rows that changed,
/// and wait on a run instead of sleeping (harness:DSH-M4 stages 10.3-e2e and
/// 10.5-e2e, 2026-12-07); the evaluator is told which files changed since its
/// last verdict (<see cref="WorktreeContentTree"/>).
/// </summary>
public class QaE2eTestRunScopeTests
{
    private static CrewStoryArtifactStrategy.QaE2ePromptInputs Inputs(string ecosystem) =>
        new(
            StoryId: "harness:DSH-M4",
            StoryTitle: "fixture",
            StoryDescription: "fixture",
            WorkstreamId: "ws-fixture-e2e",
            WorkstreamName: "Fixture -- E2E",
            PhaseSlug: "ui-and-release-candidate-acceptance",
            StageSlug: "m4-closure-and-enabling-table",
            TestScenarios: new[] { "row one", "row two" },
            ImplDiff: "diff",
            SetupType: E2eSetupType.Inline,
            SetupBlockMarkdown: string.Empty,
            AttachmentPromptSection: string.Empty,
            Ecosystem: ecosystem,
            UseBddPattern: true,
            DotnetTestFramework: "mstest");

    [Fact]
    public void Go_Prompts_Scope_Runs_To_The_Stage_Suite_And_Wait_On_The_Run()
    {
        var inputs = Inputs("go");
        var gen = CrewStoryArtifactStrategy.BuildQaE2ePrompt(inputs, evaluator: false);
        var eval = CrewStoryArtifactStrategy.BuildQaE2ePrompt(inputs, evaluator: true);
        const string Scoped = "go test -count=1 -timeout 30m -tags e2e -run '^TestE2E_ui_and_release_candidate_acceptance_m4_closure_and_enabling_table$' ./test/e2e/harness-DSH-M4/";

        foreach (var prompt in new[] { gen, eval })
        {
            Assert.Contains("## Running tests", prompt);
            Assert.Contains(Scoped, prompt);
            Assert.Contains("Never the whole e2e tree", prompt);
            Assert.Contains("Wait-Process -Id <pid>", prompt);
            Assert.Contains("Never wait with `Start-Sleep`", prompt);
        }

        Assert.Contains("Run only the rows you changed", gen);
        Assert.Contains("## Waiting on long background work", gen);
        Assert.Contains(".forge/waiting.json", gen);

        Assert.Contains("Run only the rows that changed", eval);
        Assert.Contains("Do not wait for the generator's background runs", eval);
        Assert.DoesNotContain(".forge/waiting.json", eval);
    }

    [Theory]
    [InlineData("rust", "cargo test --features e2e ui_and_release_candidate_acceptance_m4_closure_and_enabling_table")]
    [InlineData("python", "pytest -m e2e -k ui_and_release_candidate_acceptance_m4_closure_and_enabling_table")]
    [InlineData("dotnet", "dotnet test --filter \"Category=e2e&FullyQualifiedName~ui_and_release_candidate_acceptance_m4_closure_and_enabling_table\"")]
    public void Stage_Run_Command_Uses_The_Ecosystem_Filter(string ecosystem, string expected)
    {
        Assert.Equal(expected, CrewStoryArtifactStrategy.StageE2eRunCommand(Inputs(ecosystem)));
    }

    [Fact]
    public void Gherkin_Prompts_Require_The_Step_Trace_The_E2e_Tab_Reads()
    {
        var rust = Inputs("rust");
        var gen = CrewStoryArtifactStrategy.BuildQaE2ePrompt(rust, evaluator: false);
        var eval = CrewStoryArtifactStrategy.BuildQaE2ePrompt(rust, evaluator: true);

        foreach (var prompt in new[] { gen, eval })
        {
            Assert.Contains("## Step trace", prompt);
            Assert.Contains("  -> done. (0.012s)", prompt);
            Assert.Contains("cargo test --features e2e ui_and_release_candidate_acceptance_m4_closure_and_enabling_table -- --show-output", prompt);
        }

        Assert.Contains("steps print no trace is incomplete", eval);
        Assert.DoesNotContain("steps print no trace is incomplete", gen);
        Assert.Contains("`t.Failed()`", CrewStoryArtifactStrategy.BuildQaE2ePrompt(Inputs("go"), evaluator: false));

        // Plain-test mode has no Gherkin steps to trace.
        var plain = Inputs("rust") with { UseBddPattern = false };
        Assert.DoesNotContain("## Step trace", CrewStoryArtifactStrategy.BuildQaE2ePrompt(plain, evaluator: false));
    }

    [Fact]
    public void Evaluator_Header_Covers_First_Changed_Unchanged_And_Unknown()
    {
        Assert.Contains("first verdict in this run", WorktreeContentTree.EvaluatorHeader(null, firstVerdict: true));
        Assert.Contains("treat every row as changed", WorktreeContentTree.EvaluatorHeader(null, firstVerdict: false));
        Assert.Contains("No file changed", WorktreeContentTree.EvaluatorHeader(Array.Empty<string>(), firstVerdict: false));

        var changed = WorktreeContentTree.EvaluatorHeader(new[] { "a/b_test.go" }, firstVerdict: false);
        Assert.Contains("1 file(s) changed since your last verdict", changed);
        Assert.Contains("- `a/b_test.go`", changed);
    }

    [Fact]
    public async Task Snapshots_Report_Tracked_And_Untracked_Changes_And_Leave_The_Index_Alone()
    {
        var root = Path.Combine(Path.GetTempPath(), "forge-snap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Git(root, "init", "-q");
            Git(root, "config", "user.email", "t@example.invalid");
            Git(root, "config", "user.name", "t");
            File.WriteAllText(Path.Combine(root, "kept.txt"), "one");
            File.WriteAllText(Path.Combine(root, "edited.txt"), "one");
            File.WriteAllText(Path.Combine(root, ".gitignore"), "bin/\n");
            Git(root, "add", "-A");
            Git(root, "commit", "-q", "-m", "base");
            File.WriteAllText(Path.Combine(root, "staged.txt"), "staged");
            Git(root, "add", "staged.txt");

            var before = await WorktreeContentTree.TreeAsync(root, CancellationToken.None);
            Assert.NotNull(before);

            File.WriteAllText(Path.Combine(root, "edited.txt"), "two");
            File.WriteAllText(Path.Combine(root, "new.txt"), "new");
            Directory.CreateDirectory(Path.Combine(root, ".forge"));
            File.WriteAllText(Path.Combine(root, ".forge", "notes.md"), "scratch");
            Directory.CreateDirectory(Path.Combine(root, "bin"));
            File.WriteAllText(Path.Combine(root, "bin", "out.dll"), "ignored");

            var after = await WorktreeContentTree.TreeAsync(root, CancellationToken.None);
            Assert.NotNull(after);
            var changed = await WorktreeContentTree.ChangedAsync(root, before!, after!, CancellationToken.None);

            Assert.Equal(new[] { "edited.txt", "new.txt" }, changed);

            // The real index still holds only the agent's own staged file.
            Assert.Equal("staged.txt", Git(root, "diff", "--cached", "--name-only").Trim());

            var same = await WorktreeContentTree.TreeAsync(root, CancellationToken.None);
            Assert.Empty((await WorktreeContentTree.ChangedAsync(root, after!, same!, CancellationToken.None))!);
        }
        finally
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                }

                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // best effort
            }
        }
    }

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEnd();
        p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)} exited {p.ExitCode}");
        return stdout;
    }
}