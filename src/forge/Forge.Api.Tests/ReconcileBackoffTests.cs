// -----------------------------------------------------------------------
// <copyright file="ReconcileBackoffTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using Forge.Api.Services.Stories;
using Xunit;

/// <summary>
/// The scheduler re-reads an unchanged plan less and less often, and at once
/// again when a reconcile changes something (<see cref="ReconcileBackoff"/>).
/// </summary>
public class ReconcileBackoffTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 7, 23, 0, 0, TimeSpan.Zero);

    private static PlanReconciler.ReconciliationReport Report(int added = 0, bool artifact = false) =>
        new("spawn-a", 66, added, 0, 0, 0, 0, 0, 66 - added, artifact);

    [Fact]
    public void Unchanged_Plans_Back_Off_From_One_To_Ten_Minutes()
    {
        var b = new ReconcileBackoff();
        Assert.True(b.IsDue("spawn-a", T0));

        var now = T0;
        foreach (var minutes in new[] { 1, 2, 4, 8, 10, 10 })
        {
            b.Record("spawn-a", Report(), now);
            Assert.False(b.IsDue("spawn-a", now.AddMinutes(minutes).AddSeconds(-1)));
            Assert.True(b.IsDue("spawn-a", now.AddMinutes(minutes)));
            now = now.AddMinutes(minutes);
        }

        // Another spawn is unaffected.
        Assert.True(b.IsDue("spawn-b", T0));
    }

    [Fact]
    public void A_Missing_Plan_Backs_Off_And_A_Change_Resets()
    {
        var b = new ReconcileBackoff();
        b.Record("spawn-a", null, T0);
        b.Record("spawn-a", null, T0.AddMinutes(1));
        Assert.False(b.IsDue("spawn-a", T0.AddMinutes(2)));

        b.Record("spawn-a", Report(added: 1), T0.AddMinutes(3));
        Assert.True(b.IsDue("spawn-a", T0.AddMinutes(3)));

        b.Record("spawn-a", Report(artifact: true), T0.AddMinutes(3));
        Assert.True(b.IsDue("spawn-a", T0.AddMinutes(3)));
    }
}