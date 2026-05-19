using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Antigravity.Localharness;

namespace Antigravity.Sdk.Connections;

/// <summary>
/// Defines the transport-level interface for communicating with the Antigravity localharness.
/// </summary>
public interface IConnection : IAsyncDisposable
{
    /// <summary>
    /// Establishes the connection (e.g., launches the local process and connects via WebSocket).
    /// </summary>
    Task ConnectAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends an input event (e.g., user input or tool execution results) to the harness.
    /// </summary>
    Task SendAsync(InputEvent inputEvent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams all output events received from the harness in real-time.
    /// </summary>
    IAsyncEnumerable<OutputEvent> ReceiveEventsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Disconnects from the harness and cleans up resources.
    /// </summary>
    Task DisconnectAsync(CancellationToken cancellationToken = default);
}
