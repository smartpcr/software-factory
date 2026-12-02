// -----------------------------------------------------------------------
// <copyright file="ChatAutoAnswerNoticeTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests.Chat;

using Forge.Api.Persistence;
using Forge.Api.Services;
using Forge.Api.Services.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

/// <summary>
/// When Forge answers an open question itself (nobody answered within the timeout), the
/// operator gets a chat notice naming each question and the option picked. Real
/// delivery through the plugins engine, fake providers.
/// </summary>
public sealed class ChatAutoAnswerNoticeTests
{
    private static readonly DateTimeOffset Asked = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Notice_Names_Each_Question_And_The_Option_Picked()
    {
        var longText = new string('x', 200);
        var notice = OpenQuestionAutoAnswerReconciler.BuildNotice("p", "child-0", "shared", new[]
        {
            new DueAutoAnswer("child-0", "q1", 7, "First", OpenQuestionAutoAnswer.BasisRecommended, Asked, "Choose a safe value 1"),
            new DueAutoAnswer("child-0", "q2", 9, QuestionOptions.BestJudgmentChoice, OpenQuestionAutoAnswer.BasisBestJudgment, Asked, longText),
        }, TimeSpan.FromMinutes(30));

        Assert.Equal("⏱ Forge auto-answered 2 questions", notice.Title);
        Assert.StartsWith("Nobody answered within 30 min, so Forge picked the default:", notice.Body);
        Assert.Contains("• Choose a safe value 1\n  → First (★ recommended)", notice.Body);
        Assert.Contains("• " + new string('x', 140) + "…\n", notice.Body);
        Assert.DoesNotContain(new string('x', 141), notice.Body);
        Assert.Equal("7,9", notice.AnswerKey);
        Assert.Equal("shared", notice.SpawnId);
    }

    [Fact]
    public void Notice_Goes_Only_To_Subscriptions_That_Take_Open_Question_Alerts()
    {
        static ChatSubscriptionRow Sub(string kinds) => new() { CatalogVersion = ChatEventCatalog.Version, EventKindsJson = kinds };

        Assert.True(ChatEventCatalog.Matches(Sub("[\"open-questions\"]"), ChatEventCatalog.QuestionsAutoAnswered));
        Assert.True(ChatEventCatalog.Matches(Sub("[\"questions-auto-answered\"]"), ChatEventCatalog.QuestionsAutoAnswered));
        Assert.False(ChatEventCatalog.Matches(Sub("[\"workstream-stalled\"]"), ChatEventCatalog.QuestionsAutoAnswered));
    }

    [Fact]
    public async Task Notice_Is_Sent_Without_Buttons_And_Is_Done_Once_Sent()
    {
        await using var f = new ChatRuntimeTestFactory(); await f.SetupAsync(interactive: true, questions: 0);
        var first = OpenQuestionAutoAnswerReconciler.BuildNotice("p", "child-0", "shared", new[]
        {
            new DueAutoAnswer("child-0", "q1", 7, "First", OpenQuestionAutoAnswer.BasisRecommended, Asked, "Choose a safe value 1"),
        }, TimeSpan.FromMinutes(30));

        Assert.True(await f.ReadAsync(sp => sp.GetRequiredService<IChatNotifier>().EnqueueQuestionsAutoAnsweredAsync(first, default)));
        Assert.False(await f.ReadAsync(sp => sp.GetRequiredService<IChatNotifier>().EnqueueQuestionsAutoAnsweredAsync(first, default))); // same answers: deduped
        await f.TickAsync();

        foreach (var provider in new[] { f.Alpha, f.Beta })
        {
            var sent = Assert.Single(provider.Sent).Notification;
            Assert.Equal("Forge · Questions auto-answered", sent.Title);
            Assert.Contains("Choose a safe value 1\n  → First (★ recommended)", sent.Body);
            Assert.Contains("Open Forge to review or change the answer", sent.Body);
            Assert.Empty(sent.Actions);
        }

        // Nothing to retire: the next pass closes the deliveries without editing the message.
        await f.TickAsync();
        Assert.All(await f.DeliveriesAsync(), d => Assert.Equal("resolved", d.State));
        Assert.Empty(f.Alpha.Edits);
        Assert.Equal("resolved", await f.ReadAsync(sp => sp.GetRequiredService<ControlDbContext>().ChatNotifications.AsNoTracking()
            .Where(n => n.Kind == ChatEventCatalog.QuestionsAutoAnswered).Select(n => n.Status).SingleAsync()));

        // A later notice for the same stage is sent too; it does not supersede the first.
        var second = OpenQuestionAutoAnswerReconciler.BuildNotice("p", "child-0", "shared", new[]
        {
            new DueAutoAnswer("child-0", "q2", 11, "Second", OpenQuestionAutoAnswer.BasisFirstOption, Asked, "Choose a safe value 2"),
        }, TimeSpan.FromMinutes(30));
        Assert.True(await f.ReadAsync(sp => sp.GetRequiredService<IChatNotifier>().EnqueueQuestionsAutoAnsweredAsync(second, default)));
        await f.TickAsync();
        Assert.Contains("→ Second", f.Alpha.Sent.Last().Notification.Body);
        Assert.DoesNotContain("recommended", f.Alpha.Sent.Last().Notification.Body);
        Assert.DoesNotContain("superseded", await f.ReadAsync(sp => sp.GetRequiredService<ControlDbContext>().ChatNotifications.AsNoTracking()
            .Where(n => n.Kind == ChatEventCatalog.QuestionsAutoAnswered).Select(n => n.Status).ToListAsync()));
    }
}