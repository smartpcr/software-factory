// -----------------------------------------------------------------------
// <copyright file="OffTaskScopeFromPlanTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.IO;
using System.Linq;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// The off-task guard's declared scope comes from the files a stage's brief and
/// plan section name. On harness:DSH-M5 (2026-12-08) three stages stalled as
/// off-task while building what their briefs asked: Stage 5.4's section was read
/// from a later stage's Dependencies list (where its anchor first appears) to the
/// end of the plan, so its 92 targets were other stages' files; Stage 10.1's new
/// package `x/sessionshare` was not a target at all (a directory, under a
/// directory that does not exist yet), so its scope shrank to its test folder.
/// </summary>
public class OffTaskScopeFromPlanTests
{
    private const string Plan = """
        # Phase 1: External Children

        ## Stage 1.1: MCP Account Linking

        ### Implementation Steps
        - [ ] add `src/harness/internal/connect/mcp/oauth`: PKCE link and unlink.
        - [ ] write `src/harness/internal/connect/connector/connector.go`.

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios
        - [ ] Scenario: link -- Given a stub, When linking, Then a token is stored

        ## Stage 1.2: Background Jobs

        ### Implementation Steps
        - [ ] write `src/harness/internal/jobs/runner.go`.

        ### Dependencies
        - {ANCHOR}

        ### Test Scenarios
        - [ ] Scenario: job -- Given a job, When it runs, Then it ends

        # Phase 2: Sharing

        ## Stage 2.1: Live Share

        ### Implementation Steps
        - [ ] write `src/harness/internal/testkit/scenarios/xshare_viewer_scenario_test.go`.

        ### Dependencies
        - _none — start stage_

        ### Test Scenarios
        - [ ] Scenario: share -- Given a session, When shared, Then a viewer reads it
        """;

    [Fact]
    public void A_Stage_Section_Is_Its_Own_Heading_Block_Even_When_Another_Stage_Lists_Its_Anchor_First()
    {
        var anchor = PlanParser.Parse(Plan).AllStages().First().Anchor;
        var plan = Plan.Replace("{ANCHOR}", anchor);
        Assert.Contains(anchor, plan); // the anchor text appears only in Stage 1.2's Dependencies

        var section = CrewStoryArtifactStrategy.PlanStageSection(plan, anchor);

        Assert.StartsWith("## Stage 1.1: MCP Account Linking", section);
        Assert.Contains("connect/connector/connector.go", section);
        Assert.DoesNotContain("jobs/runner.go", section);
        Assert.DoesNotContain("xshare_viewer_scenario_test.go", section);

        // The content-hash suffix and a qa-e2e workstream's suffix read the same stage.
        Assert.Equal(section, CrewStoryArtifactStrategy.PlanStageSection(plan, anchor + "@1a2b3c4d"));
        Assert.Equal(section, CrewStoryArtifactStrategy.PlanStageSection(plan, anchor + CrewStoryArtifactStrategy.QaE2eAnchorSuffix));
        Assert.Empty(CrewStoryArtifactStrategy.PlanStageSection(plan, "phase-x/stage-unknown"));

        // The last stage runs to the end of the plan.
        var last = PlanParser.Parse(plan).AllStages().Last().Anchor;
        Assert.EndsWith("Then a viewer reads it", CrewStoryArtifactStrategy.PlanStageSection(plan, last).TrimEnd());
    }

    [Fact]
    public void A_Package_Directory_The_Stage_Adds_Is_A_Target()
    {
        var targets = CrewStoryArtifactStrategy.ExtractTargetPaths(
            "57.1: add `src/harness/internal/x/sessionshare`: `Shares.Create/List/Stop/StopAll`. "
            + "Pin `src/go/v0.1.5`; see `tools/harness-gate`; edit `src/harness/internal/x/sessionshare/share.go`.");

        Assert.Equal(
            new[] { "src/harness/internal/x/sessionshare/", "src/harness/internal/x/sessionshare/share.go" },
            targets);
    }

    [Fact]
    public void A_New_Package_Under_An_Existing_Area_Survives_And_Scopes_Its_Own_Files()
    {
        var root = Path.Combine(Path.GetTempPath(), $"ws-targets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Combine(root, "src", "harness", "internal", "testkit", "scenarios"));
        try
        {
            var kept = CrewStoryArtifactStrategy.FilterTargetsToExisting(root, new[]
            {
                "src/harness/internal/x/sessionshare/",                                   // new package, `internal` exists
                "src/harness/internal/testkit/scenarios/xshare_viewer_scenario_test.go", // new file, dir exists
                "src/CodeIntelligence/Disclose.cs",                                        // made up: only `src` exists
            });

            Assert.Equal(
                new[] { "src/harness/internal/x/sessionshare/", "src/harness/internal/testkit/scenarios/xshare_viewer_scenario_test.go" },
                kept);

            var keys = WorkstreamScopeGuard.ScopeKeysFromTargets(kept);
            Assert.Contains("src/harness/internal/x", keys);
            Assert.True(WorkstreamScopeGuard.IsInScope("src/harness/internal/x/sessionshare/share.go", keys));
            Assert.False(WorkstreamScopeGuard.IsInScope("src/harness/internal/host/auth/auth.go", keys));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort */ }
        }
    }
}
