using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Antigravity.Localharness;

namespace Antigravity.Sdk.Conversation;

/// <summary>
/// Represents a multi-cursor streaming response from the agent.
/// Supports multiple concurrent readers starting from the beginning.
/// </summary>
public class ChatResponse : IAsyncEnumerable<StreamChunk>
{
    private readonly List<StreamChunk> _history = new();
    private readonly List<Channel<StreamChunk>> _subscribers = new();
    private readonly object _lock = new();
    private bool _isCompleted;
    private Exception? _exception;

    /// <summary>
    /// Streams the incremental text content (e.g., standard model response).
    /// </summary>
    public IAsyncEnumerable<string> Text => GetTextStream();

    /// <summary>
    /// Streams the incremental thinking/reasoning process from the model.
    /// </summary>
    public IAsyncEnumerable<string> Thoughts => GetThoughtsStream();

    /// <summary>
    /// Streams tool execution calls triggered by the model.
    /// </summary>
    public IAsyncEnumerable<ToolCall> ToolCalls => GetToolCallsStream();

    public void AddChunk(StreamChunk chunk)
    {
        lock (_lock)
        {
            if (_isCompleted) return;
            _history.Add(chunk);
            foreach (var sub in _subscribers)
            {
                sub.Writer.TryWrite(chunk);
            }
        }
    }

    public void Complete()
    {
        lock (_lock)
        {
            if (_isCompleted) return;
            _isCompleted = true;
            foreach (var sub in _subscribers)
            {
                sub.Writer.TryComplete();
            }
        }
    }

    public void Fail(Exception ex)
    {
        lock (_lock)
        {
            if (_isCompleted) return;
            _isCompleted = true;
            _exception = ex;
            foreach (var sub in _subscribers)
            {
                sub.Writer.TryComplete(ex);
            }
        }
    }

    public IAsyncEnumerator<StreamChunk> GetAsyncEnumerator(CancellationToken cancellationToken = default)
    {
        Channel<StreamChunk> channel;
        List<StreamChunk> preExisting;

        lock (_lock)
        {
            if (_exception != null)
            {
                throw _exception;
            }

            preExisting = new List<StreamChunk>(_history);
            if (_isCompleted)
            {
                return GetPreExistingEnumerator(preExisting);
            }

            channel = Channel.CreateUnbounded<StreamChunk>(new UnboundedChannelOptions
            {
                SingleWriter = true,
                SingleReader = true
            });
            _subscribers.Add(channel);
        }

        return new SubscriberEnumerator(this, preExisting, channel, cancellationToken);
    }

    private static async IAsyncEnumerator<StreamChunk> GetPreExistingEnumerator(List<StreamChunk> items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
    }

    private async IAsyncEnumerable<string> GetTextStream()
    {
        await foreach (var chunk in this)
        {
            if (chunk.TextDelta != null)
            {
                yield return chunk.TextDelta;
            }
        }
    }

    private async IAsyncEnumerable<string> GetThoughtsStream()
    {
        await foreach (var chunk in this)
        {
            if (chunk.ThinkingDelta != null)
            {
                yield return chunk.ThinkingDelta;
            }
        }
    }

    private async IAsyncEnumerable<ToolCall> GetToolCallsStream()
    {
        await foreach (var chunk in this)
        {
            if (chunk.ToolCall != null)
            {
                yield return chunk.ToolCall;
            }
        }
    }

    private class SubscriberEnumerator : IAsyncEnumerator<StreamChunk>
    {
        private readonly ChatResponse _parent;
        private readonly List<StreamChunk> _preExisting;
        private readonly Channel<StreamChunk> _channel;
        private readonly CancellationToken _cancellationToken;
        private int _index = -1;
        private StreamChunk? _current;
        private bool _disposed;

        public SubscriberEnumerator(
            ChatResponse parent,
            List<StreamChunk> preExisting,
            Channel<StreamChunk> channel,
            CancellationToken cancellationToken)
        {
            _parent = parent;
            _preExisting = preExisting;
            _channel = channel;
            _cancellationToken = cancellationToken;
        }

        public StreamChunk Current => _current ?? throw new InvalidOperationException("Call MoveNextAsync first.");

        public async ValueTask<bool> MoveNextAsync()
        {
            if (_disposed) return false;
            _cancellationToken.ThrowIfCancellationRequested();

            // 1. Replay pre-existing history chunks
            if (_index + 1 < _preExisting.Count)
            {
                _index++;
                _current = _preExisting[_index];
                return true;
            }

            // 2. Consume from the live subscription channel
            if (await _channel.Reader.WaitToReadAsync(_cancellationToken))
            {
                if (_channel.Reader.TryRead(out var item))
                {
                    _current = item;
                    return true;
                }
            }

            return false;
        }

        public ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                lock (_parent._lock)
                {
                    _parent._subscribers.Remove(_channel);
                }
                _disposed = true;
            }
            return ValueTask.CompletedTask;
        }
    }
}
