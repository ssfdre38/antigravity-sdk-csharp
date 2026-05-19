using System;

namespace Antigravity.Sdk.Tools;

/// <summary>
/// Decorates C# methods to register them as tools that can be invoked by the Antigravity Agent.
/// </summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public class AntigravityToolAttribute : Attribute
{
    public string? Name { get; set; }
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Provides a description for tool parameters, which is embedded into the auto-generated JSON Schema.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter)]
public class ToolParameterAttribute : Attribute
{
    public string Description { get; set; }

    public ToolParameterAttribute(string description)
    {
        Description = description;
    }
}
