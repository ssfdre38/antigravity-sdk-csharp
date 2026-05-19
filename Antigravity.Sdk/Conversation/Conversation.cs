using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Antigravity.Localharness;
using Antigravity.Sdk.Connections;
using Antigravity.Sdk.Hooks;
using Antigravity.Sdk.Tools;

namespace Antigravity.Sdk.Conversation;

/// <summary>
/// Orchestrates the conversation session. Keeps track of step history,
/// handles turn lifecycle, and manages tool execution flows.
/// </summary>
public class Conversation
{
    private readonly IConnection _connection;
    private readonly ToolRunner _toolRunner;
    private readonly List<IHook> _hooks;
    private readonly List<Step> _steps = new();

    /// <summary>
    /// The chronologically ordered list of steps taken in the current session.
    /// </summary>
    public IReadOnlyList<Step> Steps
    {
        get
        {
            lock (_steps)
            {
                return new List<Step>(_steps);
            }
        }
    }

    public Conversation(IConnection connection, ToolRunner toolRunner, List<IHook> hooks)
    {
        _connection = connection ?? throw new ArgumentNullException(nameof(connection));
        _toolRunner = toolRunner ?? throw new ArgumentNullException(nameof(toolRunner));
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
    }

    /// <summary>
    /// Submits a user message and returns a streamable ChatResponse handle.
    /// </summary>
    public async Task<ChatResponse> ChatAsync(string userInput, CancellationToken cancellationToken = default)
    {
        var inputEvent = new InputEvent
        {
            UserInput = userInput
        };

        // Execute PreTurn hooks
        foreach (var hook in _hooks)
        {
            if (hook is IPreTurnHook preTurn)
            {
                await preTurn.PreTurnAsync(inputEvent, cancellationToken);
            }
        }

        var response = new ChatResponse();

        // Run the turn listener loop in a background task
        _ = Task.Run(() => ProcessTurnLoopAsync(inputEvent, response, cancellationToken), cancellationToken);

        return response;
    }

