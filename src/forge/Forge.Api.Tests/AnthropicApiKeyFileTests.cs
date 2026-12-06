// -----------------------------------------------------------------------
// <copyright file="AnthropicApiKeyFileTests.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Tests;

using System;
using System.IO;
using Forge.Api.Agents;
using Xunit;

/// <summary>
/// Forge:Agents:AnthropicApiKeyFile — the Claude SDK runtime's key read from a
/// private file at startup. Keys here are fakes.
/// </summary>
public sealed class AnthropicApiKeyFileTests : IDisposable
{
    private const string FakeKey = "sk-ant-api03-FAKE-key-for-tests-only";

    private readonly string dir = Path.Combine(Path.GetTempPath(), $"forge-keyfile-{Guid.NewGuid():N}");

    public AnthropicApiKeyFileTests() => Directory.CreateDirectory(this.dir);

    public void Dispose() => Directory.Delete(this.dir, recursive: true);

    [Theory]
    [InlineData(FakeKey)]
    [InlineData("anthropic_subscription_key: " + FakeKey)]
    [InlineData("ANTHROPIC_API_KEY=\"" + FakeKey + "\"")]
    [InlineData("\n\n  " + FakeKey + "  \n")]
    public void Read_TakesTheKeyAloneOrFromANameKeyLine(string content)
    {
        var result = AnthropicApiKeyFile.Read(this.Write(content));

        Assert.True(result.Loaded);
        Assert.Equal(FakeKey, result.Key);
        Assert.Null(result.Error);
    }

    [Fact]
    public void Read_ExpandsEnvironmentVariablesInThePath()
    {
        var path = this.Write(FakeKey);
        Environment.SetEnvironmentVariable("FORGE_TEST_KEY_DIR", this.dir);
        try
        {
            var result = AnthropicApiKeyFile.Read(Path.Combine("%FORGE_TEST_KEY_DIR%", Path.GetFileName(path)));

            Assert.Equal(path, result.Path);
            Assert.Equal(FakeKey, result.Key);
        }
        finally
        {
            Environment.SetEnvironmentVariable("FORGE_TEST_KEY_DIR", null);
        }
    }

    [Fact]
    public void Read_AMissingOrEmptyFile_LeavesTheKeyUnsetWithAReason()
    {
        var missing = AnthropicApiKeyFile.Read(Path.Combine(this.dir, "nope"));
        var empty = AnthropicApiKeyFile.Read(this.Write("  \n"));

        Assert.False(missing.Loaded);
        Assert.Contains("not found", missing.Error);
        Assert.False(empty.Loaded);
        Assert.Contains("is empty", empty.Error);
    }

    [Fact]
    public void Read_NoFileConfigured_IsNotAnError()
    {
        var result = AnthropicApiKeyFile.Read(null);

        Assert.False(result.Loaded);
        Assert.Null(result.Error);
        Assert.Null(result.Path);
    }

    [Fact]
    public void Apply_UsesTheFile_OnlyWhenNoKeyIsConfigured()
    {
        var file = AnthropicApiKeyFile.Read(this.Write(FakeKey));
        var unset = new AgentRunnerOptions();
        var configured = new AgentRunnerOptions { AnthropicApiKey = "sk-ant-api03-from-config" };

        AnthropicApiKeyFile.Apply(unset, file);
        AnthropicApiKeyFile.Apply(configured, file);

        Assert.Equal(FakeKey, unset.AnthropicApiKey);
        Assert.Equal("sk-ant-api03-from-config", configured.AnthropicApiKey);
    }

    private string Write(string content)
    {
        var path = Path.Combine(this.dir, $"key-{Guid.NewGuid():N}");
        File.WriteAllText(path, content);
        return path;
    }
}