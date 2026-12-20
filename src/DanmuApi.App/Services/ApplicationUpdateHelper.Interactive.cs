using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using DanmuApi.Core.ApplicationUpdates;
using DanmuApi.Platform;

namespace DanmuApi.App.Services;

internal static partial class ApplicationUpdateHelper
{
    internal const string InteractiveInstallerDescription = "DanmuApi.Setup.InteractiveUpdate.1";
    private const string InstallerProtocolPrefix = "DanmuApi.Setup.InteractiveUpdate.";

    // The caller first authenticates the complete package. Its signed VERSIONINFO is the capability,
    // rather than a version threshold or a failed attempt with unknown switches.
    internal static bool SupportsInteractiveInstaller(string? description)
    {
        // Inno reserves a fixed VERSIONINFO field and pads FileDescription with ASCII spaces.
        description = description?.TrimEnd(' ');
        if (description == InteractiveInstallerDescription) return true;
        if (description?.StartsWith(InstallerProtocolPrefix, StringComparison.Ordinal) == true)
            throw new IOException("安装器交互协议不受当前更新助手支持，未启动安装");
        return false;
    }

    internal static ProcessStartInfo CreateInteractiveInstallerStartInfo(string package, ApplicationUpdateJob job, string directory)
    {
        return new ProcessStartInfo(package)
        {
            UseShellExecute = true,
            Arguments = $"/UPDATEUI=1 /NORESTART /DIR=\"{job.TargetDirectory}\" /UPDATESTATUS=\"{Path.Combine(directory, "installer.status")}\" /LOG=\"{Path.Combine(directory, "installer.log")}\""
        };
    }

    internal static bool InstallerWasCancelledBeforeCopy(int exitCode, string status) =>
        exitCode == 2 && status is "ready" or "prepared";

    internal static bool CanOfferPortableRecovery(string targetExe, string backupDirectory) =>
        File.Exists(PortableApplicationUpdate.JournalPath(backupDirectory)) && !IsTargetRunning(targetExe);

