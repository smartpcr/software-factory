// -----------------------------------------------------------------------
// <copyright file="OpenQuestionAutoAnswerReconciler.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using Forge.Api.Persistence;
using Forge.Api.Services.Chat;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

/// <summary>
/// Answers open questions the operator has not answered within
/// <see cref="OpenQuestionAutoAnswerOptions.Timeout"/> (30 minutes by default),
/// so a running workstream does not wait indefinitely on a chat notification
/// nobody saw.
///
/// <para>Each tick looks, per product, for unanswered questions on running work
/// (<see cref="OpenQuestionAutoAnswer.FindDueAsync"/>), picks each one's default
/// option (<see cref="OpenQuestionAutoAnswer.PickDefault"/>: the agent's
/// recommendation where there is one) and records it through
/// <see cref="IOpenQuestionService.AutoAnswerAsync"/>: the same store, chat-button
/// retirement and resume path as an operator answer, with
/// <c>AnsweredBy</c> = <see cref="OpenQuestionAutoAnswer.Actor"/> so the UI and
/// the agent's next prompt show the answer was automatic. The operator can still
/// change it afterwards from the Questions panel.</para>
///
/// <para>Questions on the implementation plan of a story being implemented wait
/// longer (<see cref="OpenQuestionAutoAnswerOptions.PlanTimeout"/>, 2 hours by
/// default) and take only the plan agent's recommended option
/// (<see cref="OpenQuestionAutoAnswer.FindDuePlanAsync"/>). The revised plan does not
/// merge while one is unanswered, so without this the stages waiting for the plan
/// stay paused until the operator is back. Other plan-doc questions are left to the
/// operator.</para>
///
/// <para>Each work item with new automatic answers gets one chat notice
/// (<see cref="IChatNotifier.EnqueueQuestionsAutoAnsweredAsync"/>) naming the
/// questions and the options picked, so the operator who missed the question
/// sees what was decided for them.</para>
/// </summary>
public sealed class OpenQuestionAutoAnswerReconciler : BackgroundService
{
    private readonly IServiceScopeFactory scopeFactory;
    private readonly IOptionsMonitor<OpenQuestionAutoAnswerOptions> options;
    private readonly ILogger<OpenQuestionAutoAnswerReconciler> logger;

    public OpenQuestionAutoAnswerReconciler(
        IServiceScopeFactory scopeFactory,
        IOptionsMonitor<OpenQuestionAutoAnswerOptions> options,
        ILogger<OpenQuestionAutoAnswerReconciler> logger)
    {
        this.scopeFactory = scopeFactory;
        this.options = options;
        this.logger = logger;
    }

    /// <summary>
    /// One sweep over every product. Public so tests drive it directly.
    /// </summary>
    /// <param name="now">The time to measure each question's wait against.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The number of questions answered.</returns>
    public async Task<int> RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        var settings = this.options.CurrentValue;
        using var scope = this.scopeFactory.CreateScope();
        var fanout = scope.ServiceProvider.GetRequiredService<ProductFanout>();
        var answered = 0;
        await fanout.ForEachProductAsync(async (control, db, slug, fct) =>
        {
            var due = (await OpenQuestionAutoAnswer.FindDueAsync(db, now, settings.Timeout, fct)).ToList();
            if (settings.PlanTimeout > TimeSpan.Zero)
            {
                due.AddRange(await OpenQuestionAutoAnswer.FindDuePlanAsync(db, now, settings.PlanTimeout, fct));
            }

            if (due.Count == 0) return;

            // Resolve the service in a child scope so its ProductDbContext binds to
            // this product (the slug ProductFanout pushed is active here).
            using var productScope = this.scopeFactory.CreateScope();
            var questions = productScope.ServiceProvider.GetRequiredService<IOpenQuestionService>();
            foreach (var workItem in due.GroupBy(d => d.WorkItemId, StringComparer.Ordinal))
            {
                try
                {
                    var result = await questions.AutoAnswerAsync(
                        workItem.Key,
                        workItem.Select(d => new OpenQuestionAnswer(d.ExternalId, d.Choice, d.Revision)).ToList(),
                        fct);
                    Interlocked.Add(ref answered, result.AcceptedCount);
                    if (result.AcceptedCount == 0) continue;

                    // Only the questions this call answered (an operator may have answered some first).
                    var revisions = workItem.Select(d => d.Revision).ToList();
                    var productDb = productScope.ServiceProvider.GetRequiredService<ProductDbContext>();
                    var answeredNow = await productDb.DeliverableQuestions.AsNoTracking()
                        .Where(q => revisions.Contains(q.Id) && q.AnsweredBy == OpenQuestionAutoAnswer.Actor)
                        .Select(q => q.Id)
                        .ToListAsync(fct);
                    var picked = workItem.Where(d => answeredNow.Contains(d.Revision)).ToList();
                    foreach (var d in picked)
                    {
                        this.logger.LogInformation(
                            "Auto-answered question {QuestionId} on {WorkItemId} (product {Slug}) with '{Choice}' ({Basis}); unanswered since {FirstAskedAt:O}. Unanswered left: {Unanswered}, resume scheduled: {Resumed}.",
                            d.ExternalId, d.WorkItemId, slug, d.Choice, d.Basis, d.FirstAskedAt, result.UnansweredCount, result.ResumeScheduled);
                    }

                    var timeout = OpenQuestionAutoAnswer.IsPlanDoc(workItem.Key) ? settings.PlanTimeout : settings.Timeout;
                    await this.NotifyAsync(productScope.ServiceProvider, productDb, slug, workItem.Key, picked, timeout, fct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this.logger.LogWarning(ex, "Auto-answer failed for {WorkItemId} (product {Slug}); retrying next tick.", workItem.Key, slug);
                }
            }
        }, ct);

        return answered;
    }

