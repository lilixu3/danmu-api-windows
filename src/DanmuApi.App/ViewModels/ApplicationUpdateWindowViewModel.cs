using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DanmuApi.App.Services;

namespace DanmuApi.App.ViewModels;

internal sealed partial class ApplicationUpdateWindowViewModel : ObservableObject, IApplicationUpdateInteraction
{
    private readonly string _directory;
    private readonly Func<ApplicationUpdateOutcome> _reopen;
    private readonly Func<ApplicationUpdateOutcome> _recover;
    private readonly Func<ApplicationUpdateOutcome> _runInstaller;
    private TaskCompletionSource<bool>? _confirmation;
    private ApplicationUpdateOutcome? _outcome;
    private bool _operationActive = true;
    private volatile bool _acceptProgress = true;
    private readonly LatestUiProgress<ApplicationUpdateStep> _progress;
    private readonly TimeProvider _clock;
    private long _stageStarted;
    private string? _phase;
    private ApplicationUpdateStep? _step;
    internal Action? ShowWindow { get; set; }
    internal Action<int>? CloseWindow { get; set; }

    [ObservableProperty] private string _title = "准备软件更新";
    [ObservableProperty] private string _summary = "更新助手正在准备…";
    [ObservableProperty] private string _elapsedText = "";
    [ObservableProperty] private string _detail = "请等待当前阶段完成。";
    [ObservableProperty] private string _targetDirectory = "";
    [ObservableProperty] private double _progressPercent;
    [ObservableProperty] private bool _isIndeterminate = true;
    [ObservableProperty] private bool _showProgress = true;
    [ObservableProperty] private bool _awaitingConfirmation;
    [ObservableProperty] private string _primaryText = "请稍候";
    [ObservableProperty] private bool _canPrimary;
    [ObservableProperty] private string _secondaryText = "关闭";
    [ObservableProperty] private bool _canSecondary;
    [ObservableProperty] private bool _canRecover;
    [ObservableProperty] private bool _canRunInstaller;
    public string JobDirectory => _directory;
    internal bool CanClose => !_operationActive || AwaitingConfirmation;

    public ApplicationUpdateWindowViewModel(string directory) : this(directory,
        () => ApplicationUpdateHelper.ReopenOriginal(directory),
        () => ApplicationUpdateHelper.RecoverInteractive(directory),
        () => ApplicationUpdateHelper.RunInstallerAgain(directory)) { }

    internal ApplicationUpdateWindowViewModel(string directory, Func<ApplicationUpdateOutcome> reopen,
        Func<ApplicationUpdateOutcome> recover, Func<ApplicationUpdateOutcome> runInstaller, TimeProvider? clock = null)
    {
        _directory = directory;
        _reopen = reopen; _recover = recover; _runInstaller = runInstaller;
        _clock = clock ?? TimeProvider.System;
        _progress = new LatestUiProgress<ApplicationUpdateStep>(step =>
        {
            if (_acceptProgress) ApplyProgress(step);
        }, step => step.Title, RefreshElapsed);
    }

    public void Show() => Dispatcher.UIThread.InvokeAsync(() => ShowWindow?.Invoke()).GetAwaiter().GetResult();