    internal static ApplicationUpdateOutcome RunInteractive(string directory, IApplicationUpdateInteraction interaction)
    {
        directory = ValidateJobDirectory(directory);
        using var timing = new ApplicationUpdateTiming(directory);
        timing.Stage("verify-package-and-original");
        Process? installer = null;
        Process? parent = null;
        AppInstanceLock? mutationLock = null;
        ApplicationUpdateJob? job = null;
        string? targetExe = null;
        string? originalHash = null;
        string? originalVersion = null;
        var parentExited = false;
        var targetUnchanged = true;
        var startupConfirmed = false;
        var legacyInstaller = false;
        var stage = Path.Combine(directory, "stage");
        var backup = Path.Combine(directory, "backup");
        try
        {
            if (File.Exists(Path.Combine(directory, "startup.ok")) || File.Exists(PortableApplicationUpdate.JournalPath(backup)) ||
                File.Exists(Path.Combine(directory, "helper.ready")) || File.Exists(Path.Combine(directory, "installer.ready")) ||
                File.Exists(Path.Combine(directory, "installer.status")))
                throw new IOException("更新事务已存在，不能重复执行；请先检查该任务的恢复材料");
            interaction.Report(new("校验更新", "正在确认更新包、发布签名与原应用身份…"));
            job = JsonSerializer.Deserialize<ApplicationUpdateJob>(File.ReadAllText(Path.Combine(directory, "job.json")))
                ?? throw new IOException("更新任务缺失");
            if (job.Kind is not ("portable" or "installer")) throw new IOException("更新任务安装形态无效");
            using var remote = new ApplicationUpdateService(AppUpdateTrust.PublicKey());
            var manifest = remote.VerifyManifest(File.ReadAllBytes(Path.Combine(directory, "update-manifest.json")),
                File.ReadAllBytes(Path.Combine(directory, "update-manifest.json.sig")));
            var asset = manifest.Assets.Single(item => item.Name == job.AssetName && item.Kind == job.Kind);
            if (manifest.Version != job.ExpectedVersion) throw new IOException("更新任务版本与签名清单不符");
            var package = Path.Combine(directory, asset.Name);
            EnsurePlainPath(package);
            EnsurePlainPath(job.TargetDirectory);
            EnsurePlainPath(Path.Combine(directory, "installer.status"));
            using (var stream = File.OpenRead(package))
                if (stream.Length != asset.Size || !Convert.ToHexString(SHA256.HashData(stream)).Equals(asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new IOException("更新包校验失败");
            targetExe = Path.Combine(Path.GetFullPath(job.TargetDirectory), "DanmuApi.App.exe");
            parent = Process.GetProcessById(job.ParentPid);
            if (parent.StartTime.ToUniversalTime().Ticks != job.ParentStartTicks ||
                !string.Equals(parent.MainModule?.FileName, targetExe, StringComparison.OrdinalIgnoreCase))
                throw new IOException("更新目标进程身份不符");
            _ = parent.Handle; // Pin the same process before allowing the application to exit.
            AppUpdateTrust.VerifyExecutable(targetExe);
            originalVersion = FileVersionInfo.GetVersionInfo(targetExe).ProductVersion ?? throw new IOException("原应用版本缺失");
            if (SemanticVersion.Parse(manifest.Version).CompareTo(SemanticVersion.Parse(originalVersion)) <= 0)
                throw new IOException("更新版本必须高于当前版本");
            originalHash = HashExecutable(targetExe);
            IReadOnlyList<string>? files = null;
            if (job.Kind == "portable")
            {
                if (IsInstalled(targetExe)) throw new IOException("安装版不能使用便携替换");
                timing.Stage("compare-and-stage-portable");
                files = SelectPortableReplacementFiles(PortableApplicationUpdate.ExtractChanged(package, stage, job.TargetDirectory,
                    progress: new InlineUpdateProgress<PortableUpdateProgress>(value => interaction.Report(ToStep(value)))));
                AppUpdateTrust.VerifyExecutable(Path.Combine(stage, "DanmuApi.App.exe"));
                if (!VersionsMatch(FileVersionInfo.GetVersionInfo(Path.Combine(stage, "DanmuApi.App.exe")).ProductVersion!, manifest.Version))
                    throw new IOException("新程序实际版本与签名清单不符");
            }
            else
            {
                if (!IsInstalled(targetExe)) throw new IOException("便携副本不能使用安装器更新");
                AppUpdateTrust.VerifyExecutable(package);
                legacyInstaller = !SupportsInteractiveInstaller(FileVersionInfo.GetVersionInfo(package).FileDescription);
                if (legacyInstaller)
                {
                    // Historical installers require a live UPDATEPARENT. Retain the complete old handshake.
                    interaction.Report(new("准备兼容安装", "此安装器使用旧更新协议，正在等待 Windows 权限确认与安装器就绪…"));
                    timing.Stage("wait-legacy-installer-ready");
                    installer = Process.Start(CreateInstallerStartInfo(package, job, directory)) ?? throw new IOException("安装器未启动");
                    WaitForInstallerReady(installer, directory);
                }
            }
            ThrowIfCancelled(directory);
            timing.Stage("wait-parent-exit");
            File.WriteAllText(Path.Combine(directory, "helper.ready"), "ready");
            var waiting = Stopwatch.StartNew();
            while (!parent.WaitForExit(100))
            {
                ThrowIfCancelled(directory);
                if (waiting.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("原程序没有退出，未替换文件");
            }
            parentExited = true;
            interaction.Show();
            ThrowIfCancelled(directory);
            timing.Stage("user-confirmation");
            var prompt = new ApplicationUpdatePrompt(originalVersion, job.ExpectedVersion, job.TargetDirectory, job.Kind, legacyInstaller);
            if (!legacyInstaller && !interaction.Confirm(prompt))
            {
                File.WriteAllText(Path.Combine(directory, "cancel"), "cancel");
                return CompleteCancelled(directory, "已取消更新，原版本文件未更改。", job, originalHash, originalVersion);
            }
            // Confirmation can stay open indefinitely. Acquire only after approval, then keep both
            // instance locks through replacement or the visible installer's actual process exit.
            // Historical Setup owns its original lock probes; acquiring here would break that handshake.
            timing.Stage("acquire-mutation-lock");
            if (!legacyInstaller) mutationLock = AcquireUpdateMutationLock(new AppPaths(), targetExe);
            if (job.Kind == "portable")
            {
                timing.Stage("backup-and-replace-portable");
                interaction.Report(new("准备替换", "正在检查原目录并备份需要更新的文件…"));
                targetUnchanged = false;
                PortableApplicationUpdate.Replace(job.TargetDirectory, stage, backup, files!,
                    progress: new InlineUpdateProgress<PortableUpdateProgress>(value => interaction.Report(ToStep(value))));
            }
            else
            {
                timing.Stage("installer-and-user-wait");
                if (!legacyInstaller)
                {
                    interaction.Report(new("打开安装向导", "请在安装向导中确认安装；向导会显示实际安装进度。"));
                    try
                    {
                        installer = Process.Start(CreateInteractiveInstallerStartInfo(package, job, directory)) ?? throw new IOException("安装器未启动");
                        targetUnchanged = false; // Once Setup starts, only its pre-copy cancellation receipt can prove no mutation.
                    }
                    catch (Win32Exception error) when (error.NativeErrorCode == 1223)
                    {
                        return CompleteCancelled(directory, "已取消 Windows 权限确认，原版本文件未更改。", job, originalHash, originalVersion);
                    }
                }
                else
                {
                    targetUnchanged = false;
                    interaction.Report(new("安装更新", "旧安装器正在安装。此协议不提供文件百分比，请等待安装器结束。"));
                }
                // A visible wizard may be read indefinitely. An operation deadline must not count user reading time.
                var installWatch = Stopwatch.StartNew();
                while (!installer!.WaitForExit(150))
                {
                    // Only inspect the marker after Setup has exited: its write is not a progress transport.
                    if (legacyInstaller && installWatch.Elapsed > TimeSpan.FromMinutes(10))
                        throw new TimeoutException("旧安装器尚未结束，请检查 installer.log；未启动应用");
                }
                if (installer.ExitCode != 0)
                {
                    if (!legacyInstaller && InstallerWasCancelledBeforeCopy(installer.ExitCode, ReadInstallerStatus(directory)))
                        return CompleteCancelled(directory, "已取消安装，原版本文件未更改。", job, originalHash, originalVersion);
                    targetUnchanged = false;
                    throw CreateInstallerFailure(directory, installer.ExitCode, initializing: false);
                }
                targetUnchanged = false;
                if (!legacyInstaller && ReadInstallerStatus(directory) != "installed")
                    throw new IOException("安装器退出成功但完成状态不符，未启动应用；请检查 installer.log");
            }
            mutationLock?.Dispose(); mutationLock = null;
            timing.Stage("launch-and-startup-receipt");
            interaction.Report(new("验证启动", "正在启动新版本并等待运行环境就绪…"));
            try { LaunchAndAwaitReceipt(targetExe, job.TargetDirectory, directory, job.ExpectedVersion); }
            catch (Exception launchError)
            {
                if (HasExpectedReceipt(directory, job.ExpectedVersion)) startupConfirmed = true;
                else if (job.Kind == "portable")
                {
                    if (IsTargetRunning(targetExe)) throw new IOException("新版本仍在运行，未回滚；请退出应用后选择恢复旧版本。", launchError);
                    using var recoveryLock = AcquireUpdateMutationLock(new AppPaths(), targetExe);
                    var action = PortableApplicationUpdate.Recover(job.TargetDirectory, backup);
                    throw new IOException($"新版本启动失败；已执行恢复动作：{action}。", launchError);
                }
                else throw;
            }
            startupConfirmed = true;
            timing.Stage("commit-and-cleanup");
            if (job.Kind == "portable") PortableApplicationUpdate.MarkStartupConfirmed(job.TargetDirectory, backup);
            File.WriteAllText(Path.Combine(directory, "result.txt"), "更新完成，新版本已确认启动。");
            if (job.Kind == "portable") PortableApplicationUpdate.CleanupConfirmed(job.TargetDirectory, backup, package, stage);
            else CleanupInstallerPackage(directory, package);
            return new(0, "更新完成，新版本已启动。服务恢复结果会在应用中单独显示。");
        }
        catch (Exception error)
        {
            if (startupConfirmed)
            {
                RecordCleanupWarning(directory, error);
                return new(0, "新版本已启动，清理未完成；诊断与材料已保留。");
            }
            // Do not expose recovery while a historical installer may still write target files.
            var activeInstaller = installer is not null && !installer.HasExited;
            var message = "更新未完成：" + SafeFailure(error) + (activeInstaller ? "\n安装器尚在运行，请等待它结束后再处理。" : "\n诊断与恢复材料已保留。");
            File.WriteAllText(Path.Combine(directory, "error.txt"), message);
            if (!parentExited) return new(1, message);
            var canRecover = !activeInstaller && job?.Kind == "portable" && targetExe is not null && CanOfferPortableRecovery(targetExe, backup);
            var canRunInstaller = !activeInstaller && job?.Kind == "installer";
            try
            {
                var fullyRestored = job?.Kind == "portable" && File.Exists(PortableApplicationUpdate.JournalPath(backup)) &&
                    PortableApplicationUpdate.IsRestored(job.TargetDirectory, backup);
                var reopen = !activeInstaller && job is not null && originalHash is not null && originalVersion is not null &&
                    (targetUnchanged || fullyRestored) && IsOriginalExecutable(job, originalHash, originalVersion);
                return new(1, message, reopen, canRecover, canRunInstaller);
            }
            catch (Exception validationError)
            {
                message += $"\n原版本完整性或恢复状态校验失败：{validationError.GetType().Name} (0x{validationError.HResult:X8})；{SafeFailure(validationError)}。未提供重新打开原版本操作。";
                File.WriteAllText(Path.Combine(directory, "error.txt"), message);
                return new(1, message, CanRecover: canRecover, CanRunInstaller: canRunInstaller);
            }
        }
        finally { mutationLock?.Dispose(); parent?.Dispose(); installer?.Dispose(); }
    }

    internal static AppInstanceLock AcquireUpdateMutationLock(AppPaths paths, string targetExe)
    {
        var instanceLock = new AppInstanceLock(paths);
        try
        {
            var result = instanceLock.TryAcquireDetailed();
            if (!result.Succeeded) throw new IOException("应用已重新运行或实例锁不可用，未替换文件：" + result.Diagnostic);
            if (IsTargetRunning(targetExe)) throw new IOException("目标应用仍在运行，未替换文件");
            return instanceLock;
        }
        catch { instanceLock.Dispose(); throw; }
    }

    internal static bool OriginalVersionIsAvailable(string directory)
    {
        directory = ValidateJobDirectory(directory);
        var job = JsonSerializer.Deserialize<ApplicationUpdateJob>(File.ReadAllText(Path.Combine(directory, "job.json"))) ?? throw new IOException("更新任务缺失");
        var helper = Environment.ProcessPath ?? throw new IOException("无法定位更新助手");
        return PortableOriginalFilesAreAvailable(job, Path.Combine(directory, "backup")) &&
            IsOriginalExecutable(job, HashExecutable(helper), FileVersionInfo.GetVersionInfo(helper).ProductVersion ?? throw new IOException("原版本缺失"));
    }

    internal static bool PortableOriginalFilesAreAvailable(ApplicationUpdateJob job, string backupDirectory) => job.Kind switch
    {
        "installer" => true,
        "portable" => !File.Exists(PortableApplicationUpdate.JournalPath(backupDirectory)) ||
            PortableApplicationUpdate.IsRestored(job.TargetDirectory, backupDirectory),
        _ => throw new IOException("更新任务安装形态无效")
    };

    internal static ApplicationUpdateOutcome RecoverInteractive(string directory)
    {
        directory = ValidateJobDirectory(directory);
        var job = JsonSerializer.Deserialize<ApplicationUpdateJob>(File.ReadAllText(Path.Combine(directory, "job.json"))) ?? throw new IOException("更新任务缺失");
        if (job.Kind != "portable") throw new IOException("安装版不能执行便携恢复");
        using var recoveryLock = AcquireUpdateMutationLock(new AppPaths(), Path.Combine(job.TargetDirectory, "DanmuApi.App.exe"));
        var code = Recover(directory);
        var message = File.ReadAllText(Path.Combine(directory, code == 0 ? "result.txt" : "error.txt"));
        return new(code, message, CanReopenOriginal: code == 0 && OriginalVersionIsAvailable(directory), CanRecover: code != 0,
            Title: code == 0 ? "恢复处理完成" : "恢复需要处理", Summary: "以恢复记录中的结果为准");
    }

    private static ApplicationUpdateOutcome CompleteCancelled(string directory, string message, ApplicationUpdateJob job, string originalHash, string originalVersion)
    {
        if (!IsOriginalExecutable(job, originalHash, originalVersion)) throw new IOException("已取消更新，但原应用完整性发生变化，禁止重新打开");
        File.WriteAllText(Path.Combine(directory, "result.txt"), message);
        return new(2, message, CanReopenOriginal: true);
    }

    private static void WaitForInstallerReady(Process installer, string directory)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(directory, "installer.ready")))
        {
            if (installer.HasExited) throw CreateInstallerFailure(directory, installer.ExitCode, initializing: true);
            ThrowIfCancelled(directory);
            if (watch.Elapsed > TimeSpan.FromMinutes(2)) throw new TimeoutException("旧安装器准备超时，原应用未退出");
            Thread.Sleep(100);
        }
        if (File.ReadAllText(Path.Combine(directory, "installer.ready")) != "ready") throw new IOException("旧安装器就绪回执无效");
    }

