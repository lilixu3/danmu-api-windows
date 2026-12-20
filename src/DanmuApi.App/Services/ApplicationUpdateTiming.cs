using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace DanmuApi.App.Services;

/// <summary>Local diagnostics only; never part of the installer handshake or a success receipt.</summary>
internal sealed class ApplicationUpdateTiming(string directory, string fileName = "update-timing.log") : IDisposable
{
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _stageStarted;
    private string? _stage;

    internal void Stage(string stage)
    {
        FinishStage();
        _stage = stage; _stageStarted = Stopwatch.GetTimestamp();
    }

    private void FinishStage()
    {
        if (_stage is null) return;
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTimeOffset.Now:o} stage={_stage} elapsedMs={Stopwatch.GetElapsedTime(_stageStarted).TotalMilliseconds:0.0} totalMs={Stopwatch.GetElapsedTime(_started).TotalMilliseconds:0.0}{Environment.NewLine}");
        try { File.AppendAllText(Path.Combine(directory, fileName), line, new UTF8Encoding(false)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Diagnostics failure must be observable, but cannot change a transaction's outcome.
            Console.Error.WriteLine($"更新计时日志写入失败：{error.GetType().Name} (0x{error.HResult:X8})");
        }
        _stage = null;
    }

    public void Dispose() => FinishStage();
}
