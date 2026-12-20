using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using DanmuApi.App.Services;
using DanmuApi.App.ViewModels;

namespace DanmuApi.Tests;

public sealed class ApplicationUpdateProgressTests
{
    [Fact]
    public void DownloadEtaUsesMeasuredDataAndDisappearsWhileStalledOrComplete()
    {
        var clock = new ManualClock();
        var meter = new UpdateDownloadMeter(clock);
        meter.Observe(new(0, 10 * 1048576));
        Assert.DoesNotContain("预计", meter.Text());
        clock.Advance(TimeSpan.FromSeconds(1));
        meter.Observe(new(1048576, 10 * 1048576));
        Assert.Equal(10, meter.Percent);
        Assert.Contains("1.0 MB/s", meter.Text());
        Assert.Contains("预计剩余约 9 秒", meter.Text());
        clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Contains("等待数据", meter.Text());
        Assert.DoesNotContain("预计", meter.Text());
        meter.Observe(new(10 * 1048576, 10 * 1048576));
        Assert.Equal(100, meter.Percent);
        Assert.Contains("确认下载结果", meter.Text());
        Assert.DoesNotContain("预计", meter.Text());
    }

    [Fact]
    public void DownloadRejectsRegressingCountsAndChangingTotals()
    {
        var meter = new UpdateDownloadMeter(new ManualClock());
        Assert.Throws<InvalidDataException>(() => meter.Observe(new(1, 0)));
        meter.Observe(new(10, 100));
        Assert.Throws<InvalidDataException>(() => meter.Observe(new(9, 100)));
        Assert.Throws<InvalidDataException>(() => meter.Observe(new(11, 101)));
        Assert.Throws<InvalidDataException>(() => meter.Observe(new(101, 100)));
    }

    [AvaloniaFact]
    public void ProducerFloodKeepsLatestSnapshotAndNeverAppliesAfterDispose()
    {
        var applied = new List<int>();
        using var progress = new LatestUiProgress<int>(applied.Add);
        // Hold the dispatcher until the producer has finished; asynchronous waiting would
        // legitimately allow the first frame to render an intermediate snapshot.
        Task.Run(() => { for (var i = 0; i < 10000; i++) progress.Report(i); }).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { 9999 }, applied);
        progress.Report(10000);
        progress.Dispose();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { 9999 }, applied);
    }

    [AvaloniaFact]
    public async Task RealTimerDeliversFinalSnapshotWithoutMoreProducerCallbacks()
    {
        var applied = new List<int>();
        using var progress = new LatestUiProgress<int>(applied.Add);
        progress.Report(1);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(1, applied[^1]);
        progress.Report(2);
        for (var attempt = 0; attempt < 40 && applied[^1] != 2; attempt++)
        {
            await Task.Delay(50);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal(2, applied[^1]);
    }

    [AvaloniaFact]
    public async Task PausedProgressDropsLateProducerReportsAndResumesForRecovery()
    {
        var applied = new List<int>();
        using var progress = new LatestUiProgress<int>(applied.Add);
        progress.Report(1);
        progress.Reset();
        await Task.Run(() => progress.Report(2));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(applied);
        progress.Resume();
        progress.Report(3);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(new[] { 3 }, applied);
    }

    [AvaloniaFact]
    public void PhaseChangeFlushesImmediatelyButLateProgressCannotOverwriteOutcome()
    {
        var clock = new ManualClock();
        var vm = new ApplicationUpdateWindowViewModel("unused", () => new(0, ""), () => new(0, ""), () => new(0, ""), clock);
        try
        {
            vm.Report(new("比较", "校验中", 0, 10));
            Dispatcher.UIThread.RunJobs();
            clock.Advance(TimeSpan.FromSeconds(3));
            vm.Report(new("比较", "校验中", 6, 10));
            // Flush through the same bounded timer path, without a wall-clock sleep.
            vm.FlushProgress();
            Assert.Equal(60, vm.ProgressPercent);
            Assert.Contains("3 秒", vm.ElapsedText);
            Assert.Contains("2.0 文件/秒", vm.ElapsedText);
            vm.Report(new("验证启动", "正在等待新版本回执"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("验证启动", vm.Title);
            Assert.True(vm.IsIndeterminate);
            Assert.DoesNotContain("文件/秒", vm.ElapsedText);
            vm.Report(new("过时进度", "不应覆盖完成结果", 10, 10));
            vm.Finish(new(0, "新版本已确认启动"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("软件更新完成", vm.Title);
            Assert.False(vm.ShowProgress);
            vm.Report(new("迟到", "迟到"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("软件更新完成", vm.Title);
        }
        finally { vm.StopProgressUpdates(); }
    }

    [AvaloniaFact]
    public void PendingProgressCannotOverwriteConfirmationOrCancellation()
    {
        var vm = new ApplicationUpdateWindowViewModel("unused");
        try
        {
            vm.Report(new("准备中", "准备中"));
            vm.BeginConfirmation(new("1.0.0", "1.0.1", "target", "portable", false), new());
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.AwaitingConfirmation);
            Assert.Equal("确认更新免安装版", vm.Title);
            vm.Finish(new(2, "用户取消"));
            vm.Report(new("迟到", "迟到"));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("更新已取消", vm.Title);
        }
        finally { vm.StopProgressUpdates(); }
    }

    [Fact]
    public async Task HelperCopyRunsOffCallerAndCancellationPreventsLaunchingPartialPayload()
    {
        using var directory = new TemporaryDirectory();
        var source = Path.Combine(directory.Path, "source");
        var target = Path.Combine(directory.Path, "target");
        Directory.CreateDirectory(source); Directory.CreateDirectory(target);
        var app = Path.Combine(source, "DanmuApi.App.exe");
        File.WriteAllText(app, "fixture-app");
        foreach (var name in ApplicationUpdateHelperPayload.NativeLibraries) File.WriteAllText(Path.Combine(source, name), name);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cancellation = new CancellationTokenSource();
        var progress = new BlockingProgress(entered, release);
        var task = ApplicationUpdateHelperPayload.CopyAsync(app, target, progress, cancellation.Token);
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.False(task.IsCompleted); // The caller regained control while the worker is blocked.
            cancellation.Cancel();
        }
        finally { release.Set(); }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(File.Exists(Path.Combine(target, "helper.ready")));
        Assert.All(ApplicationUpdateHelperPayload.NativeLibraries, name => Assert.False(File.Exists(Path.Combine(target, name))));
    }

    [Fact]
    public void TimingsAreIndependentDiagnosticsAndContainOnlyStageMeasurements()
    {
        using var directory = new TemporaryDirectory();
        using (var timing = new ApplicationUpdateTiming(directory.Path))
        {
            timing.Stage("verify-package");
            timing.Stage("compare-and-stage");
        }
        var lines = File.ReadAllLines(Path.Combine(directory.Path, "update-timing.log"));
        Assert.Equal(2, lines.Length);
        Assert.Contains("stage=verify-package elapsedMs=", lines[0]);
        Assert.Contains("stage=compare-and-stage elapsedMs=", lines[1]);
        Assert.All(lines, line => Assert.Contains("totalMs=", line));
        Assert.False(File.Exists(Path.Combine(directory.Path, "installer.status")));
        Assert.False(File.Exists(Path.Combine(directory.Path, "startup.ok")));
    }

    private sealed class BlockingProgress(ManualResetEventSlim entered, ManualResetEventSlim release) : IProgress<string>
    {
        public void Report(string value)
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Test worker was not released");
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(TimeSpan value) => _ticks += value.Ticks;
    }
}
