// -----------------------------------------------------------------------
// <copyright file="QaE2eStagePassGateTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A qa-e2e stage passes only when its scenarios pass. harness:DSH-M5 stage
/// 1.3-e2e (2026-12-08) passed at 100 with four of its five scenarios failing:
/// the evaluator deferred the missing implementation as "outside this stage",
/// and Forge never ran the scenarios itself. The evaluator rule now refuses
/// that deferral, and the post-pass gate runs the stage's own scenarios.
/// </summary>
public class QaE2eStagePassGateTests
{
    private static CrewStoryArtifactStrategy.QaE2ePromptInputs Inputs(string ecosystem) =>
        new(
            StoryId: "harness:DSH-M5",
            StoryTitle: "fixture",
            StoryDescription: "fixture",
            WorkstreamId: "ws-fixture-e2e",
            WorkstreamName: "Fixture -- E2E",
            PhaseSlug: "m5-entry-and-gate-scaffolding",
            StageSlug: "m5-architecture-rules",
            TestScenarios: new[] { "row one", "row two" },
            ImplDiff: "diff",
            SetupType: E2eSetupType.Inline,
            SetupBlockMarkdown: string.Empty,
            AttachmentPromptSection: string.Empty,
            Ecosystem: ecosystem,
            UseBddPattern: true,
            DotnetTestFramework: "mstest");

    [Fact]
    public void Go_Gate_Command_Runs_Only_The_Stage_Scenarios_In_The_Changed_Package()
    {
        var command = CrewStoryArtifactStrategy.StageE2eGateCommand(Inputs("go"));
        const string Filter = "-run '^TestE2E_m5_entry_and_gate_scaffolding_m5_architecture_rules$'";
        Assert.Equal($"go test -count=1 -timeout 30m -tags e2e {Filter} ./...", command);

        // The go.work gate narrows ./... to the package the diff touched and keeps the filter,
        // so sibling stages' scenarios in the same package do not run.
        var scoped = GoWorkspaceGate.ScopeTestCommandToPackages(
            command,
            "src/harness",
            new[] { "src/go", "src/harness", "tools/harness-gate" },
            new[] { "src/harness/test/e2e/harness-DSH-M5/m5_steps_test.go", "src/harness/test/e2e/harness-DSH-M5/m5.feature" });
        Assert.Equal($"go test -count=1 -timeout 30m -tags e2e {Filter} ./test/e2e/harness-DSH-M5/...", scoped);
    }

    [Theory]
    [InlineData("rust")]
    [InlineData("python")]
    [InlineData("dotnet")]
    public void Other_Ecosystems_Gate_On_The_Stage_Run_Command(string ecosystem)
    {
        var inputs = Inputs(ecosystem);
        Assert.Equal(CrewStoryArtifactStrategy.StageE2eRunCommand(inputs), CrewStoryArtifactStrategy.StageE2eGateCommand(inputs));
    }

    /// <summary>
    /// The pre-merge gate runs the E2E stage's own suite too. hci:HUB-E2E-PORT
    /// 7.4-e2e (2026-12-14): after a review fix the pre-merge gate ran only
    /// `cargo test` (3.6 s) and the PR merged without the stage's suite.
    /// </summary>
    [Fact]
    public void Pre_Merge_Gate_Runs_The_Same_Stage_Suite_As_The_Post_Pass_Gate()
    {
        var e2e = new WorkstreamRow
        {
            Id = "ws-hci-hub-e2e-port-phase-cpi-black-box-suites-stage-cpi-install-and-he-e10-on-rr0304-e2e",
            Name = "CPI install and HE-E10 on rr0304 -- E2E",
            Category = WorkstreamCategories.QaE2e,
            PlanAnchor = "phase-cpi-black-box-suites/stage-cpi-install-and-he-e10-on-rr0304/e2e",
        };

        Assert.Equal(
            "cargo test --features e2e cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304",
            CrewStoryArtifactStrategy.PreMergeStageE2eCommand(e2e, "hci:HUB-E2E-PORT", "rust"));

        // Go: the same command the qa-e2e loop's post-pass gate runs.
        var inputs = Inputs("go") with { PhaseSlug = "cpi-black-box-suites", StageSlug = "cpi-install-and-he-e10-on-rr0304" };
        Assert.Equal(
            CrewStoryArtifactStrategy.StageE2eGateCommand(inputs),
            CrewStoryArtifactStrategy.PreMergeStageE2eCommand(e2e, "harness:DSH-M5", "go"));
    }

    [Fact]
    public void Pre_Merge_Gate_Adds_No_Suite_For_An_Implementation_Stage()
    {
        var impl = new WorkstreamRow
        {
            Id = "ws-hci-hub-e2e-port-phase-cpi-black-box-suites-stage-cpi-install-and-he-e10-on-rr0304",
            Name = "CPI install and HE-E10 on rr0304",
            Category = "impl",
            PlanAnchor = "phase-cpi-black-box-suites/stage-cpi-install-and-he-e10-on-rr0304",
        };

        Assert.Null(CrewStoryArtifactStrategy.PreMergeStageE2eCommand(impl, "hci:HUB-E2E-PORT", "rust"));
    }

    [Fact]
    public void Evaluator_Does_Not_Pass_A_Red_Scenario_Or_Defer_The_Implementation()
    {
        var eval = CrewStoryArtifactStrategy.BuildQaE2ePrompt(Inputs("go"), evaluator: true);
        Assert.Contains("AND every scenario PASSES when you run it", eval);
        Assert.Contains("The implementation this stage\n", eval.Replace("\r\n", "\n"));
        Assert.Contains("verifies is never \"outside this stage\"", eval);
        Assert.Contains("This overrides the deferral rule in your brief", eval);

        var gen = CrewStoryArtifactStrategy.BuildQaE2ePrompt(Inputs("go"), evaluator: false);
        Assert.DoesNotContain("every scenario PASSES when you run it", gen);
    }
}