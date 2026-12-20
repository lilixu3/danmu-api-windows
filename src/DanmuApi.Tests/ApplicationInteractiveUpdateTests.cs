using DanmuApi.App.Services;
using DanmuApi.App.ViewModels;

namespace DanmuApi.Tests;

public sealed class ApplicationInteractiveUpdateTests
{
    [Theory]
    [InlineData(null)] [InlineData("")] [InlineData("弹幕API Setup")] [InlineData("Setup")]
    public void HistoricalInstallerWithoutCapabilityKeepsLegacyProtocol(string? description) =>
        Assert.False(ApplicationUpdateHelper.SupportsInteractiveInstaller(description));

    [Fact]
    public void AuthenticatedCapabilitySelectsInteractiveProtocol() =>
        Assert.True(ApplicationUpdateHelper.SupportsInteractiveInstaller(ApplicationUpdateHelper.InteractiveInstallerDescription));

    [Fact]
    public void InnoVersionDescriptionAcceptsOnlyNativeAsciiSpacePadding() =>
        Assert.True(ApplicationUpdateHelper.SupportsInteractiveInstaller(ApplicationUpdateHelper.InteractiveInstallerDescription + new string(' ', 27)));

    [Theory]
    [InlineData("DanmuApi.Setup.InteractiveUpdate.2")]
    [InlineData("DanmuApi.Setup.InteractiveUpdate.")]
    [InlineData("DanmuApi.Setup.InteractiveUpdate.1 extra")]
    public void UnknownInstallerProtocolIsAnExplicitFailure(string description) =>
        Assert.Throws<IOException>(() => ApplicationUpdateHelper.SupportsInteractiveInstaller(description));

    [Fact]
    public void PostExitInstallerUsesVisibleProtocolWithoutDeadParent()
    {
        var job = new ApplicationUpdateJob(123, 456, @"D:\Apps\弹幕 API", "setup.exe", "installer", "0.5.37");
        var start = ApplicationUpdateHelper.CreateInteractiveInstallerStartInfo(@"C:\updates\setup.exe", job, @"C:\updates\task");
        Assert.True(start.UseShellExecute);
        Assert.Empty(start.Verb);
        Assert.Contains("/UPDATEUI=1 /NORESTART", start.Arguments);
        Assert.Contains("/DIR=\"D:\\Apps\\弹幕 API\"", start.Arguments);
        Assert.Contains("/UPDATESTATUS=\"C:\\updates\\task\\installer.status\"", start.Arguments);
        Assert.DoesNotContain("/UPDATEPARENT", start.Arguments);
        Assert.DoesNotContain("/UPDATEREADY", start.Arguments);
        Assert.DoesNotContain("/SILENT", start.Arguments);
        Assert.DoesNotContain("/VERYSILENT", start.Arguments);
        Assert.DoesNotContain("/SUPPRESSMSGBOXES", start.Arguments);
    }

    [Theory]
    [InlineData(2, "ready", true)] [InlineData(2, "prepared", true)]
    [InlineData(2, "installing", false)] [InlineData(2, "installed", false)]
    [InlineData(2, "not-started", false)] [InlineData(0, "ready", false)]
    [InlineData(3010, "ready", false)] [InlineData(7, "ready", false)]
    public void OnlyPreCopyUserCancellationOffersOriginalVersion(int exitCode, string state, bool expected) =>
        Assert.Equal(expected, ApplicationUpdateHelper.InstallerWasCancelledBeforeCopy(exitCode, state));

    [Fact]
    public async Task ConfirmationWaitsForAnswerAndCloseMeansCancel()
    {
        var vm = CreateViewModel();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.BeginConfirmation(new("0.5.36", "0.5.37", @"D:\Apps\DanmuApi", "portable", false), answer);
        Assert.False(answer.Task.IsCompleted);
        Assert.True(vm.AwaitingConfirmation);
        Assert.True(vm.CanClose);
        Assert.Equal("开始更新", vm.PrimaryText);
        Assert.False(vm.ShowProgress);
        vm.RequestClose();
        Assert.False(await answer.Task);
        Assert.False(vm.CanClose);
        Assert.False(vm.CanPrimary);
    }

    [Fact]
    public async Task InstallerConfirmationNeedsExplicitApproval()
    {
        var vm = CreateViewModel();
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.BeginConfirmation(new("0.5.36", "0.5.37", @"D:\Apps\DanmuApi", "installer", false), answer);
        Assert.Equal("打开安装向导", vm.PrimaryText);
        await vm.PrimaryCommand.ExecuteAsync(null);
        Assert.True(await answer.Task);
        Assert.False(vm.CanClose);
    }

