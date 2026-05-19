using System.Threading;
using System.Threading.Tasks;
using Antigravity.Localharness;

namespace Antigravity.Sdk.Hooks;

/// <summary>
/// Base hook interface for Antigravity lifecycle plugins.
/// </summary>
public interface IHook
{
}

/// <summary>
/// Runs prior to sending a turn input to the model.
/// Allows modification or validation of the input payload.
/// </summary>
public interface IPreTurnHook : IHook
{
    Task PreTurnAsync(InputEvent inputEvent, CancellationToken cancellationToken);
}

/// <summary>
/// Runs after receiving an output event or step update from the harness.
/// </summary>
public interface IPostTurnHook : IHook
{
    Task PostTurnAsync(OutputEvent outputEvent, CancellationToken cancellationToken);
}

/// <summary>
/// Runs before executing a tool requested by the model.
/// Can prevent execution or prompt user confirmation.
/// </summary>
public interface IPreToolHook : IHook
{
    /// <summary>
    /// Evaluates the tool call. Return true to allow, false to intercept/block.
    /// </summary>
    Task<bool> PreToolAsync(ToolCall toolCall, CancellationToken cancellationToken);
}

/// <summary>
/// Runs after a tool has executed and returned its response.
/// Allows modifying or logging the tool output.
/// </summary>
public interface IPostToolHook : IHook
{
    Task PostToolAsync(ToolCall toolCall, ToolResponse toolResponse, CancellationToken cancellationToken);
}