    private async Task ProcessTurnLoopAsync(
        InputEvent initialInput,
        ChatResponse chatResponse,
        CancellationToken cancellationToken)
    {
        try
        {
            // Send user input to the harness
            await _connection.SendAsync(initialInput, cancellationToken);

            // Read events from the connection
            await foreach (var outputEvent in _connection.ReceiveEventsAsync(cancellationToken))
            {
                // Execute PostTurn hooks
                foreach (var hook in _hooks)
                {
                    if (hook is IPostTurnHook postTurn)
                    {
                        await postTurn.PostTurnAsync(outputEvent, cancellationToken);
                    }
                }

                if (outputEvent.EventCase == OutputEvent.EventOneofCase.StepUpdate)
                {
                    var update = outputEvent.StepUpdate;

                    var chunk = new StreamChunk(
                        TextDelta: update.TextDelta,
                        ThinkingDelta: update.ThinkingDelta,
                        StepUpdate: update,
                        RawEvent: outputEvent
                    );

                    chatResponse.AddChunk(chunk);
                    UpdateStepHistory(update);

                    if (update.State == StepUpdate.Types.State.Error)
                    {
                        break;
                    }
                }
                else if (outputEvent.EventCase == OutputEvent.EventOneofCase.ToolCall)
                {
                    var toolCall = outputEvent.ToolCall;

                    var chunk = new StreamChunk(
                        ToolCall: toolCall,
                        RawEvent: outputEvent
                    );
                    chatResponse.AddChunk(chunk);
                    AddToolCallToActiveStep(toolCall);

                    // Execute tool in the background and return result to the harness
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            // Execute PreTool hooks
                            bool allowed = true;
                            foreach (var hook in _hooks)
                            {
                                if (hook is IPreToolHook preTool)
                                {
                                    if (!await preTool.PreToolAsync(toolCall, cancellationToken))
                                    {
                                        allowed = false;
                                        break;
                                    }
                                }
                            }

                            ToolResponse response;
                            if (allowed)
                            {
                                var toolContext = new ToolContext { CancellationToken = cancellationToken };
                                response = await _toolRunner.ExecuteToolAsync(toolCall, toolContext);
                            }
                            else
                            {
                                response = new ToolResponse
                                {
                                    Id = toolCall.Id,
                                    ResponseJson = "{\"status\": \"error\", \"error\": \"Tool execution was blocked by safety policy or hook.\"}"
                                };
                            }

                            // Execute PostTool hooks
                            foreach (var hook in _hooks)
                            {
                                if (hook is IPostToolHook postTool)
                                {
                                    await postTool.PostToolAsync(toolCall, response, cancellationToken);
                                }
                            }

                            AddToolResponseToActiveStep(response);

                            var responseEvent = new InputEvent
                            {
                                ToolResponse = response
                            };
                            await _connection.SendAsync(responseEvent, cancellationToken);
                        }
                        catch (Exception ex)
                        {
                            var failureResponse = new ToolResponse
                            {
                                Id = toolCall.Id,
                                ResponseJson = $"{{\"status\": \"error\", \"error\": {JsonSerializer.Serialize(ex.Message)}}}"
                            };
                            AddToolResponseToActiveStep(failureResponse);

                            var responseEvent = new InputEvent
                            {
                                ToolResponse = failureResponse
                            };
                            await _connection.SendAsync(responseEvent, cancellationToken);
                        }
                    }, cancellationToken);
                }
                else if (outputEvent.EventCase == OutputEvent.EventOneofCase.TrajectoryStateUpdate)
                {
                    var stateUpdate = outputEvent.TrajectoryStateUpdate;
                    if (stateUpdate.State == TrajectoryStateUpdate.Types.State.Idle)
                    {
                        break;
                    }
                }
            }

            chatResponse.Complete();
        }
        catch (Exception ex)
        {
            chatResponse.Fail(ex);
        }
    }

    private void UpdateStepHistory(StepUpdate update)
    {
        lock (_steps)
        {
            int index = _steps.FindIndex(s => s.StepIndex == update.StepIndex);
            Step? existing = index >= 0 ? _steps[index] : null;

            string text = (existing?.Text ?? "") + (update.TextDelta ?? "");
            if (!string.IsNullOrEmpty(update.Text))
            {
                text = update.Text;
            }

            string thinking = (existing?.Thinking ?? "") + (update.ThinkingDelta ?? "");
            if (!string.IsNullOrEmpty(update.Thinking))
            {
                thinking = update.Thinking;
            }

            var updatedStep = new Step(
                StepIndex: update.StepIndex,
                State: update.State,
                Source: update.Source,
                Text: text,
                Thinking: thinking,
                ToolCalls: existing?.ToolCalls ?? new List<ToolCall>(),
                ToolResponses: existing?.ToolResponses ?? new List<ToolResponse>(),
                ErrorMessage: update.ErrorMessage ?? existing?.ErrorMessage ?? ""
            );

            if (index >= 0)
            {
                _steps[index] = updatedStep;
            }
            else
            {
                _steps.Add(updatedStep);
            }
        }
    }

    private void AddToolCallToActiveStep(ToolCall toolCall)
    {
        lock (_steps)
        {
            if (_steps.Count > 0)
            {
                var lastStep = _steps[^1];
                var toolCalls = lastStep.ToolCalls ?? new List<ToolCall>();
                toolCalls.Add(toolCall);
                _steps[^1] = lastStep with { ToolCalls = toolCalls };
            }
        }
    }

    private void AddToolResponseToActiveStep(ToolResponse toolResponse)
    {
        lock (_steps)
        {
            if (_steps.Count > 0)
            {
                var lastStep = _steps[^1];
                var toolResponses = lastStep.ToolResponses ?? new List<ToolResponse>();
                toolResponses.Add(toolResponse);
                _steps[^1] = lastStep with { ToolResponses = toolResponses };
            }
        }
    }
}
