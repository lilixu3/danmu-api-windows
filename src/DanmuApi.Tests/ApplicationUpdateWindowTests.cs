using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DanmuApi.App.Services;
using DanmuApi.App.ViewModels;
using DanmuApi.App.Views;

namespace DanmuApi.Tests;

public sealed class ApplicationUpdateWindowTests
{
    [AvaloniaTheory]
    [InlineData(false, "confirm")]
    [InlineData(true, "confirm")]
    [InlineData(false, "progress")]
    [InlineData(true, "progress")]
    [InlineData(false, "failure")]
    [InlineData(true, "failure")]
    public void StandaloneWindowSupportsConfirmationProgressAndRecovery(bool dark, string state)
    {
        var vm = new ApplicationUpdateWindowViewModel(@"C:\updates\task",
            () => new(0, "原应用已打开", Title: "原版本已打开", Summary: "原应用启动已确认"),
            () => new(1, "恢复失败", CanRecover: true, Title: "恢复需要处理"),
            () => new(0, "安装器已打开", Title: "安装器已打开", Summary: "请在向导中继续"));
        if (state == "confirm") vm.BeginConfirmation(new("0.5.36", "0.5.37", @"D:\应用程序\弹幕 API", "portable", false), new());
        else if (state == "progress") vm.ApplyProgress(new("替换程序文件", "正在原目录应用更新，请等待此阶段结束。", 3, 5));
        else vm.Finish(new(1, "新版本启动未确认，恢复材料已保留。请先退出应用，再恢复旧版本文件。", CanRecover: true));
        var window = new ApplicationUpdateWindow { DataContext = vm, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        var closing = 0;
        vm.CloseWindow = _ => closing++;
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(window.Bounds.Width >= 520);
            Assert.Contains(window.GetVisualDescendants().OfType<Avalonia.Controls.TextBlock>(), text => text.Text == vm.Title);
            if (state == "progress")
            {
                window.Close();
                Assert.Equal(0, closing);
                Assert.True(window.IsVisible);
            }
            var target = Environment.GetEnvironmentVariable("DANMU_TEST_RENDER_DIRECTORY");
            if (!string.IsNullOrEmpty(target))
            {
                Directory.CreateDirectory(target);
                using var bitmap = new RenderTargetBitmap(new PixelSize(620, 450)); bitmap.Render(window);
                bitmap.Save(Path.Combine(target, $"update-window-{state}-{(dark ? "dark" : "light")}.png"));
            }
        }
        finally
        {
            window.DataContext = null;
            window.Close();
        }
    }

    [Fact]
    public void MutationLockRejectsReopenedApplicationAndHoldsBothContracts()
    {
        using var directory = new TemporaryDirectory();
        var paths = new DanmuApi.Platform.AppPaths(directory.Path, Path.Combine(directory.Path, "settings"));
        var target = Path.Combine(directory.Path, "DanmuApi.App.exe");
        using (var application = new DanmuApi.Platform.AppInstanceLock(paths))
        {
            Assert.True(application.TryAcquire());
            Assert.Throws<IOException>(() => ApplicationUpdateHelper.AcquireUpdateMutationLock(paths, target));
        }
        using (var update = ApplicationUpdateHelper.AcquireUpdateMutationLock(paths, target))
        using (var application = new DanmuApi.Platform.AppInstanceLock(paths)) Assert.False(application.TryAcquire());
        using var resumed = new DanmuApi.Platform.AppInstanceLock(paths);
        Assert.True(resumed.TryAcquire());
    }

    [Fact]
    public void LegacyApplicationLockPreventsMutationAndFailedAcquisitionReleasesModernLock()
    {
        using var directory = new TemporaryDirectory();
        var paths = new DanmuApi.Platform.AppPaths(directory.Path, Path.Combine(directory.Path, "settings"));
        Directory.CreateDirectory(paths.SettingsDirectory);
        using var legacy = new FileStream(Path.Combine(paths.SettingsDirectory, "app.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        legacy.Lock(0, long.MaxValue);
        var error = Assert.Throws<IOException>(() => ApplicationUpdateHelper.AcquireUpdateMutationLock(paths,
            Path.Combine(directory.Path, "DanmuApi.App.exe")));
        Assert.Contains("实例锁不可用", error.Message);
        using (var modern = new FileStream(paths.InstanceLockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.True(modern.CanWrite);
        legacy.Unlock(0, long.MaxValue);
        using (var update = ApplicationUpdateHelper.AcquireUpdateMutationLock(paths,
            Path.Combine(directory.Path, "DanmuApi.App.exe")))
            Assert.Throws<IOException>(() => legacy.Lock(0, long.MaxValue));
        legacy.Lock(0, long.MaxValue);
        legacy.Unlock(0, long.MaxValue);
    }

    [Fact]
    public void RunningTargetWithoutAnInstanceLockStillPreventsMutationAndReleasesBothLocks()
    {
        using var directory = new TemporaryDirectory();
        var paths = new DanmuApi.Platform.AppPaths(directory.Path, Path.Combine(directory.Path, "settings"));
        var target = Path.Combine(directory.Path, "DanmuApi.App.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), target);
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target, "/d /q /k")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        }) ?? throw new InvalidOperationException("Target probe did not start");
        try
        {
            Assert.False(process.WaitForExit(100));
            var error = Assert.Throws<IOException>(() =>
            {
                using var unexpected = ApplicationUpdateHelper.AcquireUpdateMutationLock(paths, target);
            });
            Assert.Contains("目标应用仍在运行", error.Message);
            using var resumed = new DanmuApi.Platform.AppInstanceLock(paths);
            Assert.True(resumed.TryAcquire());
        }
        finally
        {
            if (!process.HasExited) { process.StandardInput.WriteLine("exit"); process.StandardInput.Close(); }
            if (!process.WaitForExit(5_000)) { process.Kill(); process.WaitForExit(); }
        }
    }}
