using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DanmuApi.Core;

/// <summary>Only CoreInstaller's unpublished sibling directories may receive a dependency tree.</summary>
public sealed class CoreNpmDependencySynchronizer
{
    private const string ReceiptName = ".danmuapi-npm.json";
    private sealed record Receipt(string Fingerprint, string? TreeHash);
    private readonly string _node, _archive, _cache;
    private readonly Func<IReadOnlyCollection<string>> _excluded;
    private readonly TimeSpan _timeout;

    public CoreNpmDependencySynchronizer(string nodeExecutable, string npmPackage, string cacheDirectory,
        Func<IReadOnlyCollection<string>>? excludedDependencies = null, TimeSpan? timeout = null)
    {
        _node = Path.GetFullPath(nodeExecutable);
        _archive = Path.GetFullPath(npmPackage);
        _cache = Path.GetFullPath(cacheDirectory);
        _excluded = excludedDependencies ?? (() => CoreDependencyService.NotBundledDependencyNames(false));
        _timeout = timeout ?? TimeSpan.FromMinutes(10);
    }

    internal async Task SynchronizeAsync(string staging, string current, bool history,
        IProgress<CoreInstallProgress>? progress, CancellationToken ct, bool reinstall = false)
    {
        void Report(string text) => progress?.Report(new(CoreInstallStage.SynchronizingDependencies, text));
        ct.ThrowIfCancellationRequested();
        CoreDependencyService.EnsureNoLinks(staging);
        var prefix = "." + Path.GetFileName(current) + ".";
        if (!string.Equals(Path.GetDirectoryName(staging), Path.GetDirectoryName(current), StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(staging).StartsWith(prefix, StringComparison.Ordinal))
            throw new IOException("依赖同步只允许写入核心暂存目录");
        var excluded = _excluded();
        var graph = CoreNpmManifest.Read(staging, excluded);
        var modules = Path.Combine(staging, "node_modules");
        var receipt = Path.Combine(staging, ReceiptName);
        if (history && File.Exists(receipt))
        {
            await CheckBeforeStartAsync(staging, ct).ConfigureAwait(false);
            return;
        }
        if (!history && (Directory.Exists(modules) || File.Exists(modules) || File.Exists(receipt)))
            throw new IOException("核心源码不得携带 node_modules 或宿主依赖回执");
        var check = await CoreDependencyService.ProbeAsync(staging, _node, excluded, ct).ConfigureAwait(false);
        if (check.IsHealthy && !graph.NeedsResolution)
        {
            Report("已有依赖满足核心要求，无需下载");
        }
        else
        {
            // An older history entry may contain its own private tree. Only the staging copy is discarded.
            if (history && Directory.Exists(modules)) Directory.Delete(modules, recursive: true);
            var previous = Path.Combine(current, ReceiptName);
            if (!history && !reinstall && File.Exists(previous) && ReadReceipt(previous) is { TreeHash: not null } old &&
                old.Fingerprint == graph.Fingerprint)
            {
                Report("核心依赖声明未变化，正在复核并复用该变体的本地依赖");
                var source = Path.Combine(current, "node_modules");
                if (InspectTree(source, ct) != old.TreeHash) throw new IOException("核心本地依赖已损坏，请重新安装核心");
                CoreDependencyService.CopyTree(source, modules, ct);
            }
            else
            {
                var names = string.Join("、", check.Issues.Select(i => i.Name).Distinct().Take(8));
                Report(names.Length == 0 ? "正在准备 npm 生产依赖" : "正在从 npm 同步：" + names);
                await InstallAsync(modules, graph, Report, ct).ConfigureAwait(false);
            }
            await VerifyAsync(staging, excluded, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();
        var state = new Receipt(graph.Fingerprint, Directory.Exists(modules) ? InspectTree(modules, ct) : null);
        File.WriteAllBytes(receipt, JsonSerializer.SerializeToUtf8Bytes(state));
        if (ReadReceipt(receipt) != state) throw new IOException("核心 npm 依赖回执写入校验失败");
        Report("核心生产依赖和入口校验通过");
    }

    internal async Task CheckBeforeStartAsync(string core, CancellationToken ct)
    {
        var excluded = _excluded();
        var receipt = Path.Combine(core, ReceiptName);
        if (File.Exists(Path.Combine(core, ".dependency-repair.json"))) throw new IOException("存在未完成的依赖事务，请先恢复或重装核心");
        if (File.Exists(receipt))
        {
            var graph = CoreNpmManifest.Read(core, excluded);
            var expected = ReadReceipt(receipt);
            if (graph.Fingerprint != expected.Fingerprint) throw new IOException("核心依赖声明或锁文件已变化，请重新安装或更新核心");
            await VerifyAsync(core, excluded, ct).ConfigureAwait(false);
            var modules = Path.Combine(core, "node_modules");
            if (expected.TreeHash != (Directory.Exists(modules) ? InspectTree(modules, ct) : null))
                throw new IOException("核心本地 npm 依赖与安装回执不符，请重新安装核心");
            return;
        }
        // Older clients did not write receipts. Never infer readiness from their version number.
        await VerifyAsync(core, excluded, ct).ConfigureAwait(false);
    }

    private static Receipt ReadReceipt(string path)
    {
        var receipt = CoreNpmManifest.ReadObject(path).Deserialize<Receipt>();
        if (receipt?.Fingerprint is not { Length: 64 } || receipt.TreeHash is { Length: not 64 })
            throw new IOException("核心 npm 回执损坏，请重新安装核心");
        return receipt;
    }

    private async Task VerifyAsync(string directory, IReadOnlyCollection<string> excluded, CancellationToken ct)
    {
        var check = await CoreDependencyService.ProbeAsync(directory, _node, excluded, ct).ConfigureAwait(false);
        if (!check.IsHealthy)
            throw new IOException("核心依赖不兼容，请更新或重新安装核心：" + DiagnosticRedactor.Mask(string.Join("；",
                check.Issues.Take(8).Select(i => $"{i.Name}@{i.Range}：{i.Diagnostic}"))));
    }

    private async Task InstallAsync(string target, CoreNpmManifest graph, Action<string> report, CancellationToken ct)
    {
        CoreDependencyService.EnsureNoLinks(_cache);
        var work = Path.Combine(_cache, ".npm-" + Guid.NewGuid().ToString("N"));
        var project = Path.Combine(work, "project");
        Directory.CreateDirectory(work);
        Exception? failure = null;
        try
        {
            var cli = ExtractCli(Path.Combine(work, "npm"), ct);
            Directory.CreateDirectory(project);
            File.WriteAllText(Path.Combine(project, "package.json"), graph.Package.ToJsonString());
            var lockPath = Path.Combine(project, "package-lock.json");
            if (graph.Lock is not null) File.WriteAllText(lockPath, graph.Lock.ToJsonString());
            else
            {
                report("npm install：解析生产依赖并锁定版本");
                await RunAsync(project, cli, "install", ct, "--package-lock-only").ConfigureAwait(false);
                CoreNpmManifest.ValidateLock(CoreNpmManifest.ReadObject(lockPath));
            }
            report("npm ci：下载并校验生产依赖");
            await RunAsync(project, cli, "ci", ct).ConfigureAwait(false);
            report("npm ls：校验完整依赖树");
            var output = await RunAsync(project, cli, "ls", ct, "--json", "--all").ConfigureAwait(false);
            using var json = JsonDocument.Parse(output, new JsonDocumentOptions { MaxDepth = 256 });
            if (json.RootElement.ValueKind != JsonValueKind.Object || json.RootElement.TryGetProperty("error", out _) ||
                json.RootElement.TryGetProperty("problems", out var problems) && problems.GetArrayLength() != 0)
                throw new IOException("npm ls 返回无效依赖树：" + Tail(output));
            var modules = Path.Combine(project, "node_modules");
            if (Directory.Exists(modules)) Directory.Move(modules, target);
            else if (graph.Package["dependencies"] is JsonObject { Count: > 0 }) throw new IOException("npm ci 未生成 node_modules");
        }
        catch (Exception error) { failure = error; throw; }
        finally
        {
            try { Directory.Delete(work, recursive: true); }
            catch (Exception cleanup) when (failure is not null)
            {
                throw new IOException($"{failure.Message}；npm 工作区清理也失败：{cleanup.Message}", new AggregateException(failure, cleanup));
            }
        }
    }

    private string ExtractCli(string root, CancellationToken ct)
    {
        CoreDependencyService.EnsureNoLinks(_archive);
        using var zip = ZipFile.OpenRead(_archive);
        if (zip.Entries.Count is 0 or > 20000) throw new InvalidDataException("内置 npm 文件数量无效");
        long bytes = 0;
        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();
            SignedCoreDependencyPack.ValidateArchivePath("node_modules/" + entry.FullName, false);
            if ((entry.ExternalAttributes & 0x400) != 0 || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000 ||
                (bytes = checked(bytes + entry.Length)) > 32L * 1024 * 1024)
                throw new InvalidDataException("内置 npm 归档包含链接或超过大小限制");
            var destination = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!CoreDependencyService.IsInside(root, destination)) throw new InvalidDataException("内置 npm 路径越界");
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            entry.ExtractToFile(destination);
        }
        var cli = Path.Combine(root, "bin", "npm-cli.js");
        if (!File.Exists(cli)) throw new IOException("内置 npm 归档缺少 bin/npm-cli.js");
        return cli;
    }

    private async Task<string> RunAsync(string project, string cli, string command, CancellationToken ct, params string[] args)
    {
        var start = new ProcessStartInfo(_node)
        {
            WorkingDirectory = project, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment.Clear();
        foreach (var key in new[] { "SystemRoot", "WINDIR", "HTTP_PROXY", "HTTPS_PROXY", "NO_PROXY" })
            if (Environment.GetEnvironmentVariable(key) is { } value) start.Environment[key] = value;
        var home = Path.GetDirectoryName(project)!;
        foreach (var key in new[] { "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP" }) start.Environment[key] = home;
        start.Environment["PATH"] = Path.GetDirectoryName(_node);
        start.Environment["npm_config_userconfig"] = Path.Combine(home, "user.npmrc");
        start.Environment["npm_config_globalconfig"] = Path.Combine(home, "global.npmrc");
        start.Environment["npm_config_cache"] = Path.Combine(_cache, "npm-cache");
        // npm 10 on Windows treats an explicit --prefix identical to cwd as a global install
        // target and adds a file: self-link. The isolated working directory already sets the root.
        foreach (var arg in new[] { cli, command, "--registry=https://registry.npmjs.org/", "--omit=dev",
            "--engine-strict", "--ignore-scripts", "--no-bin-links", "--no-audit", "--no-fund", "--no-progress",
            "--no-update-notifier", "--fetch-retries=0", "--logs-max=0", "--workspaces=false" }.Concat(args))
            start.ArgumentList.Add(arg);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        using var process = Process.Start(start) ?? throw new IOException("无法启动内置 npm");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException error)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            var reason = $"npm {command}（exit {process.ExitCode}）stderr: {Tail(stderr.Result)}";
            if (ct.IsCancellationRequested) throw new OperationCanceledException("已取消 " + reason, error, ct);
            throw new TimeoutException($"{_timeout.TotalSeconds:0.###} 秒超时：{reason}", error);
        }
        await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
        if (process.ExitCode != 0)
            throw new IOException($"npm {command} 失败（exit {process.ExitCode}）：{Tail(stdout.Result)}\nstderr: {Tail(stderr.Result)}");
        return stdout.Result;
    }

