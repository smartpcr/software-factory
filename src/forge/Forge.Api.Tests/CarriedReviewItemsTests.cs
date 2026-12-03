// -----------------------------------------------------------------------
// <copyright file="CarriedReviewItemsTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using Forge.Api.Services;
using Xunit;

/// <summary>
/// Items the evaluator lists review after review are called out to the
/// generator. On harness:DSH-M4 stage 6.5 (2026-12-03) the generator marked
/// the same three required items DEFERRED for six reviews; the evaluator
/// reworded them each time, so the convergence detector never matched them,
/// and the score stayed at 89. The texts below are that evaluator's items for
/// iterations 11 to 14.
/// </summary>
public sealed class CarriedReviewItemsTests
{
    private const string Authz11 = "Authorization still lacks production assembly. interaction-credentials.md DH-D-HUMAN-8 requires \"`authz.Service` with attempts as registry items\"; production searches still find no authz.New construction outside tests. Wire internal/human/authz/authz.go into the runtime interaction registry with peer-addressed, reattachable prompts/notices while retaining the disabled vendor sign-in gate.";
    private const string SignOut11 = "Sign-out still does not cancel agents by their latest logged credential. DH-T-LLM-14 explicitly requires \"sign-out cancels agents whose latest header names the account credential, also with the provider component disabled, and keeps their inboxes\". deepseek.go:revocable now cancels an active account HTTP attempt, but agent/driver has no credential-revocation subscriber and no cancellation based on persisted headers.";
    private const string Sizing11 = "Per-request image sizing remains unimplemented. llm.md DH-D-LLM-5 requires \"One image policy sizes each request image\". builtin/routes.go:storedImages only reads stored bytes, and anthropic/encode.go:encoder.plan only base64-encodes and removes images; neither applies the selected model's sizing limits. Complete model-specific request-image sizing and test an already stored image requiring resizing, preserving the existing count/byte-quanta behavior.";
    private const string Files11 = "Files-backed image parity remains missing. DH-D-LLM-5 requires \"prefers Files references with an upload index scoped by endpoint and credential fingerprint\". deepseek.go:encodeOptions and anthropic.imageSource remain inline-only. Implement the scoped upload index, whole-request inline fallback, time-based upload cooldown and stale-file replacement behavior required by DH-T-LLM-13.";

    private const string Authz12 = "Authorization still lacks production assembly. interaction-credentials.md DH-D-HUMAN-8 requires \"`authz.Service` with attempts as registry items\"; production searches still find authz.New construction only in tests. Wire internal/human/authz/authz.go into the runtime interaction registry with peer-addressed, reattachable prompts/notices while retaining disabled M4 vendor sign-in.";
    private const string Sizing12 = "Model-specific request-image sizing remains absent. llm.md DH-D-LLM-5 requires \"One image policy sizes each request image\". builtin/routes.go:storedImages reads stored bytes, while anthropic/encode.go:encoder.plan only base64-encodes and removes images; neither applies the selected model's sizing limits. Implement this request policy and test a stored image requiring model-specific resizing, preserving the existing encoded-byte/count quanta.";
    private const string Files12 = Files11;

    private const string Authz13 = "Assemble human.authorization into the production component/interaction registry. docs/harness/areas/interaction-credentials.md:475 still requires “authz.Service with attempts as registry items”; current-main and workspace agree. internal/human/authz/authz.go declares Key and New, but construction occurs only in tests, and no production registry adapter exposes peer-scoped attempts/prompts or settlement. Wire the service without enabling M4-disabled vendor sign-in and exercise the mounted lifecycle.";
    private const string Sizing13 = "Implement request-image sizing before encoding. The current-main requirement in docs/harness/areas/llm.md:459 remains “One image policy sizes each request image”. internal/boot/builtin/routes.go:332 merely reads attachment bytes, and internal/llm/wire/anthropic/encode.go:280 base64-encodes those bytes unchanged before trimming image count/bytes. Add the required request sizing policy and a real-image regression demonstrating its output dimensions and encoded budget.";
    private const string Files13 = "Complete Files-backed image parity. docs/harness/areas/llm.md:459 still requires “prefers Files references with an upload index scoped by endpoint and credential fingerprint”; DH-T-LLM-13 at :545 additionally requires whole-request inline fallback, timed cooldown and one stale-file replacement. internal/llm/wire/anthropic/encode.go:317 emits only inline base64, and the provider has no upload/index/fallback lifecycle. Implement these behaviors with focused fake-vendor tests; inline image/backoff frames do not establish this acceptance criterion.";

