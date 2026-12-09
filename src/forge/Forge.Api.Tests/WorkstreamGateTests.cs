// -----------------------------------------------------------------------
// <copyright file="WorkstreamGateTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Collections.Generic;
using System.Linq;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// A dependency on "X — E2E" also waits for X, but only for a stage that has
/// not started. Regression for harness:DSH-M5 (2026-12-08): a plan revision
/// reopened "M5 Architecture Rules" after its E2E had completed, and 14 stages
/// already 1-6 iterations in stopped behind it with nothing on screen saying why.
/// </summary>
public sealed class WorkstreamGateTests
{
    private static readonly List<WorkstreamRow> Rows = new()
    {
        Row("ws-m5", "M5 Architecture Rules", "active", "phase-m5/stage-m5-architecture-rules"),
        Row("ws-m5-e2e", "M5 Architecture Rules — E2E", "complete", "phase-m5/stage-m5-architecture-rules/e2e"),
        Row("ws-speech", "Speech Transcription", "active", "phase-voice/stage-speech"),
        Row("ws-bedrock", "Bedrock Providers", "planning", "phase-cloud/stage-bedrock"),
        Row("ws-speech-e2e", "Speech Transcription — E2E", "active", "phase-voice/stage-speech/e2e"),
    };

    private static readonly Dictionary<string, HashSet<string>> Deps = new()
    {
        ["ws-speech"] = new() { "ws-m5-e2e" },
        ["ws-bedrock"] = new() { "ws-m5-e2e" },
        ["ws-speech-e2e"] = new() { "ws-speech" },
    };

    [Fact]
    public void A_stage_already_under_way_is_not_held_by_the_stage_behind_a_finished_e2e()
    {
        var gate = WorkstreamGate.EffectiveDeps(Rows[2], Rows, Deps, started: true);

        Assert.Equal(new[] { "ws-m5-e2e" }, gate);
        Assert.Empty(WorkstreamGate.Blocking(gate, Rows));
    }

    [Fact]
    public void A_stage_that_has_not_started_waits_for_the_stage_its_e2e_dependency_tests()
    {
        var gate = WorkstreamGate.EffectiveDeps(Rows[3], Rows, Deps, started: false);

        Assert.Contains("ws-m5", gate);
        Assert.Equal("M5 Architecture Rules", Assert.Single(WorkstreamGate.Blocking(gate, Rows)).Name);
    }

    [Fact]
    public void An_e2e_stage_waits_for_its_own_stage_and_historic_or_cancelled_dependencies_count_as_done()
    {
        Assert.Equal("ws-speech", Assert.Single(WorkstreamGate.Blocking(WorkstreamGate.EffectiveDeps(Rows[4], Rows, Deps, started: false), Rows)).Id);

        var rows = Rows.Select(r => r.Id == "ws-m5" ? Row(r.Id, r.Name, WorkstreamStatuses.Historic, r.PlanAnchor!) : r).ToList();
        Assert.Empty(WorkstreamGate.Blocking(WorkstreamGate.EffectiveDeps(rows[3], rows, Deps, started: false), rows));
    }

    private static WorkstreamRow Row(string id, string name, string status, string anchor) =>
        new() { Id = id, Name = name, Status = status, PlanAnchor = anchor, Branch = "ws/" + id, Epic = "E", StorySpawnId = "spawn-x" };
}