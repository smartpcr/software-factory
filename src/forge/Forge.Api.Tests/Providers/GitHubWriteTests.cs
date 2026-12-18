// -----------------------------------------------------------------------
// <copyright file="GitHubWriteTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests.Providers;

using System.Net.Http;
using Forge.Api.Auth;
using Forge.Api.Providers;
using Forge.Api.Providers.GitHub;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

/// <summary>Phase 6 — GitHub write paths.</summary>
public class GitHubWriteTests
{
    private static (GitHubProvider Provider, StubHttpMessageHandler Stub) NewProvider()
    {
        var stub = new StubHttpMessageHandler();
        var factory = new SingleNamedHttpClientFactory(GitHubProvider.ClientName, stub);
        var opts = Options.Create(new GitHubOptions { Repo = "ms/forge", Pat = "server-pat" });
        // gh-CLI auth path now takes IEnumerable<IAuthService>; tests don't
        // exercise the gh CLI shell-out, so passing an empty list is fine.
        return (new GitHubProvider(factory, opts, Array.Empty<IAuthService>(), NullLogger<GitHubProvider>.Instance), stub);
    }

    [Fact]
    public async Task CreateWorkItem_Posts_Issue_With_Type_Label()
    {
        var (provider, stub) = NewProvider();
        stub.When(req => req.RequestUri!.AbsolutePath.EndsWith("/repos/ms/forge/issues") && req.Method == HttpMethod.Post,
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                Content = new StringContent(
                    "{\"number\":777,\"title\":\"crash\",\"state\":\"open\",\"labels\":[{\"name\":\"bug\"}]}",
                    System.Text.Encoding.UTF8, "application/json"),
            });

        var card = await provider.CreateWorkItemAsync(
            new NewWorkItemRequest("crash", "bug"),
            ProviderCallContext.Anonymous);

