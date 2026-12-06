// -----------------------------------------------------------------------
// <copyright file="WorkstreamAgentOverrideRow.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Persistence;

/// <summary>
/// The agent provider, model and reasoning effort one role (generator or
/// evaluator) of one workstream runs with. One row per (workstream, role).
///
/// <para>Two halves. The <c>Default*</c> columns record what the crew
/// configuration resolved to the last time the gen-eval loop started, so the
/// Operator tab can show what "Default" means. The override columns hold the
/// operator's choice; null in a column means "use the default" for that
/// setting. The loop reads the row at the start of every iteration, so a
/// change applies from the next turn without a restart.</para>
/// </summary>
public class WorkstreamAgentOverrideRow
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>The workstream (or plan-doc work item) the row belongs to.</summary>
    public string WorkstreamId { get; set; } = string.Empty;

    /// <summary><c>generator</c> or <c>evaluator</c>.</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>Operator-chosen provider (<c>copilot</c> or <c>claude</c>); null = default.</summary>
    public string? Backend { get; set; }

    /// <summary>Operator-chosen model id; null = default.</summary>
    public string? Model { get; set; }

    /// <summary>Operator-chosen reasoning effort (low, medium, high, xhigh, max); null = default.</summary>
    public string? ReasoningEffort { get; set; }

    /// <summary>Provider the crew configuration resolved to at the last loop start.</summary>
    public string? DefaultBackend { get; set; }

    /// <summary>Model the crew configuration resolved to at the last loop start.</summary>
    public string? DefaultModel { get; set; }

    /// <summary>Invoke mode (<c>sdk</c> or <c>cli</c>) the crew configuration resolved to.</summary>
    public string? DefaultInvokeMode { get; set; }

    /// <summary>
    /// Reasoning effort the crew configuration resolved to (the crew's
    /// generator or evaluator effort, Phase 113); null = the model's default.
    /// </summary>
    public string? DefaultReasoningEffort { get; set; }

    /// <summary>Agent that ran the role at the last loop start.</summary>
    public string? DefaultAgentId { get; set; }

    /// <summary>When the defaults were last recorded; null until the loop first runs.</summary>
    public DateTimeOffset? DefaultsRecordedAt { get; set; }

    /// <summary>When the operator last changed the override.</summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>Who last changed the override.</summary>
    public string? UpdatedBy { get; set; }
}