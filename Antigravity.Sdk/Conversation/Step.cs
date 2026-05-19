using System.Collections.Generic;
using Antigravity.Localharness;

namespace Antigravity.Sdk.Conversation;

/// <summary>
/// A strongly-typed C# record representing a completed or active step in the conversation's trajectory.
/// </summary>
public record Step(
    uint StepIndex,
    StepUpdate.Types.State State,
    StepUpdate.Types.Source Source,
    string Text = "",
    string Thinking = "",
    List<ToolCall>? ToolCalls = null,
    List<ToolResponse>? ToolResponses = null,
    string ErrorMessage = ""
);
