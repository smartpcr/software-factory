// -----------------------------------------------------------------------
// <copyright file="WorkstreamAgentOverrides.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services.Stories;

using Forge.Api.Agents;
using Forge.Api.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// The operator's per-workstream choice of agent provider, model and
/// reasoning effort for the generator and the evaluator (Operator tab).
///
/// <para>The crew configuration still decides the defaults. An override
/// replaces only the settings the operator set; the rest stay on the default.
/// The gen-eval loop calls <see cref="Resolve"/> at the start of every turn,
/// so a change applies from the next turn of a running workstream.</para>
///
/// <para>Rules the resolver and <see cref="Validate"/> enforce:</para>
/// <list type="bullet">
///   <item>Model ids differ between providers, so choosing a provider other
///   than the default also requires choosing a model.</item>
///   <item>Switching to Claude runs the Claude CLI, the Claude runner that can
///   use tools in the worktree; switching to Copilot runs the Copilot SDK.</item>
///   <item>The generator and the evaluator must run on different models. A
///   pair that would match is refused when saved; if the defaults change
///   underneath a saved override, the loop drops the clashing override for
///   that turn and records why.</item>
/// </list>
/// </summary>
public static class WorkstreamAgentOverrides
{
    public const string GeneratorRole = "generator";
    public const string EvaluatorRole = "evaluator";

    /// <summary>Transcript event emitted when the operator saves an override.</summary>
    public const string SavedEventKind = "task.operator.agent-override";

    /// <summary>Transcript event emitted when a turn starts on different settings than the previous turn.</summary>
    public const string AppliedEventKind = "task.operator.agent-runtime";

    /// <summary>Transcript event emitted when the loop has to ignore an override.</summary>
    public const string RejectedEventKind = "task.operator.agent-override-rejected";

    public static readonly IReadOnlyList<string> Roles = new[] { GeneratorRole, EvaluatorRole };

    public static readonly IReadOnlyList<string> Backends = new[] { "copilot", "claude" };

    public static readonly IReadOnlyList<string> Efforts = new[] { "low", "medium", "high", "xhigh", "max" };

    /// <summary>The settings one role runs with for one turn.</summary>
    /// <param name="Context">The agent context to invoke the runner with.</param>
    /// <param name="BackendStr">Provider name for events and agent memory.</param>
    /// <param name="InvokeStr">Invoke mode name for events and agent memory.</param>
    /// <param name="Overridden">True when any operator override applied.</param>
    /// <param name="RuntimeSwitched">True when the provider or invoke mode differs from the default, so agent memory from the default runtime cannot be resumed.</param>
    public sealed record EffectiveRuntime(
        AgentContext Context,
        string BackendStr,
        string InvokeStr,
        bool Overridden,
        bool RuntimeSwitched)
    {
        /// <summary>Identity of the settings; a change between turns means a pooled session is stale.</summary>
        public string Signature =>
            $"{this.Context.Backend}|{this.Context.InvokeMode}|{this.Context.Model}|{this.Context.ReasoningEffort}";
    }

    /// <summary>Both roles' settings for one turn.</summary>
    /// <param name="Rejection">Why an override was ignored this turn; null when none was.</param>
    public sealed record ResolvedPair(EffectiveRuntime Generator, EffectiveRuntime? Evaluator, string? Rejection);

    public static bool IsRole(string? role) =>
        role is not null && Roles.Contains(role, StringComparer.Ordinal);

    public static bool HasOverride(WorkstreamAgentOverrideRow? row) =>
        row is not null
        && (!string.IsNullOrWhiteSpace(row.Backend)
            || !string.IsNullOrWhiteSpace(row.Model)
            || !string.IsNullOrWhiteSpace(row.ReasoningEffort));

    /// <summary>Lower-cases and trims a setting; blank becomes null (= default).</summary>
    public static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToLowerInvariant();

