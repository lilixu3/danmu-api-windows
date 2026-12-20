using Avalonia.Threading;

namespace DanmuApi.App.Services;

/// <summary>Keep one pending snapshot, regardless of producer frequency. All callbacks run on the UI thread.</summary>
internal sealed class LatestUiProgress<T>(Action<T> apply, Func<T, string>? phase = null, Action? tick = null) : IProgress<T>, IDisposable
{
    private readonly object _sync = new();
    private T? _latest;
    private bool _pending, _posted, _started, _paused, _disposed;
    private string? _phase;
    private DispatcherTimer? _timer;

    public void Report(T value)
    {
        lock (_sync)
        {
            if (_disposed || _paused) return;
            _latest = value; _pending = true;
            var key = phase?.Invoke(value);
            var immediate = !_started || key != _phase;
            _phase = key;
            if (!immediate || _posted) return;
            _posted = true;
        }
        Dispatcher.UIThread.Post(Flush);
    }

    internal void Flush()
    {
        T? value;
        bool pending;
        lock (_sync)
        {
            if (_disposed || _paused || (!_pending && !_started)) return;
            _posted = false;
            _started = true;
            pending = _pending; value = _latest; _pending = false;
        }
        if (_timer is null)
        {
            _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _timer.Tick += (_, _) => Flush();
            _timer.Start();
        }
        if (pending) apply(value!);
        tick?.Invoke();
    }

    internal void Reset()
    {
        lock (_sync) { _paused = true; _pending = false; _posted = false; _latest = default; _phase = null; _started = false; }
        _timer?.Stop(); _timer = null;
    }

    internal void Resume() { lock (_sync) _paused = false; }

    public void Dispose()
    {
        lock (_sync) { _disposed = true; _pending = false; _latest = default; }
        _timer?.Stop(); _timer = null;
    }
}