    private const string Authz14 = "Complete production authorization assembly. docs/harness/areas/interaction-credentials.md:475 requires “authz.Service with attempts as registry items”; this constraint remains identical on main and in the workspace. internal/human/authz/authz.go:144 supplies a substantive standalone service, but production code still does not construct/provide it or adapt attempts and prompts to the interaction registry. Searches find construction only in tests. Mount the service and test its peer-scoped interaction lifecycle while keeping vendor sign-in disabled under M4-DIS-1.";
    private const string Sizing14 = "Implement request-image sizing before encoding. The current-main requirement in docs/harness/areas/llm.md:459 remains “One image policy sizes each request image”. internal/boot/builtin/routes.go:332 only reads attachment bytes; internal/llm/wire/anthropic/encode.go:280 base64-encodes them unchanged before trimming count and encoded bytes. Add the required sizing policy and a real-image regression verifying resulting dimensions and encoded-budget compliance.";
    private const string Files14 = "Complete Files-backed image parity. docs/harness/areas/llm.md:459 still requires “prefers Files references with an upload index scoped by endpoint and credential fingerprint”; DH-T-LLM-13 at :545 additionally requires whole-request inline fallback, timed cooldown and one stale-file replacement. Current provider code has no upload/index lifecycle, and internal/llm/wire/anthropic/encode.go:317 emits only inline base64. Implement and exercise these behaviors against a fake vendor; existing inline-image/backoff frames do not cover them.";

    private const string NewItem = "Run gofmt on human/secret/write.go and the new component files so the formatting check passes on this branch before the evidence commit is made.";

    [Fact]
    public void RewordedItems_ListedInEveryReview_AreCarried()
    {
        var chain = Chain(
            (11, Review(Authz11, SignOut11, Sizing11, Files11)),
            (12, Review(Authz12, Sizing12, Files12)),
            (13, Review(Authz13, Sizing13, Files13)),
            (14, Review(Authz14, Sizing14, Files14)));

        var carried = DeliverableLoop.FindCarriedItems(chain);

        Assert.Equal(3, carried.Count);
        Assert.Equal(Authz14, carried[0].Text);
        Assert.Equal(Sizing14, carried[1].Text);
        Assert.Equal(Files14, carried[2].Text);
        Assert.All(carried, c => Assert.Equal(4, c.Reviews));
    }

    [Fact]
    public void ItemsNotInTheLatestReview_OrNewInIt_AreNotCarried()
    {
        var chain = Chain(
            (11, Review(Authz11, SignOut11)),
            (12, Review(Authz12, SignOut11)),
            (13, Review(Authz13, NewItem)));

        var carried = DeliverableLoop.FindCarriedItems(chain);

        var only = Assert.Single(carried);
        Assert.Equal(Authz13, only.Text);
        Assert.Equal(3, only.Reviews);
    }

    [Fact]
    public void TwoReviews_AreNotEnough()
    {
        var chain = Chain(
            (13, Review(Authz13, Sizing13)),
            (14, Review(Authz14, Sizing14)));

        Assert.Empty(DeliverableLoop.FindCarriedItems(chain));
    }

    [Fact]
    public void AReviewWithoutTheItem_EndsItsRun()
    {
        // Sizing and Files items share the image vocabulary; they must not
        // stand in for each other.
        var chain = Chain(
            (12, Review(Sizing12)),
            (13, Review(Files13)),
            (14, Review(Sizing14, Authz14)));

        Assert.Empty(DeliverableLoop.FindCarriedItems(chain));
    }