    /// <summary>
    /// The chat notice for one work item's automatic answers: each question, the option
    /// picked and whether it was the agent's recommendation. The chat pipeline redacts it
    /// and shows the question text only where the content policy allows; otherwise the
    /// notice says that questions were auto-answered.
    /// </summary>
    internal static QuestionsAutoAnsweredAlert BuildNotice(
        string productId, string workItemId, string? spawnId, IReadOnlyList<DueAutoAnswer> picked, TimeSpan timeout)
    {
        var wait = timeout.TotalMinutes < 120 ? $"{timeout.TotalMinutes:0} min" : $"{timeout.TotalHours:0.#} h";
        var title = picked.Count == 1 ? "⏱ Forge auto-answered 1 question" : $"⏱ Forge auto-answered {picked.Count} questions";
        var lines = new List<string> { $"Nobody answered within {wait}, so Forge picked the default:" };
        foreach (var d in picked)
        {
            var text = string.IsNullOrWhiteSpace(d.Text) ? d.ExternalId : d.Text.Trim();
            if (text.Length > 140) text = text[..140] + "…";
            var basis = d.Basis == OpenQuestionAutoAnswer.BasisRecommended ? " (★ recommended)" : string.Empty;
            lines.Add(string.Empty);
            lines.Add($"• {text}");
            lines.Add($"  → {d.Choice}{basis}");
        }

        var answerKey = string.Join(",", picked.Select(d => d.Revision).OrderBy(r => r));
        return new QuestionsAutoAnsweredAlert(productId, workItemId, spawnId, answerKey, title, string.Join("\n", lines));
    }

    private async Task NotifyAsync(
        IServiceProvider services, ProductDbContext db, string slug, string workItemId, IReadOnlyList<DueAutoAnswer> picked, TimeSpan timeout, CancellationToken ct)
    {
        if (picked.Count == 0) return;
        try
        {
            var notifier = services.GetService<IChatNotifier>();
            if (notifier is null) return;
            // A plan doc's id is plan-doc:{spawnId}:{file}; a stage's spawn is on its workstream.
            var spawnId = OpenQuestionAutoAnswer.IsPlanDoc(workItemId)
                ? workItemId.Split(':', 3).ElementAtOrDefault(1)
                : await db.Workstreams.AsNoTracking().Where(w => w.Id == workItemId).Select(w => w.StorySpawnId).FirstOrDefaultAsync(ct);
            var sent = await notifier.EnqueueQuestionsAutoAnsweredAsync(BuildNotice(slug, workItemId, spawnId, picked, timeout), ct);
            this.logger.LogInformation("Auto-answer chat notice for {WorkItemId} (product {Slug}): {Outcome}.", workItemId, slug, sent ? "enqueued" : "not enqueued");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The answers are recorded; a chat hiccup must not undo or retry them.
            this.logger.LogWarning(ex, "Auto-answer chat notice failed for {WorkItemId} (product {Slug}).", workItemId, slug);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Let boot (migrations, seeding) finish before the first sweep.
        try { await Task.Delay(this.options.CurrentValue.TickInterval, stoppingToken); }
        catch (TaskCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (this.options.CurrentValue.Enabled)
                {
                    await this.RunOnceAsync(DateTimeOffset.UtcNow, stoppingToken);
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                this.logger.LogWarning(ex, "OpenQuestionAutoAnswerReconciler tick errored; continuing.");
            }

            try { await Task.Delay(this.options.CurrentValue.TickInterval, stoppingToken); }
            catch (TaskCanceledException) { return; }
        }
    }
}