    private static void ThrowIfCancelled(string directory)
    {
        if (File.Exists(Path.Combine(directory, "cancel"))) throw new OperationCanceledException("更新已取消");
    }

    private static bool HasExpectedReceipt(string directory, string expectedVersion) =>
        File.Exists(Path.Combine(directory, "startup.ok")) && File.ReadAllText(Path.Combine(directory, "startup.ok")) == expectedVersion;

    private static void LaunchAndAwaitReceipt(string targetExe, string targetDirectory, string directory, string expectedVersion)
    {
        var launch = new ProcessStartInfo(targetExe) { UseShellExecute = false, WorkingDirectory = targetDirectory };
        launch.ArgumentList.Add("--app-update-receipt"); launch.ArgumentList.Add(directory);
        using var child = Process.Start(launch) ?? throw new IOException("应用未启动");
        var watch = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(directory, "startup.ok")))
        {
            if (child.HasExited) throw new IOException($"应用启动失败：exit={child.ExitCode}");
            if (watch.Elapsed > TimeSpan.FromSeconds(90)) throw new IOException("应用未确认启动，请检查应用窗口；材料已保留");
            Thread.Sleep(100);
        }
        if (!HasExpectedReceipt(directory, expectedVersion)) throw new IOException("应用启动回执内容不符");
    }

    private static string ReadInstallerStatus(string directory)
    {
        var path = Path.Combine(directory, "installer.status");
        EnsurePlainPath(path);
        if (!File.Exists(path)) return "not-started";
        var file = new FileInfo(path);
        if (file.Length > 64) throw new IOException("安装器状态大小无效");
        var value = File.ReadAllText(path);
        if (value is not ("ready" or "prepared" or "installing" or "installed")) throw new IOException("安装器状态内容无效");
        return value;
    }

    private static string HashExecutable(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool IsOriginalExecutable(ApplicationUpdateJob job, string originalHash, string originalVersion)
    {
        var target = Path.Combine(Path.GetFullPath(job.TargetDirectory), "DanmuApi.App.exe");
        EnsurePlainPath(target);
        if (!File.Exists(target)) return false;
        AppUpdateTrust.VerifyExecutable(target);
        return HashExecutable(target) == originalHash && VersionsMatch(FileVersionInfo.GetVersionInfo(target).ProductVersion!, originalVersion);
    }

    internal static ApplicationUpdateOutcome ReopenOriginal(string directory)
    {
        directory = ValidateJobDirectory(directory);
        try
        {
            var job = JsonSerializer.Deserialize<ApplicationUpdateJob>(File.ReadAllText(Path.Combine(directory, "job.json"))) ?? throw new IOException("更新任务缺失");
            var helper = Environment.ProcessPath ?? throw new IOException("无法定位更新助手");
            var originalVersion = FileVersionInfo.GetVersionInfo(helper).ProductVersion ?? throw new IOException("原版本缺失");
            var target = Path.Combine(Path.GetFullPath(job.TargetDirectory), "DanmuApi.App.exe");
            if (!PortableOriginalFilesAreAvailable(job, Path.Combine(directory, "backup")))
                throw new IOException("原版本文件尚未完整恢复，未启动；请先恢复旧版本文件");
            if (!IsOriginalExecutable(job, HashExecutable(helper), originalVersion)) throw new IOException("原应用完整性不符，未启动");
            if (IsTargetRunning(target)) throw new IOException("原应用已在运行，未重复启动");
            if (File.Exists(Path.Combine(directory, "startup.ok"))) throw new IOException("任务已有启动回执，不能重复打开原版本");
            // Old releases already understand this receipt and ResumeService. Use a separate authenticated
            // receipt task for the original version instead of rewriting the failed update's evidence.
            var receiptDirectory = Path.Combine(JobRoot, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(receiptDirectory);
            File.WriteAllText(Path.Combine(receiptDirectory, "job.json"), JsonSerializer.Serialize(job with { ExpectedVersion = originalVersion }));
            LaunchAndAwaitReceipt(target, job.TargetDirectory, receiptDirectory, originalVersion);
            return new(0, "已重新打开原版本；更新前运行的服务会按原设置恢复。", Title: "原版本已打开", Summary: "原应用启动已确认");
        }
        catch (Exception error)
        {
            var message = "重新打开原版本失败：" + SafeFailure(error);
            File.WriteAllText(Path.Combine(directory, "reopen-error.txt"), message);
            return new(1, message);
        }
    }

    internal static ApplicationUpdateOutcome RunInstallerAgain(string directory)
    {
        directory = ValidateJobDirectory(directory);
        try
        {
            var job = JsonSerializer.Deserialize<ApplicationUpdateJob>(File.ReadAllText(Path.Combine(directory, "job.json"))) ?? throw new IOException("更新任务缺失");
            if (job.Kind != "installer") throw new IOException("此任务不是安装版");
            using var remote = new ApplicationUpdateService(AppUpdateTrust.PublicKey());
            var manifest = remote.VerifyManifest(File.ReadAllBytes(Path.Combine(directory, "update-manifest.json")), File.ReadAllBytes(Path.Combine(directory, "update-manifest.json.sig")));
            var asset = manifest.Assets.Single(item => item.Name == job.AssetName && item.Kind == job.Kind);
            if (manifest.Version != job.ExpectedVersion) throw new IOException("安装任务版本与签名清单不符");
            var package = Path.Combine(directory, asset.Name);
            EnsurePlainPath(package);
            using (var stream = File.OpenRead(package))
                if (stream.Length != asset.Size || HashExecutable(package) != asset.Sha256.ToUpperInvariant()) throw new IOException("安装包校验失败");
            AppUpdateTrust.VerifyExecutable(package);
            using var process = Process.Start(new ProcessStartInfo(package) { UseShellExecute = true, Arguments = $"/NORESTART /DIR=\"{job.TargetDirectory}\" /LOG=\"{Path.Combine(directory, "installer-retry.log")}\"" })
                ?? throw new IOException("安装器未启动");
            return new(0, "已打开已验证的安装器，请按向导完成安装。此次由安装向导提供启动选项。", Title: "安装器已打开", Summary: "请在安装向导中继续");
        }
        catch (Exception error)
        {
            var message = "打开安装器失败：" + SafeFailure(error);
            File.WriteAllText(Path.Combine(directory, "installer-retry-error.txt"), message);
            return new(1, message, CanRunInstaller: true);
        }
    }

    private static ApplicationUpdateStep ToStep(PortableUpdateProgress value) => value.Phase switch
    {
        "comparing" => new("准备更新", "正在比对更新包，只暂存内容变化的文件…", value.Completed, value.Total),
        "backing-up" => new("备份原文件", "正在为需要更新的文件保存恢复材料…", value.Completed, value.Total),
        "replacing" => new("替换程序文件", "正在原目录应用更新，请等待此阶段结束。", value.Completed, value.Total),
        _ => throw new IOException("便携更新进度阶段无效")
    };

    private sealed class InlineUpdateProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
