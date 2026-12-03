// -----------------------------------------------------------------------
// <copyright file="WorkstreamCurrentPairTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Text.Json;
using Forge.Api.Endpoints;
using Forge.Api.Persistence;
using Xunit;

/// <summary>
/// The phase-board card shows the agent pair as soon as it is assigned. It used
/// to read the pair from deliverables only, which are written when an iteration
/// ends, so a new stage's card stayed blank for its whole first iteration
/// (harness:DSH-M4 6.6, 2026-12-03). The pair now also comes from the open
/// pair-assignment row the loop writes before iteration 1.
/// </summary>
public sealed class WorkstreamCurrentPairTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 3, 21, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Before_Iteration_One_The_Open_Pair_Is_Current()
    {
        var current = StoriesEndpoints.ResolveCurrentAgentPair(new[] { Open("HD3", "BH", T0, 1) }, latestDeliverable: null);

        Assert.NotNull(current);
        Assert.Equal("HD3", current!.GeneratorAgentId);
        Assert.Equal("BH", current.EvaluatorAgentId);
        Assert.Equal(Pairs("HD3/BH"), Json(StoriesEndpoints.BuildAgentPairsForWorkstream(Array.Empty<DeliverableRow>(), current)));
    }

    [Fact]
    public void With_No_Open_Pair_There_Is_No_Current_Pair()
    {
        Assert.Null(StoriesEndpoints.ResolveCurrentAgentPair(null, Deliverable("HD3", "BH", T0)));
        Assert.Null(StoriesEndpoints.ResolveCurrentAgentPair(Array.Empty<StoriesEndpoints.OpenAgentPair>(), null));
    }

    [Fact]
    public void The_Running_Pair_Is_Not_Listed_Twice()
    {
        var deliverables = new[] { Deliverable("HD3", "BH", T0.AddMinutes(20)) };
        var current = StoriesEndpoints.ResolveCurrentAgentPair(new[] { Open("HD3", "BH", T0, 1) }, deliverables[0]);

        Assert.NotNull(current);
        Assert.Equal(Pairs("HD3/BH"), Json(StoriesEndpoints.BuildAgentPairsForWorkstream(deliverables, current)));
    }

    [Fact]
    public void A_Reassigned_Pair_Shows_Before_Its_First_Iteration()
    {
        var deliverables = new[] { Deliverable("E9", "BH", T0.AddMinutes(20)) };
        var current = StoriesEndpoints.ResolveCurrentAgentPair(
            new[] { Open("E9", "BH", T0, 1), Open("ML", "BH", T0.AddMinutes(30), 2) },
            deliverables[0]);

        Assert.Equal("ML", current!.GeneratorAgentId);
        Assert.Equal(Pairs("E9/BH", "ML/BH"), Json(StoriesEndpoints.BuildAgentPairsForWorkstream(deliverables, current)));
    }

    [Fact]
    public void A_Leftover_Open_Row_Older_Than_The_Latest_Iteration_Is_Ignored()
    {
        // A resume left ML/BH's row open; E9/BH recorded an iteration after it.
        var latest = Deliverable("E9", "BH", T0.AddMinutes(40));
        var current = StoriesEndpoints.ResolveCurrentAgentPair(new[] { Open("ML", "BH", T0.AddMinutes(10), 1) }, latest);

        Assert.Null(current);
    }

    private static StoriesEndpoints.OpenAgentPair Open(string gen, string eval, DateTimeOffset startedAt, long id)
        => new(gen, eval, startedAt, id);

    private static DeliverableRow Deliverable(string gen, string eval, DateTimeOffset createdAt)
        => new() { GeneratorAgentId = gen, EvaluatorAgentId = eval, CreatedAt = createdAt };

    private static string Pairs(params string[] pairs)
        => JsonSerializer.Serialize(pairs.Select(p => p.Split('/')).Select(p => new { gen = p[0], eval = p[1] }));

    private static string Json(List<object> pairs) => JsonSerializer.Serialize(pairs);
}