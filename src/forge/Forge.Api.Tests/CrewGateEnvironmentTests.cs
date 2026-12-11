// -----------------------------------------------------------------------
// <copyright file="CrewGateEnvironmentTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Forge.Api.Agents;
using Forge.Api.Services;
using Xunit;

/// <summary>
/// The crew queue's build and test gates (build-fix and crew deliveries) run
/// with the environment of a fresh shell. They inherited Forge.Api's own, whose
/// MSBuild SDK-resolver variables made every <c>dotnet build</c> fail in
/// seconds with "MSBuild server unavailable" and "Build FAILED. 0 Error(s)":
/// harness stage 6.2-e2e's build-fix gate on 2026-12-11.
/// </summary>
public sealed class CrewGateEnvironmentTests
{
    [Fact]
    public void A_Gate_Command_Gets_No_Msbuild_Resolver_Variables_From_Forge()
    {
        var psi = new ProcessStartInfo("dotnet");
        foreach (var name in ChildProcessEnv.DeniedVars)
        {
            psi.Environment[name] = @"C:\Program Files\dotnet\sdk\10.0.405\injected";
        }

        CrewQueueWorker.PrepareGateEnvironment(psi);

        foreach (var name in ChildProcessEnv.DeniedVars)
        {
            Assert.False(psi.Environment.ContainsKey(name), $"{name} reached the gate command");
        }

        Assert.False(string.IsNullOrEmpty(psi.Environment["Path"]));
    }

    [Fact]
    public void A_Gate_Command_Runs_Without_The_Msbuild_Server_Or_Node_Reuse()
    {
        var psi = new ProcessStartInfo("dotnet");

        CrewQueueWorker.PrepareGateEnvironment(psi);

        Assert.Equal("0", psi.Environment["DOTNET_CLI_USE_MSBUILD_SERVER"]);
        Assert.Equal("1", psi.Environment["MSBUILDDISABLENODEREUSE"]);
    }

    [Fact]
    public async Task The_Gate_Runner_Starts_Commands_With_The_Gate_Environment()
    {
        var (code, stdout, _, timedOut) = await CrewQueueWorker.RunCommandAsync(
            Path.GetTempPath(), "cmd /c set DOTNET_CLI_USE_MSBUILD_SERVER");

        Assert.Equal(0, code);
        Assert.False(timedOut);
        Assert.Contains("DOTNET_CLI_USE_MSBUILD_SERVER=0", stdout);
    }
}