// -----------------------------------------------------------------------
// <copyright file="OpenQuestionAutoAnswerReconciler.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

using Forge.Api.Persistence;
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
        var timeout = this.options.CurrentValue.Timeout;
        using var scope = this.scopeFactory.CreateScope();
        var fanout = scope.ServiceProvider.GetRequiredService<ProductFanout>();
        var answered = 0;
        await fanout.ForEachProductAsync(async (control, db, slug, fct) =>
        {
            var due = await OpenQuestionAutoAnswer.FindDueAsync(db, now, timeout, fct);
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
                    foreach (var d in workItem)
                    {
                        this.logger.LogInformation(
                            "Auto-answered question {QuestionId} on {WorkItemId} (product {Slug}) with '{Choice}' ({Basis}); unanswered since {FirstAskedAt:O}. Unanswered left: {Unanswered}, resume scheduled: {Resumed}.",
                            d.ExternalId, d.WorkItemId, slug, d.Choice, d.Basis, d.FirstAskedAt, result.UnansweredCount, result.ResumeScheduled);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    this.logger.LogWarning(ex, "Auto-answer failed for {WorkItemId} (product {Slug}); retrying next tick.", workItem.Key, slug);
                }
            }
        }, ct);

        return answered;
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