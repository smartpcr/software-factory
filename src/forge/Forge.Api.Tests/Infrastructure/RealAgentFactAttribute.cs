// -----------------------------------------------------------------------
// <copyright file="RealAgentFactAttribute.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests.Infrastructure;

using System;
using Xunit;

/// <summary>
/// A fact that drives a real agent backend (a live model through the Copilot
/// or Claude runner), so it needs a signed-in account, spends real tokens and
/// runs for minutes. It is skipped unless the run opts in by setting
/// <see cref="OptInVariable"/> to <c>1</c>; offline runs only have the
/// <c>local-stub</c> model, which cannot produce the scored iterations these
/// tests assert, so a missing backend is reported as a skip rather than a
/// failure or a silent pass.
/// </summary>
public sealed class RealAgentFactAttribute : FactAttribute
{
    /// <summary>Environment variable that opts a run in to real-agent tests.</summary>
    public const string OptInVariable = "FORGE_REAL_AGENT_TESTS";

    /// <summary>Initializes a new instance of the <see cref="RealAgentFactAttribute"/> class.</summary>
    public RealAgentFactAttribute()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable(OptInVariable), "1", StringComparison.Ordinal))
        {
            this.Skip = $"Requires a real agent backend (a signed-in Copilot account for the test crew's model) and spends real tokens; set {OptInVariable}=1 to run it.";
        }
    }
}