    private static string Tail(string text)
    {
        var masked = DiagnosticRedactor.Mask(text.Replace("\0", "", StringComparison.Ordinal)).Trim();
        return masked.Length > 6144 ? masked[^6144..] : masked;
    }

    private static string InspectTree(string root, CancellationToken ct)
    {
        CoreDependencyService.EnsureNoLinks(root);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int files = 0;
        long bytes = 0;
        Walk(new DirectoryInfo(root));
        return Convert.ToHexString(hash.GetHashAndReset());

        void Walk(DirectoryInfo dir)
        {
            foreach (var entry in dir.EnumerateFileSystemInfos().OrderBy(f => f.Name, StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var name = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0 || SignedCoreDependencyPack.IsNative("/" + name))
                    throw new IOException("不支持链接、原生模块或构建工件：" + name);
                if (entry is DirectoryInfo child) { Walk(child); continue; }
                if (++files > 50000 || (bytes += ((FileInfo)entry).Length) > 512L * 1024 * 1024)
                    throw new IOException("核心依赖超过文件配额");
                if (entry.Name == "package.json" && (dir.Parent?.Name == "node_modules" ||
                    dir.Parent?.Name.StartsWith('@') == true && dir.Parent.Parent?.Name == "node_modules"))
                {
                    var package = CoreNpmManifest.ReadObject(entry.FullName);
                    if (package.TryGetPropertyValue("scripts", out var scripts) && (scripts is not JsonObject hooks ||
                        hooks.ContainsKey("preinstall") || hooks.ContainsKey("install") || hooks.ContainsKey("postinstall")))
                        throw new IOException($"依赖 {name} 声明安装脚本，Windows 不执行安装脚本，拒绝应用");
                }
                hash.AppendData(Encoding.UTF8.GetBytes(name + "\0"));
                using var stream = File.OpenRead(entry.FullName);
                hash.AppendData(SHA256.HashData(stream));
            }
        }
    }
}