    /// <summary>
    /// Applies one role's override to the context the crew configuration
    /// resolved. A provider switch without a model is ignored (the endpoint
    /// refuses to save one), because the default model id belongs to the
    /// default provider.
    /// </summary>
    public static EffectiveRuntime Apply(
        AgentContext defaults, string defaultBackendStr, string defaultInvokeStr, WorkstreamAgentOverrideRow? row)
    {
        if (!HasOverride(row))
        {
            return new EffectiveRuntime(defaults, defaultBackendStr, defaultInvokeStr, Overridden: false, RuntimeSwitched: false);
        }

        var model = string.IsNullOrWhiteSpace(row!.Model) ? null : row.Model.Trim();
        var backend = Normalize(row.Backend) switch
        {
            "claude" => AgentBackend.Claude,
            "copilot" => AgentBackend.Copilot,
            _ => defaults.Backend,
        };
        if (backend != defaults.Backend && model is null)
        {
            backend = defaults.Backend;
        }

        var switched = backend != defaults.Backend;
        var invokeMode = !switched
            ? defaults.InvokeMode
            : backend == AgentBackend.Claude ? AgentInvokeMode.Cli : AgentInvokeMode.Sdk;
        var context = defaults with
        {
            Backend = backend,
            InvokeMode = invokeMode,
            Model = model ?? defaults.Model,
            ReasoningEffort = Normalize(row.ReasoningEffort) ?? defaults.ReasoningEffort,
        };
        return new EffectiveRuntime(
            context,
            switched ? backend.ToString().ToLowerInvariant() : defaultBackendStr,
            switched ? invokeMode.ToString().ToLowerInvariant() : defaultInvokeStr,
            Overridden: true,
            RuntimeSwitched: switched || invokeMode != defaults.InvokeMode);
    }

    /// <summary>
    /// Resolves both roles for one turn and enforces the different-models
    /// rule: when the effective models match, the evaluator's model override
    /// is dropped first, otherwise the generator's override.
    /// </summary>
    public static ResolvedPair Resolve(
        AgentContext genDefaults,
        string genBackendStr,
        string genInvokeStr,
        AgentContext? evalDefaults,
        string evalBackendStr,
        string evalInvokeStr,
        IReadOnlyCollection<WorkstreamAgentOverrideRow> rows)
    {
        var genRow = rows.FirstOrDefault(r => r.Role == GeneratorRole);
        var evalRow = rows.FirstOrDefault(r => r.Role == EvaluatorRole);
        var gen = Apply(genDefaults, genBackendStr, genInvokeStr, genRow);
        if (evalDefaults is null)
        {
            return new ResolvedPair(gen, null, null);
        }

        var eval = Apply(evalDefaults, evalBackendStr, evalInvokeStr, evalRow);
        string? rejection = null;
        if (SameModel(gen, eval))
        {
            if (!string.IsNullOrWhiteSpace(evalRow?.Model))
            {
                rejection = $"Evaluator override ignored: model '{eval.Context.Model}' is also the generator's model, "
                    + "and the generator and evaluator must run on different models.";
                eval = Apply(evalDefaults, evalBackendStr, evalInvokeStr, null);
            }
            else if (gen.Overridden)
            {
                rejection = $"Generator override ignored: model '{gen.Context.Model}' is also the evaluator's model, "
                    + "and the generator and evaluator must run on different models.";
                gen = Apply(genDefaults, genBackendStr, genInvokeStr, null);
            }
        }

        return new ResolvedPair(gen, eval, rejection);
    }

