using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Antigravity.Localharness;

namespace Antigravity.Sdk.Hooks;

/// <summary>
/// A declarative security middleware that evaluates tool execution permissions.
/// Implements IPreToolHook to dynamically intercept execution.
/// </summary>
public class SafetyPolicy : IPreToolHook
{
    private readonly List<string> _allowedTools = new();
    private readonly List<string> _deniedTools = new();

    /// <summary>
    /// Explicitly allows a specific tool or '*' for all tools.
    /// </summary>
    public SafetyPolicy Allow(string toolNamePattern)
    {
        _allowedTools.Add(toolNamePattern);
        return this;
    }

    /// <summary>
    /// Explicitly denies a specific tool or '*' for all tools. Denies take precedence over allows.
    /// </summary>
    public SafetyPolicy Deny(string toolNamePattern)
    {
        _deniedTools.Add(toolNamePattern);
        return this;
    }

    public Task<bool> PreToolAsync(ToolCall toolCall, CancellationToken cancellationToken)
    {
        string name = toolCall.Name;

        // Check explicit denials first
        foreach (var pattern in _deniedTools)
        {
            if (pattern == "*" || string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(false);
            }
        }

        // Check explicit allows
        foreach (var pattern in _allowedTools)
        {
            if (pattern == "*" || string.Equals(pattern, name, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(true);
            }
        }

        // Default behavior:
        // If the user specified explicit allowed tools but this tool wasn't one of them, deny.
        // If there are no allow rules at all, default to allowed.
        bool hasAllowRules = _allowedTools.Count > 0;
        return Task.FromResult(!hasAllowRules);
    }
}
