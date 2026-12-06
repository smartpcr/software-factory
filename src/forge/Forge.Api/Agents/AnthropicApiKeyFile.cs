// -----------------------------------------------------------------------
// <copyright file="AnthropicApiKeyFile.cs" company="Microsoft Corp.">
//     Copyright (c) Microsoft Corp. All rights reserved.
// </copyright>
// -----------------------------------------------------------------------

namespace Forge.Api.Agents;

/// <summary>
/// Loads the Claude · SDK runtime's API key from the file named by
/// <see cref="AgentRunnerOptions.AnthropicApiKeyFile"/>, once at startup, so
/// the key lives in a private file outside the repository instead of in
/// configuration. The file holds the key alone, or one <c>name: key</c> or
/// <c>name=key</c> line; quotes and whitespace are trimmed. Environment
/// variables in the path (such as <c>%USERPROFILE%</c>) are expanded.
/// <para>
/// A key set directly in <see cref="AgentRunnerOptions.AnthropicApiKey"/>
/// (configuration or the <c>Forge__Agents__AnthropicApiKey</c> environment
/// variable) wins over the file. A missing or empty file leaves the key
/// unset and is reported in <see cref="AnthropicApiKeyFileResult.Error"/>;
/// it never stops Forge from starting. The key is never logged.
/// </para>
/// </summary>
public static class AnthropicApiKeyFile
{
    /// <summary>Reads the key from <paramref name="path"/>.</summary>
    public static AnthropicApiKeyFileResult Read(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return new AnthropicApiKeyFileResult(null, null, null);
        }

        var expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        try
        {
            if (!File.Exists(expanded))
            {
                return new AnthropicApiKeyFileResult(expanded, null, $"Key file '{expanded}' not found.");
            }

            var line = File.ReadLines(expanded).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
            var key = line is null ? null : ExtractKey(line);
            return string.IsNullOrEmpty(key)
                ? new AnthropicApiKeyFileResult(expanded, null, $"Key file '{expanded}' is empty.")
                : new AnthropicApiKeyFileResult(expanded, key, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AnthropicApiKeyFileResult(expanded, null, $"Key file '{expanded}' could not be read: {ex.Message}");
        }
    }

    /// <summary>
    /// Puts the file's key into <paramref name="options"/> unless a key is
    /// already configured there.
    /// </summary>
    public static void Apply(AgentRunnerOptions options, AnthropicApiKeyFileResult file)
    {
        if (string.IsNullOrWhiteSpace(options.AnthropicApiKey) && file.Key is not null)
        {
            options.AnthropicApiKey = file.Key;
        }
    }

    /// <summary>
    /// The key from one line: the whole line, or the part after the first
    /// <c>:</c> or <c>=</c> when the line starts with a name.
    /// </summary>
    internal static string ExtractKey(string line)
    {
        var value = line;
        var separator = line.IndexOfAny(new[] { ':', '=' });
        if (separator > 0 && !line.StartsWith("sk-", StringComparison.Ordinal))
        {
            value = line[(separator + 1)..];
        }

        return value.Trim().Trim('"', '\'').Trim();
    }
}

/// <summary>
/// What startup found in the key file. <paramref name="Path"/> is the
/// expanded path (null when no file is configured); <paramref name="Key"/> is
/// never shown or logged.
/// </summary>
public sealed record AnthropicApiKeyFileResult(string? Path, string? Key, string? Error)
{
    public bool Loaded => this.Key is not null;
}