    [Fact]
    public void PhaseCountCannotClaimStartupSuccessOrAllowClosing()
    {
        var vm = CreateViewModel();
        vm.ApplyProgress(new("替换程序文件", "正在替换", 1, 1));
        Assert.Equal(100, vm.ProgressPercent);
        Assert.False(vm.IsIndeterminate);
        Assert.False(vm.CanClose);
        Assert.False(vm.CanPrimary);
        Assert.DoesNotContain("完成", vm.Title);
        vm.Finish(new(0, "新版本已启动"));
        Assert.True(vm.CanClose);
        Assert.True(vm.CanPrimary);
        Assert.Equal("软件更新完成", vm.Title);
    }

    [Fact]
    public void FailureActionsComeFromWorkerEvidence()
    {
        var vm = CreateViewModel();
        vm.Finish(new(1, "安装文件已改变", CanRunInstaller: true));
        Assert.False(vm.CanRecover);
        Assert.Equal("完成", vm.PrimaryText);
        Assert.True(vm.CanRunInstaller);
        vm.Finish(new(2, "未改变原文件", CanReopenOriginal: true));
        Assert.Equal("重新打开原版本", vm.PrimaryText);
        Assert.False(vm.CanRunInstaller);
    }

    [Theory]
    [InlineData("portable", true)] [InlineData("installer", true)]
    public void CancellationBeforeAnyPortableTransactionLeavesOriginalFilesAvailable(string kind, bool expected)
    {
        using var root = new TemporaryDirectory();
        var job = new ApplicationUpdateJob(123, 456, Path.Combine(root.Path, "app"), "update", kind, "0.5.37");
        Assert.Equal(expected, ApplicationUpdateHelper.PortableOriginalFilesAreAvailable(job, Path.Combine(root.Path, "backup")));
    }

    [Fact]
    public async Task UnexpectedRecoveryFailurePreservesRetryActionsAndRedactsSensitiveValues()
    {
        var vm = new ApplicationUpdateWindowViewModel(@"C:\updates\task",
            () => new(0, "原版已打开"),
            () => throw new IOException("recovery interrupted; TOKEN=do-not-show; try again"),
            () => new(0, "安装器已打开"));
        vm.Finish(new(1, "等待恢复", CanRecover: true));
        await vm.RecoverCommand.ExecuteAsync(null);
        Assert.True(vm.CanRecover);
        Assert.True(vm.CanClose);
        Assert.Equal("更新需要处理", vm.Title);
        Assert.Contains("IOException", vm.Detail);
        Assert.Contains("[REDACTED]", vm.Detail);
        Assert.DoesNotContain("do-not-show", vm.Detail);
        Assert.Contains("try again", vm.Detail);
    }

    [Theory]
    [InlineData("原版本已打开", "原应用启动已确认")]
    [InlineData("恢复处理完成", "以恢复记录中的结果为准")]
    [InlineData("安装器已打开", "请在安装向导中继续")]
    public void AuxiliaryActionSuccessDoesNotClaimSoftwareUpdateSuccess(string title, string summary)
    {
        var vm = CreateViewModel();
        vm.Finish(new(0, "动作完成", Title: title, Summary: summary));
        Assert.Equal(title, vm.Title);
        Assert.Equal(summary, vm.Summary);
        Assert.NotEqual("软件更新完成", vm.Title);
    }

    [Fact]
    public void GuiHelperCarriesCurrentNativeLibrariesAndRejectsMissingDependency()
    {
        using var root = new TemporaryDirectory();
        var source = Path.Combine(root.Path, "source");
        var complete = Path.Combine(root.Path, "complete");
        var incomplete = Path.Combine(root.Path, "incomplete");
        Directory.CreateDirectory(source); Directory.CreateDirectory(complete); Directory.CreateDirectory(incomplete);
        var executable = Path.Combine(source, "DanmuApi.App.exe");
        File.WriteAllText(executable, "current-app");
        foreach (var name in ApplicationUpdateHelperPayload.NativeLibraries) File.WriteAllText(Path.Combine(source, name), name);
        ApplicationUpdateHelperPayload.Copy(executable, complete);
        Assert.Equal("current-app", File.ReadAllText(Path.Combine(complete, "DanmuApi.Updater.exe")));
        foreach (var name in ApplicationUpdateHelperPayload.NativeLibraries) Assert.Equal(name, File.ReadAllText(Path.Combine(complete, name)));
        File.Delete(Path.Combine(source, "libSkiaSharp.dll"));
        Assert.Throws<IOException>(() => ApplicationUpdateHelperPayload.Copy(executable, incomplete));
        Assert.Empty(Directory.GetFiles(incomplete));
    }

    private static ApplicationUpdateWindowViewModel CreateViewModel() => new(@"C:\updates\task",
        () => new(0, "原版已打开"), () => new(0, "已恢复", CanReopenOriginal: true), () => new(0, "安装器已打开"));
}
