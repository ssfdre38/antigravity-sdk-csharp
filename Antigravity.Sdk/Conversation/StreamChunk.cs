using Antigravity.Localharness;

namespace Antigravity.Sdk.Conversation;

/// <summary>
/// Represents a slice of the real-time stream generated during an agent interaction.
/// </summary>
public record StreamChunk(
    string? TextDelta = null,
    string? ThinkingDelta = null,
    ToolCall? ToolCall = null,
    StepUpdate? StepUpdate = null,
    OutputEvent? RawEvent = null
);