    /// <summary>
    /// Checks an override before it is saved. Returns the reason it is
    /// refused, or null when it may be saved. <paramref name="existing"/> is
    /// the role's current row (carrying the recorded defaults) and
    /// <paramref name="other"/> the other role's.
    /// </summary>
    public static string? Validate(
        string? backend,
        string? model,
        string? effort,
        WorkstreamAgentOverrideRow? existing,
        WorkstreamAgentOverrideRow? other,
        IModelRegistry registry)
    {
        if (backend is not null && !Backends.Contains(backend, StringComparer.Ordinal))
        {
            return $"Unknown provider '{backend}'. Use one of: {string.Join(", ", Backends)}.";
        }

        if (effort is not null && !Efforts.Contains(effort, StringComparer.Ordinal))
        {
            return $"Unknown reasoning effort '{effort}'. Use one of: {string.Join(", ", Efforts)}.";
        }

        var defaultBackend = Normalize(existing?.DefaultBackend);
        var switchesProvider = backend is not null && !string.Equals(backend, defaultBackend, StringComparison.Ordinal);
        if (switchesProvider && model is null)
        {
            return $"Choose a model for provider '{backend}': model ids differ between providers.";
        }

        if (model is not null)
        {
            var info = registry.Find(model);
            if (info is null)
            {
                return $"Model '{model}' is not in the Forge model catalog.";
            }

            if (registry.ValidateAssignable(model) is { } notAssignable)
            {
                return notAssignable;
            }

            var effectiveBackend = backend ?? defaultBackend ?? "copilot";
            var expectedVendor = effectiveBackend == "claude" ? "anthropic" : "copilot";
            if (!string.Equals(info.Vendor, expectedVendor, StringComparison.OrdinalIgnoreCase))
            {
                return $"Model '{model}' is served by '{info.Vendor}', not by provider '{effectiveBackend}'.";
            }
        }

        var myModel = model ?? existing?.DefaultModel;
        var otherModel = string.IsNullOrWhiteSpace(other?.Model) ? other?.DefaultModel : other!.Model;
        if (!string.IsNullOrWhiteSpace(myModel)
            && string.Equals(myModel, otherModel, StringComparison.OrdinalIgnoreCase))
        {
            return $"The generator and evaluator must run on different models; '{myModel}' is already the other role's model.";
        }

        return null;
    }

    /// <summary>Reads both roles' rows for a work item.</summary>
    public static async Task<IReadOnlyList<WorkstreamAgentOverrideRow>> LoadAsync(
        IServiceScopeFactory scopeFactory, string workItemId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(workItemId)) return Array.Empty<WorkstreamAgentOverrideRow>();
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
        return await db.WorkstreamAgentOverrides.AsNoTracking()
            .Where(r => r.WorkstreamId == workItemId)
            .ToListAsync(ct);
    }

    /// <summary>
    /// Records what the crew configuration resolved for each role, so the
    /// Operator tab can show what "Default" means. Leaves the operator's
    /// override columns untouched. Failures are logged and never stop the loop.
    /// </summary>
    public static async Task RecordDefaultsAsync(
        IServiceScopeFactory scopeFactory,
        string workItemId,
        string genAgentId,
        AgentContext genContext,
        string genBackendStr,
        string genInvokeStr,
        string? evalAgentId,
        AgentContext? evalContext,
        ILogger? logger,
        CancellationToken ct)
    {
        if (string.IsNullOrEmpty(workItemId)) return;
        try
        {
            using var scope = scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ProductDbContext>();
            var rows = await db.WorkstreamAgentOverrides
                .Where(r => r.WorkstreamId == workItemId)
                .ToListAsync(ct);
            var now = DateTimeOffset.UtcNow;

            void Upsert(string role, string agentId, string backend, string invokeMode, string model, string? effort)
            {
                var row = rows.FirstOrDefault(r => r.Role == role);
                if (row is null)
                {
                    row = new WorkstreamAgentOverrideRow { WorkstreamId = workItemId, Role = role };
                    db.WorkstreamAgentOverrides.Add(row);
                }

                row.DefaultAgentId = agentId;
                row.DefaultBackend = Normalize(backend);
                row.DefaultInvokeMode = Normalize(invokeMode);
                row.DefaultModel = model;
                row.DefaultReasoningEffort = Normalize(effort);
                row.DefaultsRecordedAt = now;
            }

            Upsert(GeneratorRole, genAgentId, genBackendStr, genInvokeStr, genContext.Model, genContext.ReasoningEffort);
            if (evalContext is not null && !string.IsNullOrEmpty(evalAgentId))
            {
                Upsert(
                    EvaluatorRole,
                    evalAgentId!,
                    evalContext.Backend.ToString(),
                    evalContext.InvokeMode.ToString(),
                    evalContext.Model,
                    evalContext.ReasoningEffort);
            }

            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger?.LogWarning(ex, "Failed to record the agent runtime defaults for {WorkItemId}.", workItemId);
        }
    }

    private static bool SameModel(EffectiveRuntime a, EffectiveRuntime b) =>
        !string.IsNullOrEmpty(a.Context.Model)
        && string.Equals(a.Context.Model, b.Context.Model, StringComparison.OrdinalIgnoreCase);
}