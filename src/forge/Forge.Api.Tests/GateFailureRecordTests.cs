// -----------------------------------------------------------------------
// <copyright file="GateFailureRecordTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Text.Json;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// The gate failure a gen/eval loop carries into its next iteration survives a
/// Forge.Api restart. Regression for hci:HUB-E2E-PORT stage 7.4-e2e (2026-12-14):
/// the test gate rejected iteration 2's pass at 1:28 PM; after the 2:27 PM restart
/// iteration 3 was told of no failure and its rejected passes were back at 0.
/// </summary>
public sealed class GateFailureRecordTests
{
    private const string Command = "cargo test --features e2e cpi_black_box_suites_cpi_install_and_he_e10_on_rr0304";

    private static readonly StoryBuildResult TimedOut = new(
        Success: false,
        ExitCode: -1,
        ErrorCount: 0,
        WarningCount: 0,
        ErrorSummary: "(Second run. ...)\n`cargo test` timed out after 8.0min",
        Duration: TimeSpan.FromSeconds(960.33),
        TimedOut: true,
        LogPath: @"E:\w\.forge\logs\test-2.log",
        LogRelPath: ".forge/logs/test-2.log");

    [Fact]
    public void Payload_Round_Trips_Through_The_Transcript_Serializer()
    {
        var record = GateFailureRecord.From("test", Command, iter: 2, postPass: true, TimedOut, consecutiveGateFailure: 0, postPassRecoveryAttempts: 1);

        // TaskChannel.EmitAsync serializes the payload with the default options.
        var parsed = GateFailureRecord.Parse(JsonSerializer.Serialize(record));

        Assert.Equal(record, parsed);
        var result = parsed!.ToResult();
        Assert.False(result.Success);
        Assert.True(result.TimedOut);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal(TimedOut.ErrorSummary, result.ErrorSummary);
        Assert.Equal(TimedOut.LogPath, result.LogPath);
        Assert.Equal(960.33, result.Duration.TotalSeconds, 2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"iter\":2}")]
    public void Parse_Rejects_A_Payload_Without_A_Stage_And_Command(string? payload)
    {
        Assert.Null(GateFailureRecord.Parse(payload));
    }

    [Fact]
    public async Task FindOutstandingAsync_Returns_The_Failure_Until_It_Is_Cleared_And_Notes_A_Later_Retry()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient())
        {
            // Boots the host and migrates the database.
        }

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string wi = "ws-gate-failure-carried";
        var at = new DateTimeOffset(2026, 12, 14, 21, 28, 28, TimeSpan.Zero);

        Assert.Null(await GateFailureRecord.FindOutstandingAsync(db, wi, default));

        var carried = GateFailureRecord.From("test", Command, 2, true, TimedOut, 0, 1);
        Add(db, wi, GateFailureRecord.CarriedKind, JsonSerializer.Serialize(carried), at);
        Add(db, "ws-other", GateFailureRecord.ClearedKind, "{\"iter\":3}", at.AddMinutes(1));
        Add(db, wi, "task.iteration.started", "{\"iter\":3}", at.AddMinutes(2));
        await db.SaveChangesAsync();

        var found = await GateFailureRecord.FindOutstandingAsync(db, wi, default);
        Assert.NotNull(found);
        Assert.Equal(carried, found!.Failure);
        Assert.False(found.RetriedSince);

        // Retry gives a new set of attempts: the failure still stands, its counts do not.
        Add(db, wi, StorySpawnOrchestrator.OperatorRetryKind, "{\"actor\":\"op\"}", at.AddMinutes(10));
        await db.SaveChangesAsync();
        found = await GateFailureRecord.FindOutstandingAsync(db, wi, default);
        Assert.NotNull(found);
        Assert.True(found!.RetriedSince);

        // A gate chain that passed clears it.
        Add(db, wi, GateFailureRecord.ClearedKind, "{\"iter\":3}", at.AddMinutes(15));
        await db.SaveChangesAsync();
        Assert.Null(await GateFailureRecord.FindOutstandingAsync(db, wi, default));

        // A later failure stands again, with no Retry after it.
        var next = GateFailureRecord.From("build", "cargo build", 4, false, TimedOut with { TimedOut = false, ExitCode = 101, ErrorCount = 3 }, 1, 1);
        Add(db, wi, GateFailureRecord.CarriedKind, JsonSerializer.Serialize(next), at.AddMinutes(30));
        await db.SaveChangesAsync();
        found = await GateFailureRecord.FindOutstandingAsync(db, wi, default);
        Assert.Equal(next, found!.Failure);
        Assert.False(found.RetriedSince);
    }

    [Fact]
    public void The_Count_That_Stops_The_Stage_Round_Trips_And_Is_Zero_In_An_Older_Record()
    {
        var record = GateFailureRecord.From("build", "cargo build", 4, false, TimedOut with { TimedOut = false, ExitCode = 101 }, 3, 0)
            with { ConsecutiveHardGateFailure = 1 };
        var json = JsonSerializer.Serialize(record);

        Assert.Equal(1, GateFailureRecord.Parse(json)!.ConsecutiveHardGateFailure);
        Assert.Equal(3, GateFailureRecord.Parse(json)!.ConsecutiveGateFailure);

        var older = json.Replace("\"ConsecutiveHardGateFailure\":1", "\"Unused\":1", StringComparison.Ordinal);
        Assert.NotEqual(json, older);
        Assert.Equal(0, GateFailureRecord.Parse(older)!.ConsecutiveHardGateFailure);
        Assert.Equal(3, GateFailureRecord.Parse(older)!.ConsecutiveGateFailure);
    }

    [Fact]
    public void Carried_And_Cleared_Events_Are_Kept_From_Eviction()
    {
        Assert.Contains(GateFailureRecord.CarriedKind, Forge.Api.Realtime.TaskChannel.NeverEvictKinds);
        Assert.Contains(GateFailureRecord.ClearedKind, Forge.Api.Realtime.TaskChannel.NeverEvictKinds);
    }

    private static void Add(ProductDbContext db, string workItemId, string kind, string payload, DateTimeOffset at) =>
        db.TaskTranscriptEvents.Add(new TaskTranscriptEventRow
        {
            WorkItemId = workItemId,
            Kind = kind,
            PayloadJson = payload,
            At = at,
        });
}