    public bool Confirm(ApplicationUpdatePrompt prompt)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.UIThread.InvokeAsync(() => BeginConfirmation(prompt, answer)).GetAwaiter().GetResult();
        return answer.Task.GetAwaiter().GetResult();
    }

    internal void BeginConfirmation(ApplicationUpdatePrompt prompt, TaskCompletionSource<bool> answer)
    {
        if (_confirmation is not null || !_operationActive) throw new InvalidOperationException("更新确认状态无效");
        _acceptProgress = false; _progress.Reset(); ElapsedText = "";
        _confirmation = answer;
        AwaitingConfirmation = true;
        Title = prompt.Kind == "installer" ? "确认安装软件更新" : "确认更新免安装版";
        Summary = $"{prompt.CurrentVersion} → {prompt.NewVersion}";
        TargetDirectory = prompt.TargetDirectory;
        Detail = prompt.Kind == "installer"
            ? "应用和受管服务已退出。点击继续后将打开安装向导，由你确认安装并查看进度。"
            : "应用和受管服务已退出。更新会在原目录替换变化的程序文件，并保留配置与核心；完成后重新打开应用。";
        ShowProgress = false;
        PrimaryText = prompt.Kind == "installer" ? "打开安装向导" : "开始更新";
        SecondaryText = "取消更新";
        CanPrimary = true; CanSecondary = true;
    }

    public void Report(ApplicationUpdateStep step)
    {
        if (_acceptProgress) _progress.Report(step);
    }

    private void RefreshElapsed()
    {
        if (!_acceptProgress || _step is null || !_operationActive) return;
        var elapsed = _clock.GetElapsedTime(_stageStarted);
        ElapsedText = $"当前阶段已用 {UpdateProgressText.Duration(elapsed)}";
        if (_step.Total > 0 && elapsed.TotalSeconds >= 1)
            ElapsedText += $" · 本阶段平均 {_step.Completed / elapsed.TotalSeconds:0.0} 文件/秒";
    }

    internal void FlushProgress() => _progress.Flush();

    internal void StopProgressUpdates() { _acceptProgress = false; _progress.Dispose(); }

    internal void ApplyProgress(ApplicationUpdateStep step)
    {
        if (step.Completed < 0 || step.Total < 0 || step.Completed > step.Total) throw new InvalidDataException("更新进度数量无效");
        if (_phase != step.Title) { _phase = step.Title; _stageStarted = _clock.GetTimestamp(); }
        _step = step;
        Title = step.Title;
        Detail = step.Detail;
        Summary = step.Total > 0 ? $"已完成 {step.Completed} / {step.Total} 个文件" : "正在处理，请稍候…";
        IsIndeterminate = step.Total == 0;
        ProgressPercent = step.Total == 0 ? 0 : 100d * step.Completed / step.Total;
        ShowProgress = true;
        RefreshElapsed();
    }

    internal void Finish(ApplicationUpdateOutcome outcome)
    {
        _acceptProgress = false; _progress.Reset();
        _operationActive = false;
        _outcome = outcome;
        AwaitingConfirmation = false;
        Title = outcome.Title ?? (outcome.ExitCode switch { 0 => "软件更新完成", 2 => "更新已取消", _ => "更新需要处理" });
        Summary = outcome.Summary ?? (outcome.ExitCode switch { 0 => "应用启动已确认", 2 => "原版本仍然保留", _ => "请查看下面的原因" });
        Detail = outcome.Message;
        ShowProgress = false;
        CanRecover = outcome.CanRecover;
        CanRunInstaller = outcome.CanRunInstaller;
        PrimaryText = outcome.CanReopenOriginal ? "重新打开原版本" : "完成";
        CanPrimary = true; CanSecondary = true; SecondaryText = "关闭";
    }

    [RelayCommand] private async Task PrimaryAsync()
    {
        if (AwaitingConfirmation) { AnswerConfirmation(true); return; }
        if (_operationActive) return;
        if (_outcome?.CanReopenOriginal == true) await RunActionAsync(_reopen, "正在重新打开原版本…");
        else CloseWindow?.Invoke(_outcome?.ExitCode ?? 1);
    }

    [RelayCommand] private void Secondary()
    {
        if (AwaitingConfirmation) AnswerConfirmation(false);
        else if (!_operationActive) CloseWindow?.Invoke(_outcome?.ExitCode ?? 1);
    }

    internal void RequestClose()
    {
        if (AwaitingConfirmation) AnswerConfirmation(false);
        else if (!_operationActive) CloseWindow?.Invoke(_outcome?.ExitCode ?? 1);
    }

    private void AnswerConfirmation(bool approved)
    {
        var answer = _confirmation ?? throw new InvalidOperationException("更新确认未建立");
        _confirmation = null;
        AwaitingConfirmation = false;
        _progress.Resume(); _acceptProgress = true; _phase = null; _step = null;
        CanPrimary = false; CanSecondary = false; ShowProgress = true;
        Title = approved ? "正在开始更新" : "正在取消更新";
        Detail = approved ? "请等待安装或替换阶段完成。" : "正在确认原版本完整性…";
        answer.SetResult(approved);
    }

    [RelayCommand] private Task RecoverAsync() => RunActionAsync(_recover, "正在恢复旧版本文件…");
    [RelayCommand] private Task RunInstallerAsync() => RunActionAsync(_runInstaller, "正在重新验证并打开安装器…");
    [RelayCommand] private void OpenLogs()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_directory) { UseShellExecute = true })
                ?? throw new IOException("日志目录未打开");
        }
        catch (Exception error)
        {
            Detail += $"\n打开日志目录失败：{error.GetType().Name} (0x{error.HResult:X8})";
        }
    }

    private async Task RunActionAsync(Func<ApplicationUpdateOutcome> action, string title)
    {
        if (_operationActive) return;
        _operationActive = true;
        _progress.Resume(); _acceptProgress = true; _phase = null; _step = null; ElapsedText = "";
        CanPrimary = false; CanSecondary = false; CanRecover = false; CanRunInstaller = false;
        ApplyProgress(new(title, "正在处理，请稍候…"));
        _progress.Report(new(title, Detail));
        var previous = _outcome;
        try { Finish(await Task.Run(action)); }
        catch (Exception error)
        {
            // Keep the previous recovery choices: every worker action revalidates its prerequisites.
            // An unexpected failure must stay visible and must not make retry actions disappear.
            Finish(new(1, $"操作失败：{error.GetType().Name} (0x{error.HResult:X8})；{ApplicationUpdateHelper.SafeFailure(error)}",
                CanReopenOriginal: previous?.CanReopenOriginal == true,
                CanRecover: previous?.CanRecover == true, CanRunInstaller: previous?.CanRunInstaller == true));
        }
    }
}
