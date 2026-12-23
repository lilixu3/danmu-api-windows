using DanmuApi.App.ViewModels;
using DanmuApi.Core;

namespace DanmuApi.App.Services;

/// <summary>核心依赖核对结论，供核心页状态带展示（不再有"永远未检查"的占位状态）。</summary>
public sealed record CoreDependencyHealth(bool Checked, bool Healthy, int MissingCount)
{
    public static CoreDependencyHealth Unknown { get; } = new(false, false, 0);
}

/// <summary>
/// 安装器已经在提交前同步并校验依赖。这里仅核对已安装状态并提醒磁盘异常，不在 UI 回调中联网或写盘。
/// </summary>
public sealed class CoreDependencyVerifier(
    ICoreDependencyService service,
    IUiDialogService dialogs,
    IDesktopNotificationService notifications,
    IAppDiagnostics diagnostics)
{
    private readonly object _sync = new();
    private readonly HashSet<string> _notified = new(StringComparer.Ordinal);

    public async Task<CoreDependencyHealth> VerifyAsync(ManagedCoreVariant variant, CancellationToken cancellationToken = default)
    {
        var result = await service.CheckAsync(variant, cancellationToken).ConfigureAwait(false);
        var health = new CoreDependencyHealth(true, result.IsHealthy, result.Issues.Count);
        if (result.IsHealthy)
        {
            return health;
        }

        var missing = string.Join("、", result.Issues.Select(issue => issue.Name).Distinct(StringComparer.Ordinal));
        diagnostics.Record($"核心依赖核对发现 {result.Issues.Count} 项缺失或不兼容：{missing}");
        // 同一变体与同一批缺失只提醒一次，避免每次操作都重复弹窗。
        lock (_sync)
        {
            if (!_notified.Add($"{variant}:{missing}"))
            {
                return health;
            }
        }

        var detail = result.Issues.Count <= 8
            ? string.Join("\n", result.Issues.Select(CoreDependencyViewModel.FormatIssue))
            : string.Join("\n", result.Issues.Take(8).Select(CoreDependencyViewModel.FormatIssue)) + $"\n……另有 {result.Issues.Count - 8} 项";
        var message = $"{VariantLabel(variant)}有 {result.Issues.Count} 项依赖缺失或不兼容：\n\n{detail}\n\n"
            + "请在核心页重新安装或更新该核心，程序会按声明从 npm 同步所需依赖。若 Node 版本不兼容，请选用兼容的核心版本。";

        await notifications.ShowAsync(
            DesktopNotificationKind.CoreDependencyMissing,
            "核心依赖缺失",
            $"{VariantLabel(variant)}缺少 {result.Issues.Count} 项依赖，服务可能启动失败。",
            cancellationToken: cancellationToken).ConfigureAwait(false);
        await dialogs.ShowMessageAsync("核心依赖缺失", message, isError: true).ConfigureAwait(false);
        return health;
    }

    private static string VariantLabel(ManagedCoreVariant variant) => variant.ToLabel();
}
