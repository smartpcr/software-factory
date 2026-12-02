// -----------------------------------------------------------------------
// <copyright file="ChatEventService.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Chat;

using System.Text.Json;
using Forge.Api.Persistence;
using Forge.Api.Plugins;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

/// <summary>Atomic logical event and immutable fan-out; producers never perform transport I/O.</summary>
public sealed class ChatEventService(ControlDbContext control, IProductDbContextFactory products, ChatScopeResolver resolver,
    ChatContentPolicy policy, ChatRuntimeState runtime, ChatDbBudget budget, TimeProvider clock, IOptions<ChatPluginOptions> options,
    WorkstreamPluginRegistry plugins, ChatSecretResolver secrets)
{
    public async Task<bool> EnqueueAsync(ChatEventInput input, CancellationToken ct = default)
    {
        using var limits = ChatDbBudget.Limit(control);
        await runtime.EnqueueGate.WaitAsync(ct);
        try
        {
            var dedupe = "event:" + ChatEventCatalog.Hash(JsonSerializer.Serialize(new { input.Kind, input.ProductId, input.SpawnId, input.DedupeKey }));
            if (await control.ChatNotifications.AnyAsync(n => n.Platform == "plugins" && n.DedupeKey == dedupe, ct)) return false;
            var owned = await resolver.ResolveAsync(input, ct);
            var spawnScope = owned.Spawn is not null;
            var scope = spawnScope ? ChatConfigurationScope.Spawn(owned.Product!.Id, owned.Spawn!.Id) : ChatConfigurationScope.Host(options.Value.HostId);
            var now = clock.GetUtcNow();
            var credentials = new List<string>();
            var includeQuestionText = policy.AllowsQuestions(scope.ProductId);
            if (includeQuestionText)
            {
                try
                {
                    foreach (var connection in await control.ChatConnections.AsNoTracking().Where(c => c.DeletedAt == null).ToListAsync(ct))
                        credentials.AddRange(await secrets.ValuesAsync(connection, ct));
                }
                catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
                { includeQuestionText = false; } // Persist generated metadata when the redaction inputs cannot be verified.
            }
            var notification = new ChatNotificationRow
            {
                Id = Guid.NewGuid().ToString("N"), Platform = "plugins", ScopeKind = scope.Kind, ProductId = scope.ProductId ?? "",
                SpawnId = scope.SpawnId, HostId = scope.HostId, RepoId = owned.Spawn?.RepoId,
                WorkItemId = owned.WorkItemId, WorkstreamId = owned.WorkstreamId, ArtifactKey = owned.ArtifactKey,
                Kind = input.Kind, CatalogVersion = 1, PayloadVersion = 1, DomainRevision = input.Revision,
                DedupeKey = dedupe, CreatedAt = now, ExpiresAt = now.AddDays(7), Status = "pending", RouteState = "unrouted",
                Title = "Forge notification", Body = "Open Forge to review the current status.",
            };
            var questions = new List<ChatQuestionPayload>();
            if (spawnScope && input.Kind == "open-questions" && owned.WorkItemId is not null)
            {
                var rows = await products.CreateFor(owned.Product!.Slug).DeliverableQuestions.AsNoTracking().Where(q => q.WorkItemId == owned.WorkItemId).ToListAsync(ct);
                questions.AddRange(rows.GroupBy(q => q.ExternalId, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(q => q.Iter).ThenByDescending(q => q.Id).First()).Where(q => string.IsNullOrEmpty(q.Answer))
                    .Select(q =>
                    {
                        var choices = includeQuestionText ? ChatContentPolicy.Choices(q.ChoicesJson, credentials) : null;
                        // Same recommendation the Questions tab highlights, so chat marks the same option.
                        return new ChatQuestionPayload(q.ExternalId, q.Id, includeQuestionText ? ChatContentPolicy.Redact(q.Text[..Math.Min(q.Text.Length, 2000)], credentials) : null,
                            choices, ChatQuestionPayload.RecommendedIndex(choices, DeliverableLoop.TryGetRecommendation(q.ExplanationJson)));
                    }));
            }
            // Detail (e.g. the halt reason) is free text: it is redacted here and shown only where the content policy allows.
            var detail = includeQuestionText && !string.IsNullOrWhiteSpace(input.Detail)
                ? ChatContentPolicy.Redact(input.Detail.Length > 600 ? input.Detail[..600] + "…" : input.Detail, credentials) : notification.Body;
            notification.PayloadJson = JsonSerializer.Serialize(new ChatEventPayload(1, notification.Title, detail, questions, [], owned.Spawn?.StoryId, owned.TargetLabel));
            var subscriptions = await control.ChatSubscriptions.Where(s => s.ScopeKey == scope.Key && s.RetiredAt == null).ToListAsync(ct);
            var parent = spawnScope ? await control.SpawnPlugins.SingleOrDefaultAsync(p => p.ProductId == scope.ProductId && p.SpawnId == scope.SpawnId && p.PluginId == "chat", ct) : null;
            notification.RouteReason = !ChatEventCatalog.Known(input.Kind) ? "unsupported-kind"
                : owned.Degraded ? "ownership-unverified"
                : !options.Value.PluginsEnabled || !plugins.IsAvailable || spawnScope && (parent is null || !parent.Enabled || parent.RetiredAt is not null
                    || parent.RunIdentity != ChatConfigurationService.RunIdentity(owned.Spawn!) || parent.SettingsVersion != 1) ? "disabled"
                : subscriptions.Count == 0 ? owned.Reason ?? "no-destination" : "filtered";
            await using var tx = await control.Database.BeginTransactionAsync(ct);
            control.ChatNotifications.Add(notification);
            if (input.LegacyDedupeKey is not null && await control.ChatMigrationState.AnyAsync(ct))
                control.ChatMigrationItems.Add(new() { Key = "producer-dedupe:" + notification.Id, Kind = "producer-dedupe", SourceId = notification.Id, TargetId = input.LegacyDedupeKey });
            if (notification.RouteReason is "filtered" or "no-destination" or "unresolved-scope")
            {
                foreach (var sub in subscriptions.Where(s => !s.Paused && ChatEventCatalog.Matches(s, input.Kind)))
                {
                    if (spawnScope && sub.ActivationGeneration != parent!.ActivationGeneration) continue;
                    var destination = await control.ChatDestinations.SingleOrDefaultAsync(d => d.Id == sub.DestinationId && d.DeletedAt == null, ct);
                    if (destination is null) continue;
                    var connection = await control.ChatConnections.SingleOrDefaultAsync(c => c.Id == destination.ConnectionId && c.DeletedAt == null && c.Enabled, ct);
                    if (connection is null || spawnScope && !await control.ChatConnectionProducts.AnyAsync(g => g.ConnectionId == connection.Id && g.ProductId == scope.ProductId, ct)) continue;
                    // Per-workstream subscriptions give each workstream its own topic/thread, created
                    // lazily here on its first message; story-level events keep the story conversation.
                    var childKey = ChildKey(sub, owned);
                    var binding = await control.ChatConversationBindings.SingleOrDefaultAsync(b => b.SubscriptionId == sub.Id && b.SubscriptionRevision == sub.Revision
                        && b.ChildKey == childKey && b.RetiredAt == null, ct);
                    if (binding is null)
                    {
                        binding = new() { Id = Guid.NewGuid().ToString("N"), SubscriptionId = sub.Id, SubscriptionRevision = sub.Revision,
                            ActivationGeneration = sub.ActivationGeneration, ConnectionId = connection.Id, ExternalTenantId = destination.ExternalTenantId, ChannelId = destination.ChannelId,
                            ChildKey = childKey, Title = ConversationTitle(owned, childKey) };
                        control.ChatConversationBindings.Add(binding);
                    }
                    var target = new ChatDeliveryTarget(1, scope.Kind, scope.ProductId, scope.SpawnId, scope.HostId, parent?.RunIdentity,
                        sub.ActivationGeneration, sub.Id, sub.Revision, destination.Id, destination.Revision, connection.Id, connection.Revision,
                        connection.ProviderId, destination.ExternalTenantId, destination.ChannelId, sub.ConversationPolicy, sub.Interactive);
                    var delivery = new ChatDeliveryRow { NotificationId = notification.Id, SubscriptionId = sub.Id, BindingId = binding.Id,
                        ConnectionId = connection.Id, ChannelId = destination.ChannelId, TargetJson = JsonSerializer.Serialize(target),
                        CreatedAt = now.ToUnixTimeMilliseconds(), NextAttemptAt = now.ToUnixTimeMilliseconds(), DomainRevision = input.Revision,
                        Actionable = sub.Interactive && ChatEventCatalog.SpawnAlerts.Contains(input.Kind) };
                    control.ChatDeliveries.Add(delivery);
                    if (questions.Count == 0)
                    {
                        var expectedRevision = spawnScope ? await ChatDomainRevision.ReadAsync(products.CreateFor(owned.Product!.Slug),
                            new(SpawnId: owned.Spawn!.Id, WorkstreamId: owned.WorkstreamId, ArtifactKey: owned.ArtifactKey), ct) : 0;
                        control.ChatDeliveryMessages.Add(new() { DeliveryId = delivery.Id, ExpectedRevision = expectedRevision });
                    }
                    else foreach (var question in questions) control.ChatDeliveryMessages.Add(new() { DeliveryId = delivery.Id,
                        PartKey = "question:" + ChatEventCatalog.Hash(question.Id), QuestionId = question.Id, ExpectedRevision = question.Revision });
                    notification.RouteState = "routed"; notification.RouteReason = null;
                }
            }
            // Supersession is per exact domain target; old retries never restore stale controls.
            // A notice has no controls, so an earlier one still says something true: keep it.
            if (spawnScope && (owned.WorkItemId is not null || owned.WorkstreamId is not null) && !ChatEventCatalog.Informational(input.Kind))
            {
                var older = await control.ChatNotifications.Where(n => n.Platform == "plugins" && n.ProductId == notification.ProductId
                    && n.SpawnId == notification.SpawnId && n.Kind == input.Kind && n.WorkItemId == notification.WorkItemId
                    && n.WorkstreamId == notification.WorkstreamId && n.DomainRevision <= input.Revision && n.Status == "pending").ToListAsync(ct);
                foreach (var old in older) { old.Status = "superseded"; old.RespondedAt = now; }
            }
            await budget.SaveAsync(control, ct); await tx.CommitAsync(ct);
            runtime.Signal();
            return true;
        }
        finally { runtime.EnqueueGate.Release(); }
    }

    /// <summary>
    /// The halted story is running again: resolve its open halted alerts and retire their buttons
    /// (the sent messages are edited to "closed"). Returns the number of alerts resolved.
    /// </summary>
    public async Task<int> ResolveSpawnHaltedAsync(string productId, string spawnId, CancellationToken ct = default)
    {
        var open = await control.ChatNotifications.Where(n => n.Platform == "plugins" && n.Kind == ChatEventCatalog.SpawnHalted
            && n.ProductId == productId && n.SpawnId == spawnId && n.Status == "pending").ToListAsync(ct);
        if (open.Count == 0) return 0;
        var now = clock.GetUtcNow();
        foreach (var notification in open) { notification.Status = "resolved"; notification.RespondedAt = now; }
        var ids = open.Select(n => n.Id).ToList();
        foreach (var message in await control.ChatDeliveryMessages.Where(m => control.ChatDeliveries.Any(d => d.Id == m.DeliveryId && ids.Contains(d.NotificationId))).ToListAsync(ct))
        {
            if (!message.ControlsRetired) { message.ControlsRetired = true; message.DesiredRevision++; }
            if (message.State == "sent") message.EditState = "pending";
            else if (message.State == "pending") message.State = "cancelled";
            foreach (var token in await control.ChatActionTokens.Where(t => t.DeliveryMessageId == message.Id && t.State == "active").ToListAsync(ct)) token.State = "retired";
        }
        await control.SaveChangesAsync(ct);
        runtime.Signal();
        return open.Count;
    }

    /// <summary>
    /// The workstream a notification's conversation belongs to: its verified child workstream
    /// when the subscription is per-workstream and threaded, else empty (the story conversation).
    /// Planning artifacts and story status have no child workstream and stay on the story.
    /// </summary>
    internal static string ChildKey(ChatSubscriptionRow subscription, ChatOwnedScope owned)
        => subscription.ConversationScope == ChatConversationScopes.Workstream && subscription.ConversationPolicy != "flat"
            && owned.Spawn is not null && !string.IsNullOrEmpty(owned.WorkstreamId) ? owned.WorkstreamId! : "";

    /// <summary>Telegram topic name / Slack root heading: "{story} · {workstream}" or the story id.</summary>
    internal static string? ConversationTitle(ChatOwnedScope owned, string childKey)
    {
        var story = owned.Spawn?.StoryId;
        if (string.IsNullOrEmpty(story)) return null;
        return childKey.Length == 0 ? story : $"{story} · {owned.TargetLabel ?? childKey}";
    }
}