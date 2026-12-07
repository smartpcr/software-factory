// -----------------------------------------------------------------------
// <copyright file="WorktreeChangeFeedProductTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Persistence;
using Forge.Api.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// The worktree feed's 1 Hz loop runs with no product of its own, so each
/// subscription records the product its ticks belong to. Without it every
/// tick fell back to the control DB: after harness moved into harness.db on
/// 2026-12-06, a harness worktree tick still landed in forge.db.
/// </summary>
public sealed class WorktreeChangeFeedProductTests
{
    [Fact]
    public void Records_the_product_pushed_on_the_subscribing_flow()
    {
        var feed = new WorktreeChangeFeed(null!, NullLogger<WorktreeChangeFeed>.Instance);
        using (ProductDbContextFactory.PushAsyncLocalSlug("harness"))
        {
            feed.Subscribe("wi-1", "ws-1", @"C:\repo\wt\a", "main");
        }

        Assert.Equal("harness", feed.ProductSlugOf("wi-1"));
    }

    [Fact]
    public void Prefers_an_explicit_product_and_keeps_none_when_none_is_known()
    {
        var feed = new WorktreeChangeFeed(null!, NullLogger<WorktreeChangeFeed>.Instance);
        using (ProductDbContextFactory.PushAsyncLocalSlug("release"))
        {
            feed.Subscribe("wi-1", "ws-1", @"C:\repo\wt\a", "main", "harness");
        }

        feed.Subscribe("wi-2", "ws-2", @"C:\repo\wt\b", "main");

        Assert.Equal("harness", feed.ProductSlugOf("wi-1"));
        Assert.Null(feed.ProductSlugOf("wi-2"));
    }
}