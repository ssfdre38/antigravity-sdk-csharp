using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Antigravity.Localharness;

namespace Antigravity.Sdk.Tools;

/// <summary>
/// Execution context injected into custom tools.
/// </summary>
public class ToolContext
{
    public CancellationToken CancellationToken { get; set; } = CancellationToken.None;
}

/// <summary>
/// Reflection-based coordinator for registering C# methods as Agent tools,
/// auto-generating their JSON schemas, and dynamically executing them.
/// </summary>
public class ToolRunner
{
    private readonly Dictionary<string, (MethodInfo Method, object? Target)> _tools = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<Tool> _toolDefinitions = new();

    /// <summary>
    /// Gets all generated Protobuf Tool definitions for registration in the HarnessConfig.
    /// </summary>
    public IReadOnlyList<Tool> ToolDefinitions => _toolDefinitions;

    /// <summary>
    /// Registers a C# method as an Antigravity tool.
    /// The method must be decorated with [AntigravityTool].
    /// </summary>
    public void RegisterTool(Delegate methodDelegate)
    {
        RegisterTool(methodDelegate.Method, methodDelegate.Target);
    }

    /// <summary>
    /// Registers an instance or static method.
    /// </summary>
    public void RegisterTool(MethodInfo method, object? targetInstance)
    {
        var attr = method.GetCustomAttribute<AntigravityToolAttribute>()
            ?? throw new ArgumentException($"Method '{method.Name}' must be decorated with [AntigravityTool] to be registered.");

        string toolName = attr.Name ?? method.Name;
        if (_tools.ContainsKey(toolName))
        {
            throw new InvalidOperationException($"A tool with name '{toolName}' is already registered.");
        }

        _tools[toolName] = (method, targetInstance);

        // Generate JSON schema
        var schemaObj = new JsonObject
        {
            ["type"] = "object"
        };
        var propertiesObj = new JsonObject();
        var requiredArr = new JsonArray();

        foreach (var param in method.GetParameters())
        {
            if (param.ParameterType == typeof(ToolContext))
            {
                continue;
            }

            string paramName = param.Name ?? throw new InvalidOperationException("Parameter name cannot be null.");
            var paramSchema = new JsonObject
            {
                ["type"] = MapTypeToJsonType(param.ParameterType)
            };

            var descAttr = param.GetCustomAttribute<ToolParameterAttribute>();
            if (descAttr != null)
            {
                paramSchema["description"] = descAttr.Description;
            }

            propertiesObj[paramName] = paramSchema;

            if (!param.HasDefaultValue)
            {
                requiredArr.Add(paramName);
            }
        }

        schemaObj["properties"] = propertiesObj;
        if (requiredArr.Count > 0)
        {
            schemaObj["required"] = requiredArr;
        }

        var toolDef = new Tool
        {
            Name = toolName,
            Description = attr.Description,
            ParametersJsonSchema = schemaObj.ToJsonString()
        };

        _toolDefinitions.Add(toolDef);
    }

    /// <summary>
    /// Executes a tool call using reflection, returning a strongly-typed ToolResponse.
    /// </summary>
    public async Task<ToolResponse> ExecuteToolAsync(ToolCall toolCall, ToolContext? context = null)
    {
        if (!_tools.TryGetValue(toolCall.Name, out var registration))
        {
            return new ToolResponse
            {
                Id = toolCall.Id,
                ResponseJson = $"{{\"error\": \"Tool '{toolCall.Name}' was not found in registered tools.\"}}"
            };
        }

        var (method, target) = registration;
        var parameters = method.GetParameters();
        object?[] args = new object?[parameters.Length];

        Dictionary<string, JsonElement>? argsDict = null;
        if (!string.IsNullOrEmpty(toolCall.ArgumentsJson))
        {
            try
            {
                var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                argsDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(toolCall.ArgumentsJson, options);
            }
            catch (Exception ex)
            {
                return new ToolResponse
                {
                    Id = toolCall.Id,
                    ResponseJson = $"{{\"error\": \"Failed to parse tool arguments JSON: {ex.Message}\"}}"
                };
            }
        }

        for (int i = 0; i < parameters.Length; i++)
        {
            var param = parameters[i];
            if (param.ParameterType == typeof(ToolContext))
            {
                args[i] = context ?? new ToolContext();
                continue;
            }

            string paramName = param.Name ?? "";
            if (argsDict != null && TryGetCaseInsensitiveKey(argsDict, paramName, out var element))
            {
                try
                {
                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    args[i] = JsonSerializer.Deserialize(element.GetRawText(), param.ParameterType, options);
                }
                catch (Exception ex)
                {
                    return new ToolResponse
                    {
                        Id = toolCall.Id,
                        ResponseJson = $"{{\"error\": \"Failed to deserialize parameter '{paramName}' to type '{param.ParameterType.Name}': {ex.Message}\"}}"
                    };
                }
            }
            else if (param.HasDefaultValue)
            {
                args[i] = param.DefaultValue;
            }
            else
            {
                args[i] = param.ParameterType.IsValueType ? Activator.CreateInstance(param.ParameterType) : null;
            }
        }

        try
        {
            object? result = method.Invoke(target, args);

            if (result is Task task)
            {
                await task;
                var resultProperty = task.GetType().GetProperty("Result");
                result = resultProperty?.GetValue(task);
            }

            string resultJson;
            if (result == null)
            {
                resultJson = "{\"status\": \"success\"}";
            }
            else if (result is string str)
            {
                resultJson = JsonSerializer.Serialize(new { result = str });
            }
            else
            {
                resultJson = JsonSerializer.Serialize(result);
            }

            return new ToolResponse
            {
                Id = toolCall.Id,
                ResponseJson = resultJson
            };
        }
        catch (TargetInvocationException tie)
        {
            var inner = tie.InnerException ?? tie;
            return new ToolResponse
            {
                Id = toolCall.Id,
                ResponseJson = $"{{\"error\": \"Exception thrown during tool execution: {inner.Message}\"}}"
            };
        }
        catch (Exception ex)
        {
            return new ToolResponse
            {
                Id = toolCall.Id,
                ResponseJson = $"{{\"error\": \"Failed to invoke tool: {ex.Message}\"}}"
            };
        }
    }

    private static string MapTypeToJsonType(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying == typeof(string)) return "string";
        if (underlying == typeof(bool)) return "boolean";
        if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short) || underlying == typeof(byte)) return "integer";
        if (underlying == typeof(double) || underlying == typeof(float) || underlying == typeof(decimal)) return "number";
        if (underlying.IsArray || (underlying.IsGenericType && typeof(System.Collections.IEnumerable).IsAssignableFrom(underlying))) return "array";
        return "object";
    }

    private static bool IsNullable(Type type)
    {
        if (!type.IsValueType) return true; // Reference types are nullable
        if (Nullable.GetUnderlyingType(type) != null) return true; // Nullable<T>
        return false;
    }

    private static bool TryGetCaseInsensitiveKey(Dictionary<string, JsonElement> dict, string key, out JsonElement element)
    {
        if (dict.TryGetValue(key, out element))
        {
            return true;
        }

        foreach (var pair in dict)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                element = pair.Value;
                return true;
            }
        }

        element = default;
        return false;
    }
}
