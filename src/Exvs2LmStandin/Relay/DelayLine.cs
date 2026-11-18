using System.Threading.Channels;

namespace Exvs2LmStandin.Relay;

/// <summary>
/// Test aid: delays actions by a fixed time (plus optional random jitter) while keeping their
/// order, like one direction of a slow internet path. Delay 0 runs actions immediately in order.
/// </summary>
public sealed class DelayLine : IAsyncDisposable
{
    private readonly Channel<(long Due, Func<Task> Action)> _queue = Channel.CreateUnbounded<(long, Func<Task>)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Task _pump;
    private readonly Random _rng = new();
    private readonly object _lock = new();
    private long _lastDue;
    private readonly Action<Exception>? _onError;

    public int DelayMs { get; }
    public int JitterMs { get; }

    public DelayLine(int delayMs, int jitterMs = 0, Action<Exception>? onError = null)
    {
        DelayMs = Math.Max(0, delayMs);
        JitterMs = Math.Max(0, jitterMs);
        _onError = onError;
        _pump = Task.Run(PumpAsync);
    }

    public void Post(Func<Task> action)
    {
        long due;
        lock (_lock)
        {
            var d = DelayMs + (JitterMs > 0 ? _rng.Next(JitterMs + 1) : 0);
            due = Math.Max(_lastDue, Environment.TickCount64 + d);
            _lastDue = due;
        }
        _queue.Writer.TryWrite((due, action));
    }

    private async Task PumpAsync()
    {
        await foreach (var (due, action) in _queue.Reader.ReadAllAsync())
        {
            var wait = due - Environment.TickCount64;
            if (wait > 0) await Task.Delay((int)wait);
            try { await action(); } catch (Exception ex) { _onError?.Invoke(ex); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        try { await _pump.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
    }
}
