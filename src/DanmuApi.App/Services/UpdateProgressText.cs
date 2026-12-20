using DanmuApi.Core.ApplicationUpdates;

namespace DanmuApi.App.Services;

internal static class UpdateProgressText
{
    internal static string Duration(TimeSpan elapsed) => elapsed.TotalHours >= 1
        ? $"{(int)elapsed.TotalHours} 小时 {elapsed.Minutes} 分 {elapsed.Seconds} 秒"
        : elapsed.TotalMinutes >= 1 ? $"{(int)elapsed.TotalMinutes} 分 {elapsed.Seconds} 秒" : $"{Math.Max(0, (int)elapsed.TotalSeconds)} 秒";
}

/// <summary>Estimate from a bounded recent window. Idle transfers have no ETA.</summary>
internal sealed class UpdateDownloadMeter(TimeProvider clock)
{
    private readonly long _started = clock.GetTimestamp();
    private readonly Queue<(TimeSpan At, long Bytes)> _samples = new();
    private long _received, _total;
    private TimeSpan _lastData;
    internal double Percent => _total > 0 ? 100d * _received / _total : 0;

    internal void Observe(ApplicationUpdateProgress value)
    {
        if (value.TotalBytes <= 0 || value.BytesReceived < _received || value.BytesReceived > value.TotalBytes ||
            (_total != 0 && _total != value.TotalBytes)) throw new InvalidDataException("下载进度数量无效");
        var now = clock.GetElapsedTime(_started);
        if (_samples.Count == 0) _samples.Enqueue((TimeSpan.Zero, 0));
        if (value.BytesReceived > _received) _lastData = now;
        _received = value.BytesReceived; _total = value.TotalBytes;
        _samples.Enqueue((now, _received));
        while (_samples.Count > 64 || (_samples.Count > 2 && now - _samples.Peek().At > TimeSpan.FromSeconds(5))) _samples.Dequeue();
    }

    internal string Text()
    {
        var elapsed = clock.GetElapsedTime(_started);
        var text = $"正在下载 {_received / 1048576d:0.0} / {_total / 1048576d:0.0} MB · 已用 {UpdateProgressText.Duration(elapsed)}";
        if (_total > 0 && _received == _total) return text + " · 正在确认下载结果";
        if (elapsed - _lastData >= TimeSpan.FromSeconds(2)) return text + " · 等待数据…";
        if (_samples.Count < 2) return text + " · 正在测量速度…";
        var first = _samples.Peek();
        var seconds = (elapsed - first.At).TotalSeconds;
        var rate = seconds >= 1 ? (_received - first.Bytes) / seconds : 0;
        if (rate <= 0) return text + " · 正在测量速度…";
        var remaining = (_total - _received) / rate;
        var speed = rate >= 1048576 ? $"{rate / 1048576:0.0} MB/s" : $"{rate / 1024:0.0} KB/s";
        return text + $" · {speed}" + (remaining is > 0 and <= 86400 ? $" · 预计剩余约 {UpdateProgressText.Duration(TimeSpan.FromSeconds(Math.Ceiling(remaining)))}" : "");
    }
}
