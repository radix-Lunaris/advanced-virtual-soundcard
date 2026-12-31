namespace Auralis.Core;

/// <summary>Serial control-thread work queue. Bursts replace the pending value without interrupting an in-flight transition.</summary>
public sealed class CoalescingAsyncQueue<T>(Func<T, Task> apply, Action<Exception> failed, TimeSpan delay)
{
    private readonly object _gate = new();
    private T? _pending;
    private bool _hasPending, _accepting = true;
    private TaskCompletionSource? _completion;

    public bool IsRunning { get { lock (_gate) return _completion is not null; } }

    /// <summary>Call from the owning control context. That context is retained across awaits.</summary>
    public Task Enqueue(T value)
    {
        lock (_gate)
        {
            if (!_accepting) return _completion?.Task ?? Task.CompletedTask;
            _pending = value; _hasPending = true;
            if (_completion is null)
            {
                _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = RunAsync(_completion);
            }
            return _completion.Task;
        }
    }

    public Task DrainAsync() { lock (_gate) return _completion?.Task ?? Task.CompletedTask; }

    /// <summary>Discard work that has not begun and await the active operation before releasing its resources.</summary>
    public Task CompleteAsync()
    {
        lock (_gate) { _accepting = false; _hasPending = false; _pending = default; return _completion?.Task ?? Task.CompletedTask; }
    }

    private async Task RunAsync(TaskCompletionSource completion)
    {
        // Always yield before reading a pending value, including a zero-delay queue.
        await Task.Yield();
        while (true)
        {
            if (delay > TimeSpan.Zero) await Task.Delay(delay);
            T value;
            lock (_gate)
            {
                if (!_hasPending)
                {
                    _completion = null; completion.TrySetResult(); return;
                }
                value = _pending!; _pending = default; _hasPending = false;
            }
            try { await apply(value); }
            catch (Exception error)
            {
                // One rejected setting cannot strand later valid settings or shutdown.
                try { failed(error); } catch { }
            }
        }
    }
}
