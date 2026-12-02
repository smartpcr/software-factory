// -----------------------------------------------------------------------
// <copyright file="OpenQuestionAutoAnswerOptions.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Services;

/// <summary>
/// Settings for <see cref="OpenQuestionAutoAnswerReconciler"/>, bound from
/// <c>Forge:Questions:AutoAnswer:*</c>. A running workstream that asks the
/// operator a question waits for the answer; when nobody answers within
/// <see cref="Timeout"/>, Forge picks the question's default option, marks the
/// answer as automatic and lets the workstream carry on.
/// </summary>
public sealed class OpenQuestionAutoAnswerOptions
{
    public const string SectionName = "Forge:Questions:AutoAnswer";

    /// <summary>When false, questions wait for the operator however long it takes.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a question may wait, from when it was first asked, before its default option is picked.</summary>
    public TimeSpan Timeout { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>How often the reconciler looks for overdue questions.</summary>
    public TimeSpan TickInterval { get; set; } = TimeSpan.FromMinutes(1);
}