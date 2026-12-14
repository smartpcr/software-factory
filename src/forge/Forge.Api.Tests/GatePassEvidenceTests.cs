// -----------------------------------------------------------------------
// <copyright file="GatePassEvidenceTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Threading.Tasks;
using Forge.Api.Persistence;
using Forge.Api.Services.Stories;
using Forge.Api.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// <see cref="GatePassEvidence"/>: the evaluator is told when Forge's own gate
/// chain passed on the code it is reviewing (harness:DSH-M5 stage 2.4,
/// 2026-12-13: told nothing, it re-ran a 15-minute gate, lost its turn, and the
/// stage stopped for three iterations without a file change at score 88).
/// </summary>
public sealed class GatePassEvidenceTests
{
    private const string Head = "0e6532d5aa11bb22cc33dd44ee55ff6677889900";
    private const string Build = "pwsh -NoProfile -Command \"$env:GOWORK='off'; go -C tools/harness-gate run . --root ../.. --through vet\"";
    private const string Test = "go test -count=1 ./...";

    [Fact]
    public void EvaluatorNote_StatesThePassWhileTheWorktreeHoldsThatCommit()
    {
        var note = GatePassEvidence.EvaluatorNote(new GatePassEvidence(Head, 7, Build, Test), Head);

        Assert.NotNull(note);
        Assert.Contains("commit `0e6532d5` in iteration 7 and no stage failed", note);
        Assert.Contains("The worktree head is still that commit.", note);
        Assert.Contains("- Build gate: `" + Build + "`", note);
        Assert.Contains("- Test gate: `" + Test + "`", note);
        Assert.Contains("Do not run the same commands again", note);
    }

    [Fact]
    public void EvaluatorNote_CoversAHeadWhoseOnlyChangesSinceAreRecords()
    {
        const string recordsHead = "1111111122222222333333334444444455555555";
        var note = GatePassEvidence.EvaluatorNote(new GatePassEvidence(Head, null, Build, null), recordsHead, recordsHead);

        Assert.NotNull(note);
        Assert.Contains("commit `0e6532d5` and no stage failed", note);
        Assert.Contains("The worktree head is now `11111111`; the commits since that run changed only records", note);
        Assert.DoesNotContain("- Test gate:", note);
    }

    [Theory]
    [InlineData("9999999900000000aaaaaaaabbbbbbbbcccccccc", null)]
    [InlineData("9999999900000000aaaaaaaabbbbbbbbcccccccc", "1111111122222222333333334444444455555555")]
    [InlineData(null, null)]
    [InlineData("", Head)]
    public void EvaluatorNote_SaysNothingForCodeTheChainDidNotRunOn(string? head, string? recordsOnlyHead)
    {
        Assert.Null(GatePassEvidence.EvaluatorNote(new GatePassEvidence(Head, 7, Build, Test), head, recordsOnlyHead));
    }

    [Fact]
    public void EvaluatorNote_SaysNothingWithoutAPassOrAGateCommand()
    {
        Assert.Null(GatePassEvidence.EvaluatorNote(null, Head));
        Assert.Null(GatePassEvidence.EvaluatorNote(new GatePassEvidence(Head, 7, null, " "), Head));
        Assert.Null(GatePassEvidence.EvaluatorNote(new GatePassEvidence(" ", 7, Build, Test), Head));
    }

    [Fact]
    public void Parse_ReadsThePassEventAndRejectsOneWithoutACommit()
    {
        var pass = GatePassEvidence.Parse("{\"iter\":7,\"headSha\":\"" + Head + "\",\"buildCommand\":\"b\",\"testCommand\":null}");

        Assert.Equal(new GatePassEvidence(Head, 7, "b", null), pass);
        Assert.Null(GatePassEvidence.Parse("{\"iter\":7,\"buildCommand\":\"b\"}"));
        Assert.Null(GatePassEvidence.Parse("not json"));
        Assert.Null(GatePassEvidence.Parse("[]"));
        Assert.Null(GatePassEvidence.Parse(null));
    }

    [Fact]
    public async Task FindLatestAsync_ReturnsThePassOnlyWhileNoGateFailedAfterIt()
    {
        using var f = new ForgeWebApplicationFactory();
        using (f.CreateClient())
        {
            // Boots the host and migrates the database.
        }

        using var scope = f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        const string wi = "ws-gate-pass-find";
        var at = new DateTimeOffset(2026, 12, 14, 0, 32, 0, TimeSpan.Zero);

        Assert.Null(await GatePassEvidence.FindLatestAsync(db, wi, default));

        Add(db, wi, "task.build-gate.failed", "{\"iter\":6}", at.AddHours(-3));
        Add(db, wi, GatePassEvidence.Kind, "{\"iter\":7,\"headSha\":\"" + Head + "\",\"buildCommand\":\"b\",\"testCommand\":\"t\"}", at);
        Add(db, "ws-other", "task.test-gate.failed", "{\"iter\":1}", at.AddMinutes(1));
        Add(db, wi, "task.iteration.scored", "{\"iter\":7}", at.AddMinutes(2));
        await db.SaveChangesAsync();

        Assert.Equal(new GatePassEvidence(Head, 7, "b", "t"), await GatePassEvidence.FindLatestAsync(db, wi, default));

        Add(db, wi, "task.gate-failed.detected", "{\"iter\":8}", at.AddMinutes(30));
        await db.SaveChangesAsync();

        Assert.Null(await GatePassEvidence.FindLatestAsync(db, wi, default));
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