    [Fact]
    public void AFailedIteration_WithNoReview_DoesNotEndTheRun()
    {
        var chain = Chain(
            (12, Review(Authz12)),
            (13, "GENERATOR FAILED (timeout) after 45m; no deliverable to review."),
            (14, Review(Authz13)),
            (15, Review(Authz14)));

        var only = Assert.Single(DeliverableLoop.FindCarriedItems(chain));
        Assert.Equal(3, only.Reviews);
    }

    [Fact]
    public void NotesWithoutAStillNeedsList_GiveNoItems()
    {
        var improvementsOnly = "## Improvements this iteration\n- " + Authz12 + "\n\n## Why this score\nGood progress.";
        var chain = Chain(
            (12, improvementsOnly),
            (13, improvementsOnly),
            (14, improvementsOnly));

        Assert.Empty(DeliverableLoop.FindCarriedItems(chain));
    }

    [Fact]
    public void PriorChain_WithCarriedItems_PutsThemFirstAndLimitsDeferral()
    {
        var chain = Chain(
            (12, Review(Authz12, Sizing12, Files12)),
            (13, Review(Authz13, Sizing13, Files13)),
            (14, Review(Authz14, Sizing14, Files14)));

        var prompt = DeliverableLoop.FormatPriorChain(chain);

        Assert.Contains("## Open for several reviews: finish these first", prompt);
        Assert.Contains("the score has stayed at 89 for the last 3 reviews", prompt);
        Assert.Contains("1. (listed in the last 3 reviews) Complete production authorization assembly.", prompt);
        Assert.Contains("is not a reason to defer them", prompt);
        Assert.Contains("(not for the items listed in several reviews above, unless an operator answer or pin moves them out of this stage)", prompt);
        Assert.True(
            prompt.IndexOf("## Open for several reviews", StringComparison.Ordinal)
                < prompt.IndexOf("REQUIRED — Prior-feedback resolution checklist", StringComparison.Ordinal),
            "the carried items come before the resolution checklist");
    }

    [Fact]
    public void PriorChain_WithoutCarriedItems_IsUnchanged()
    {
        var chain = Chain(
            (12, Review(SignOut11)),
            (13, Review(Sizing13)),
            (14, Review(Authz14)));

        var prompt = DeliverableLoop.FormatPriorChain(chain);

        Assert.DoesNotContain("Open for several reviews", prompt);
        Assert.Contains("- `2. DEFERRED — <reason + which iter/workstream will handle it>`\n", prompt.Replace("\r\n", "\n"));
    }

    [Fact]
    public void CarriedBlock_OmitsTheFlatScoreLine_WhenTheScoreMoved()
    {
        var chain = new List<(int Iter, int Score, string Verdict, string Notes)>
        {
            (12, 85, "iterate", Review(Authz12)),
            (13, 88, "iterate", Review(Authz13)),
            (14, 89, "iterate", Review(Authz14)),
        };

        var block = DeliverableLoop.FormatCarriedItemsBlock(DeliverableLoop.FindCarriedItems(chain), chain);

        Assert.Contains("listed these items in several reviews in a row. The stage cannot pass", block);
        Assert.DoesNotContain("score has stayed", block);
    }

    private static string Review(params string[] items)
    {
        var lines = items.Select((t, i) => $"- [ ] {i + 1}. {t}");
        return "## Improvements this iteration\n- Tests pass on Windows and Linux.\n\n## Still needs improvement\n"
            + string.Join("\n", lines)
            + "\n\n## Deferred (outside this stage):\n- Catalog gates fail on unchanged main.\n\n## Why this score\nNot ready to pass.";
    }

    private static List<(int Iter, int Score, string Verdict, string Notes)> Chain(params (int Iter, string Notes)[] reviews)
        => reviews.Select(r => (r.Iter, 89, "iterate", r.Notes)).ToList();
}