// -----------------------------------------------------------------------
// <copyright file="ClaudeCliAuthProbe.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Agents;

using System.Diagnostics;
using System.Text.Json;

/// <summary>
/// Who the <c>claude</c> CLI on this host is signed in as, read from
/// <c>claude auth status --json</c>. The Claude · CLI runtime starts that CLI
/// as the Forge.Api process user, so this is the account (and the billing)
/// its turns use: a claude.ai subscription or an Anthropic Console sign-in.
/// The Claude · SDK runtime does not use it; it calls the API with
/// <see cref="AgentRunnerOptions.AnthropicApiKey"/>.
/// <para>
/// The result is cached for <see cref="CacheFor"/> so opening Settings does
/// not start a process on every refresh. A missing CLI, a timeout or
/// unreadable output becomes <see cref="ClaudeCliAuth.Error"/>, never an
/// exception.
/// </para>
/// </summary>
public static class ClaudeCliAuthProbe
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static (string CliPath, DateTimeOffset At, ClaudeCliAuth Result)? cached;

    /// <summary>Reads the sign-in, or the cached reading when it is fresh.</summary>
    /// <param name="cliPath">The resolved <c>claude</c> executable.</param>
    /// <param name="refresh">True skips the cache.</param>
    public static async Task<ClaudeCliAuth> ReadAsync(string cliPath, bool refresh, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            if (!refresh && cached is { } hit && hit.CliPath == cliPath && DateTimeOffset.UtcNow - hit.At < CacheFor)
            {
                return hit.Result;
            }

            var result = await RunAsync(cliPath, ct);
            cached = (cliPath, DateTimeOffset.UtcNow, result);
            return result;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>
    /// Parses the CLI's JSON. Pure, so the field mapping is unit-tested.
    /// Unknown or missing fields stay null.
    /// </summary>
    internal static ClaudeCliAuth Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new ClaudeCliAuth(
                Available: true,
                LoggedIn: root.TryGetProperty("loggedIn", out var li) && li.ValueKind == JsonValueKind.True,
                AuthMethod: Str(root, "authMethod"),
                SubscriptionType: Str(root, "subscriptionType"),
                Account: Str(root, "email"),
                OrgName: Str(root, "orgName"),
                LoginExpiresAt: DateTimeOffset.TryParse(Str(root, "loginExpiresAt"), out var expires) ? expires : null,
                Error: null);
        }
        catch (JsonException ex)
        {
            return ClaudeCliAuth.Failed($"Could not read `claude auth status` output: {ex.Message}");
        }
    }

    private static async Task<ClaudeCliAuth> RunAsync(string cliPath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = cliPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("auth");
        psi.ArgumentList.Add("status");
        psi.ArgumentList.Add("--json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        Process? process = null;
        try
        {
            process = Process.Start(psi);
            if (process is null)
            {
                return ClaudeCliAuth.Failed($"Could not start '{cliPath}'.");
            }

            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await stdout;
            if (string.IsNullOrWhiteSpace(output))
            {
                var err = (await stderr).Trim();
                return ClaudeCliAuth.Failed($"`claude auth status` printed nothing (exit {process.ExitCode}){(err.Length > 0 ? ": " + err : ".")}");
            }

            return Parse(output);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ClaudeCliAuth.Failed($"`claude auth status` did not answer within {Timeout.TotalSeconds:0} s.");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return ClaudeCliAuth.Failed($"The claude CLI was not found ('{cliPath}'): {ex.Message}");
        }
        finally
        {
            if (process is not null)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: true);
                    }
                }
                catch (InvalidOperationException)
                {
                    // Already gone.
                }

                process.Dispose();
            }
        }
    }

    private static string? Str(JsonElement root, string name)
        => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}

/// <summary>
/// The <c>claude</c> CLI's sign-in. <paramref name="AuthMethod"/> is the CLI's
/// own name for it (<c>claude.ai</c> for a subscription login);
/// <paramref name="SubscriptionType"/> is the plan (e.g. <c>max</c>, <c>pro</c>)
/// when signed in through claude.ai.
/// </summary>
public sealed record ClaudeCliAuth(
    bool Available,
    bool LoggedIn,
    string? AuthMethod,
    string? SubscriptionType,
    string? Account,
    string? OrgName,
    DateTimeOffset? LoginExpiresAt,
    string? Error)
{
    public static ClaudeCliAuth Failed(string error) => new(false, false, null, null, null, null, null, error);
}