        Assert.Equal("#777", card.Id);
        Assert.Equal("bug", card.Type);
    }

    [Fact]
    public async Task ApprovePullRequest_Posts_Reviews_With_APPROVE_Event()
    {
        var (provider, stub) = NewProvider();
        var seen = "";
        stub.When(req => req.RequestUri!.AbsolutePath.Contains("/pulls/41/reviews") && req.Method == HttpMethod.Post,
            req =>
            {
                seen = req.Content!.ReadAsStringAsync().Result;
                return new HttpResponseMessage(System.Net.HttpStatusCode.Created)
                {
                    Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
                };
            });

        await provider.ApprovePullRequestAsync("PR #41", ProviderCallContext.Anonymous);
        Assert.Contains("\"event\":\"APPROVE\"", seen, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task UserPat_Overrides_Authorization_Header()
    {
        var (provider, stub) = NewProvider();
        stub.When(req => req.RequestUri!.AbsolutePath.EndsWith("/comments") && req.Method == HttpMethod.Post,
            _ => new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                Content = new StringContent("{}"),
            });

        await provider.CommentOnPullRequestAsync("PR #1", "lgtm",
            new ProviderCallContext("user2", "user-pat-xyz", null));

        var sent = stub.Requests.Last();
        var auth = sent.Headers.Authorization!;
        Assert.Equal("token", auth.Scheme);
        Assert.Equal("user-pat-xyz", auth.Parameter);
    }

    // ── A PR that is still a draft at merge (ProviderCallContext.MarkDraftReady) ──
    // A stage's agent may open its PR as a draft; GitHub then refuses the merge
    // with 405 "Pull Request is still a draft" and the stage stalled although it
    // had passed (harness:DSH-M5 PRs #792, #796 and #803, 2026-12-18).

    private const string DraftRefusal =
        "{\"message\":\"Pull Request is still a draft\","
        + "\"documentation_url\":\"https://docs.github.com/rest/pulls/pulls#merge-a-pull-request\",\"status\":\"405\"}";

    private static readonly ProviderCallContext MergeDecision = new(null, null, null, MarkDraftReady: true);

    private static HttpResponseMessage Json(System.Net.HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static bool IsMergePut(HttpRequestMessage req) =>
        req.Method == HttpMethod.Put && req.RequestUri!.AbsolutePath.EndsWith("/repos/ms/forge/pulls/41/merge");

    private static bool IsGraphQl(HttpRequestMessage req) =>
        req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/graphql";

    /// <summary>A draft PR: the merge is refused until the ready mutation has been sent.</summary>
    private static (GitHubProvider Provider, StubHttpMessageHandler Stub, List<string> Mutations) NewProviderWithADraft(
        string graphQlAnswer = "{\"data\":{\"markPullRequestReadyForReview\":{\"pullRequest\":{\"isDraft\":false}}}}")
    {
        var (provider, stub) = NewProvider();
        var mutations = new List<string>();
        stub.When(IsMergePut, _ => mutations.Count == 0 || graphQlAnswer.Contains("errors")
            ? Json(System.Net.HttpStatusCode.MethodNotAllowed, DraftRefusal)
            : Json(System.Net.HttpStatusCode.OK, "{\"merged\":true}"));
        stub.When(
            req => req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath.EndsWith("/repos/ms/forge/pulls/41"),
            _ => Json(System.Net.HttpStatusCode.OK, "{\"number\":41,\"node_id\":\"PR_node41\",\"draft\":true}"));
        stub.When(IsGraphQl, req =>
        {
            mutations.Add(req.Content!.ReadAsStringAsync().Result);
            return Json(System.Net.HttpStatusCode.OK, graphQlAnswer);
        });
        return (provider, stub, mutations);
    }

    [Fact]
    public async Task Merge_MarksADraftReady_ThenMerges_WhenTheMergeIsTheDecision()
    {
        var (provider, stub, mutations) = NewProviderWithADraft();

        var merged = await provider.MergePullRequestAsync("PR #41", MergeDecision);

        Assert.Equal("merged", merged.Col);
        var mutation = Assert.Single(mutations);
        Assert.Contains("markPullRequestReadyForReview", mutation);
        Assert.Contains("PR_node41", mutation);
        Assert.Equal(2, stub.Requests.Count(IsMergePut));
        Assert.True(IsMergePut(stub.Requests.Last()), "the merge is sent again after the PR is marked ready");
    }

    [Fact]
    public async Task Merge_LeavesADraftADraft_WhenTheCallerDidNotAsk()
    {
        var (provider, stub, mutations) = NewProviderWithADraft();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.MergePullRequestAsync("PR #41", ProviderCallContext.Anonymous));

        Assert.Contains("still a draft", ex.Message);
        Assert.Empty(mutations);
        Assert.Equal(1, stub.Requests.Count(IsMergePut));
    }

    [Fact]
    public async Task Merge_SaysWhyTheDraftCouldNotBeMarkedReady()
    {
        var (provider, stub, mutations) = NewProviderWithADraft(
            "{\"errors\":[{\"type\":\"FORBIDDEN\",\"message\":\"Resource not accessible by personal access token\"}]}");

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.MergePullRequestAsync("PR #41", MergeDecision));

        Assert.Contains("still a draft", ex.Message);
        Assert.Contains("Resource not accessible by personal access token", ex.Message);
        Assert.Equal(System.Net.HttpStatusCode.MethodNotAllowed, ex.StatusCode);
        Assert.Single(mutations);
        Assert.Equal(1, stub.Requests.Count(IsMergePut));
        // Not a conflict: the callers must not start a rebase or a conflict fix for it.
        Assert.False(PrMergeUtilities.LooksLikeConflict(ex.Message));
    }

    [Fact]
    public async Task Merge_DoesNotMarkReady_ForAnyOtherRefusal()
    {
        var (provider, stub) = NewProvider();
        var graphQlCalls = 0;
        stub.When(IsMergePut, _ => Json(
            System.Net.HttpStatusCode.MethodNotAllowed, "{\"message\":\"Pull Request is not mergeable\"}"));
        stub.When(IsGraphQl, _ =>
        {
            graphQlCalls++;
            return Json(System.Net.HttpStatusCode.OK, "{}");
        });

        var ex = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.MergePullRequestAsync("PR #41", MergeDecision));

        Assert.Contains("not mergeable", ex.Message);
        Assert.Equal(0, graphQlCalls);
        Assert.Equal(1, stub.Requests.Count(IsMergePut));
    }

    [Fact]
    public async Task Merge_OfAReadyPr_SendsOneRequest()
    {
        var (provider, stub) = NewProvider();
        stub.When(IsMergePut, _ => Json(System.Net.HttpStatusCode.OK, "{\"merged\":true}"));

        var merged = await provider.MergePullRequestAsync("PR #41", MergeDecision);

        Assert.Equal("merged", merged.Col);
        Assert.Single(stub.Requests);
    }

    [Theory]
    [InlineData("https://api.github.com/", "https://api.github.com/graphql")]
    [InlineData("https://ghe.example.com/api/v3/", "https://ghe.example.com/api/graphql")]
    [InlineData("https://ghe.example.com/api/v3", "https://ghe.example.com/api/graphql")]
    public void GraphQlEndpoint_SitsBesideTheRestBase(string restBase, string expected)
    {
        Assert.Equal(expected, GitHubProvider.GraphQlEndpoint(new Uri(restBase)).ToString());
    }
}
