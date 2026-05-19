using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Antigravity.Localharness;
using Antigravity.Sdk.Conversation;
using Antigravity.Sdk.Hooks;
using Antigravity.Sdk.Tools;
using Xunit;

namespace Antigravity.Sdk.Tests;

public class AntigravityTests
{
    [Fact]
    public void ToolRunner_ShouldGenerateCorrectSchema()
    {
        var runner = new ToolRunner();
        runner.RegisterTool(SampleTool);

        Assert.Single(runner.ToolDefinitions);
        var def = runner.ToolDefinitions[0];

        Assert.Equal("SampleTool", def.Name);
        Assert.Equal("A sample tool for testing.", def.Description);

        // Verify JSON schema
        var doc = JsonDocument.Parse(def.ParametersJsonSchema);
        var root = doc.RootElement;
        Assert.Equal("object", root.GetProperty("type").GetString());
        
        var properties = root.GetProperty("properties");
        Assert.True(properties.TryGetProperty("message", out var messageProp));
        Assert.Equal("string", messageProp.GetProperty("type").GetString());
        Assert.Equal("The message to print.", messageProp.GetProperty("description").GetString());

        Assert.True(properties.TryGetProperty("count", out var countProp));
        Assert.Equal("integer", countProp.GetProperty("type").GetString());

        var required = root.GetProperty("required");
        Assert.Equal(1, required.GetArrayLength());
        Assert.Equal("message", required[0].GetString()); // count has default value, so not required
    }

    [Fact]
    public async Task ToolRunner_ShouldExecuteMethodCorrectly()
    {
        var runner = new ToolRunner();
        runner.RegisterTool(SampleTool);

        var toolCall = new ToolCall
        {
            Id = "call-123",
            Name = "SampleTool",
            ArgumentsJson = "{\"message\": \"hello world\", \"count\": 3}"
        };

        var response = await runner.ExecuteToolAsync(toolCall);

        Assert.Equal("call-123", response.Id);
        
        var resultDoc = JsonDocument.Parse(response.ResponseJson);
        var resultString = resultDoc.RootElement.GetProperty("result").GetString();
        Assert.Equal("Received: hello world, repeated 3 times.", resultString);
    }

    [Fact]
    public async Task SafetyPolicy_ShouldEnforceAllowAndDenyRules()
    {
        var policy = new SafetyPolicy();
        policy.Allow("view_file");
        policy.Deny("run_command");

        var viewFileCall = new ToolCall { Name = "view_file" };
        var runCommandCall = new ToolCall { Name = "run_command" };
        var randomCall = new ToolCall { Name = "arbitrary_tool" };

        Assert.True(await policy.PreToolAsync(viewFileCall, CancellationToken.None));
        Assert.False(await policy.PreToolAsync(runCommandCall, CancellationToken.None));
        Assert.False(await policy.PreToolAsync(randomCall, CancellationToken.None)); // Block because there are allow rules, but this wasn't allowed

        // Test fallback allow all
        var allowAllPolicy = new SafetyPolicy().Allow("*");
        Assert.True(await allowAllPolicy.PreToolAsync(randomCall, CancellationToken.None));
    }

    [Fact]
    public async Task ChatResponse_ShouldSupportConcurrentCursorStreaming()
    {
        var response = new ChatResponse();

        // Start a task to read the text cursor
        var textTask = Task.Run(async () =>
        {
            var textParts = new List<string>();
            await foreach (var text in response.Text)
            {
                textParts.Add(text);
            }
            return string.Concat(textParts);
        });

        // Start a task to read thoughts cursor
        var thoughtsTask = Task.Run(async () =>
        {
            var thoughtsParts = new List<string>();
            await foreach (var thought in response.Thoughts)
            {
                thoughtsParts.Add(thought);
            }
            return string.Concat(thoughtsParts);
        });

        // Simulate incoming chunks
        response.AddChunk(new StreamChunk(ThinkingDelta: "Thinking..."));
        response.AddChunk(new StreamChunk(TextDelta: "Hello"));
        response.AddChunk(new StreamChunk(ThinkingDelta: " Almost done."));
        response.AddChunk(new StreamChunk(TextDelta: " World"));
        response.Complete();

        var textResult = await textTask;
        var thoughtsResult = await thoughtsTask;

        Assert.Equal("Hello World", textResult);
        Assert.Equal("Thinking... Almost done.", thoughtsResult);

        // Verify replay: a new consumer starts from the beginning
        var replayTextParts = new List<string>();
        await foreach (var text in response.Text)
        {
            replayTextParts.Add(text);
        }
        Assert.Equal("Hello World", string.Concat(replayTextParts));
    }

    [AntigravityTool(Description = "A sample tool for testing.")]
    public static string SampleTool(
        [ToolParameter("The message to print.")] string message,
        int count = 1)
    {
        return $"Received: {message}, repeated {count} times.";
    }
}
