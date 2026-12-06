// -----------------------------------------------------------------------
// <copyright file="ClaudeCliAuthProbeTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.Threading;
using System.Threading.Tasks;
using Forge.Api.Agents;
using Xunit;

/// <summary>
/// Settings → Agent providers → Claude shows the CLI runtime's sign-in from
/// <c>claude auth status --json</c>. These pin how its output is read and that
/// a missing CLI becomes an error message, not an exception.
/// </summary>
public sealed class ClaudeCliAuthProbeTests
{
    [Fact]
    public void Parse_ASubscriptionLogin_ReadsPlanAccountOrgAndExpiry()
    {
        const string Json = "{\"loggedIn\":true,\"authMethod\":\"claude.ai\",\"apiProvider\":\"firstParty\","
            + "\"loginExpiresAt\":\"2026-12-31T12:26:43.567Z\",\"email\":\"dev@example.com\",\"orgName\":\"Example Org\","
            + "\"subscriptionType\":\"max\",\"planTier\":\"max_20x\"}";

        var auth = ClaudeCliAuthProbe.Parse(Json);

        Assert.True(auth.Available);
        Assert.True(auth.LoggedIn);
        Assert.Equal("claude.ai", auth.AuthMethod);
        Assert.Equal("max", auth.SubscriptionType);
        Assert.Equal("dev@example.com", auth.Account);
        Assert.Equal("Example Org", auth.OrgName);
        Assert.Equal(new DateTimeOffset(2026, 12, 31, 12, 26, 43, 567, TimeSpan.Zero), auth.LoginExpiresAt);
        Assert.Null(auth.Error);
    }

    [Fact]
    public void Parse_SignedOut_IsAvailableButNotLoggedIn()
    {
        var auth = ClaudeCliAuthProbe.Parse("{\"loggedIn\":false}");

        Assert.True(auth.Available);
        Assert.False(auth.LoggedIn);
        Assert.Null(auth.Account);
        Assert.Null(auth.LoginExpiresAt);
    }

    [Fact]
    public void Parse_UnreadableOutput_BecomesAnError()
    {
        var auth = ClaudeCliAuthProbe.Parse("Not logged in. Run claude auth login.");

        Assert.False(auth.Available);
        Assert.False(auth.LoggedIn);
        Assert.StartsWith("Could not read", auth.Error);
    }

    [Fact]
    public async Task ReadAsync_AMissingCli_BecomesAnErrorNotAnException()
    {
        var auth = await ClaudeCliAuthProbe.ReadAsync(@"C:\no-such-dir\claude-missing.exe", refresh: true, CancellationToken.None);

        Assert.False(auth.Available);
        Assert.Contains("not found", auth.Error);
    }
}