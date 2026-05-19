using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Antigravity.Localharness;
using Google.Protobuf;

namespace Antigravity.Sdk.Connections;

/// <summary>
/// A robust connection adapter that launches a localharness process,
/// exchanges Protobuf configuration over standard I/O, and bridges
/// communication over a ClientWebSocket.
/// </summary>
public class LocalConnection : IConnection
{
    private readonly InputConfig _inputConfig;
    private readonly HarnessConfig _harnessConfig;
    private Process? _process;
    private ClientWebSocket? _webSocket;
    private CancellationTokenSource? _cts;
    private Channel<OutputEvent>? _eventChannel;
    private Task? _readTask;
    private Task? _errorTask;
    private bool _isDisposed;

    public LocalConnection(HarnessConfig harnessConfig, InputConfig? inputConfig = null)
    {
        _harnessConfig = harnessConfig ?? throw new ArgumentNullException(nameof(harnessConfig));
        _inputConfig = inputConfig ?? new InputConfig
        {
            StorageDirectory = "",
            Port = 0, // 0 tells the harness to bind to any free port
            BindAddress = "127.0.0.1"
        };
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        if (_process != null)
        {
            throw new InvalidOperationException("Already connected or connecting.");
        }

        _cts = new CancellationTokenSource();
        _eventChannel = Channel.CreateUnbounded<OutputEvent>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = false
        });

        // 1. Launch localharness process
        var startInfo = new ProcessStartInfo
        {
            FileName = "localharness",
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        try
        {
            _process = Process.Start(startInfo) ?? throw new InvalidOperationException("Failed to start 'localharness' process. Ensure it is installed and in your PATH.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to start localharness process. Verify that localharness is in the system PATH.", ex);
        }

        _errorTask = Task.Run(async () =>
        {
            try
            {
                using var reader = _process.StandardError;
                string? line;
                while (!_cts.Token.IsCancellationRequested && (line = await reader.ReadLineAsync(_cts.Token)) != null)
                {
                    Console.Error.WriteLine($"[localharness stderr] {line}");
                }
            }
            catch (Exception)
            {
                // Suppress background errors on shutdown
            }
        });

        // 3. Write length-prefixed InputConfig to standard input
        try
        {
            byte[] serializedConfig = _inputConfig.ToByteArray();
            byte[] lenBytes = BitConverter.GetBytes((uint)serializedConfig.Length);
            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(lenBytes);
            }

            var stdin = _process.StandardInput.BaseStream;
            await stdin.WriteAsync(lenBytes, cancellationToken);
            await stdin.WriteAsync(serializedConfig, cancellationToken);
            await stdin.FlushAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to write InputConfig to localharness process standard input.", ex);
        }

        // 4. Read length-prefixed OutputConfig from standard output
        OutputConfig outputConfig;
        try
        {
            var stdout = _process.StandardOutput.BaseStream;
            byte[] lenBytes = new byte[4];
            int read = 0;
            while (read < 4)
            {
                int r = await stdout.ReadAsync(lenBytes.AsMemory(read, 4 - read), cancellationToken);
                if (r <= 0)
                {
                    throw new InvalidOperationException("localharness stdout closed prematurely before OutputConfig size header could be read.");
                }
                read += r;
            }

            if (!BitConverter.IsLittleEndian)
            {
                Array.Reverse(lenBytes);
            }
            uint bodyLen = BitConverter.ToUInt32(lenBytes, 0);

            byte[] bodyBytes = new byte[bodyLen];
            read = 0;
            while (read < bodyLen)
            {
                int r = await stdout.ReadAsync(bodyBytes.AsMemory(read, (int)bodyLen - read), cancellationToken);
                if (r <= 0)
                {
                    throw new InvalidOperationException("localharness stdout closed prematurely before OutputConfig body could be read.");
                }
                read += r;
            }

            outputConfig = OutputConfig.Parser.ParseFrom(bodyBytes);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to read and parse OutputConfig from localharness process standard output.", ex);
        }

        // 5. Connect WebSocket to the harness
        _webSocket = new ClientWebSocket();
        _webSocket.Options.SetRequestHeader("x-goog-api-key", outputConfig.ApiKey);
        var uri = new Uri($"ws://{_inputConfig.BindAddress}:{outputConfig.Port}/");

        try
        {
            await _webSocket.ConnectAsync(uri, cancellationToken);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Failed to connect ClientWebSocket to localharness at {uri}.", ex);
        }

        // 6. Send InitializeConversationEvent
        try
        {
            var initEvent = new InitializeConversationEvent { Config = _harnessConfig };
            string initJson = JsonFormatter.Default.Format(initEvent);
            byte[] initBytes = Encoding.UTF8.GetBytes(initJson);
            await _webSocket.SendAsync(new ArraySegment<byte>(initBytes), WebSocketMessageType.Text, true, cancellationToken);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("Failed to send InitializeConversationEvent over WebSocket.", ex);
        }

        // 7. Start background WebSocket read loop
        _readTask = Task.Run(() => ReadWebSocketLoopAsync(_cts.Token));
    }

    public async Task SendAsync(InputEvent inputEvent, CancellationToken cancellationToken = default)
    {
        if (_webSocket == null || _webSocket.State != WebSocketState.Open)
        {
            throw new InvalidOperationException("Cannot send. WebSocket is not open.");
        }

        string jsonText = JsonFormatter.Default.Format(inputEvent);
        byte[] bytes = Encoding.UTF8.GetBytes(jsonText);
        await _webSocket.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, cancellationToken);
    }

    public IAsyncEnumerable<OutputEvent> ReceiveEventsAsync(CancellationToken cancellationToken = default)
    {
        if (_eventChannel == null)
        {
            throw new InvalidOperationException("Cannot receive events before ConnectAsync has been successfully called.");
        }
        return _eventChannel.Reader.ReadAllAsync(cancellationToken);
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_cts != null)
        {
            await _cts.CancelAsync();
        }

        if (_webSocket != null)
        {
            try
            {
                if (_webSocket.State == WebSocketState.Open || _webSocket.State == WebSocketState.CloseReceived)
                {
                    await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Disconnecting", cancellationToken);
                }
            }
            catch
            {
                // Suppress shutdown exception
            }
            _webSocket.Dispose();
            _webSocket = null;
        }

        if (_readTask != null)
        {
            try { await _readTask; } catch { }
            _readTask = null;
        }

        if (_errorTask != null)
        {
            try { await _errorTask; } catch { }
            _errorTask = null;
        }

        if (_process != null)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill();
                    await _process.WaitForExitAsync(cancellationToken);
                }
            }
            catch
            {
                // Suppress process termination exceptions
            }
            _process.Dispose();
            _process = null;
        }

        _eventChannel?.Writer.TryComplete();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task ReadWebSocketLoopAsync(CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var jsonBuffer = new StringBuilder();

        try
        {
            while (!cancellationToken.IsCancellationRequested && _webSocket != null && _webSocket.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result;
                do
                {
                    result = await _webSocket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        await _webSocket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing acknowledge", cancellationToken);
                        break;
                    }
                    string chunk = Encoding.UTF8.GetString(buffer, 0, result.Count);
                    jsonBuffer.Append(chunk);
                } while (!result.EndOfMessage && !cancellationToken.IsCancellationRequested);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                string jsonText = jsonBuffer.ToString();
                jsonBuffer.Clear();

                if (!string.IsNullOrEmpty(jsonText) && _eventChannel != null)
                {
                    try
                    {
                        var outputEvent = JsonParser.Default.Parse<OutputEvent>(jsonText);
                        await _eventChannel.Writer.WriteAsync(outputEvent, cancellationToken);
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"[LocalConnection] Failed to parse output event JSON: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean exit
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[LocalConnection] Exception in read loop: {ex.Message}");
        }
        finally
        {
            _eventChannel?.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_isDisposed)
        {
            await DisconnectAsync();
            GC.SuppressFinalize(this);
            _isDisposed = true;
        }
    }
}
