using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using DanmuApi.Core;
using static DanmuApi.Tests.CoreNpmIntegrationTests;

namespace DanmuApi.Tests;

public sealed class CoreNpmDependencyTests
{
    private const ManagedCoreVariant Stable = ManagedCoreVariant.Stable;

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"dependencies":{"x":"1","x":"2"}}""")]
    [InlineData("""{"dependencies":{"../x":"1"}}""")]
    [InlineData("""{"dependencies":{"x":"file:../x"}}""")]
    [InlineData("""{"dependencies":{"x":"https://example.org/x"}}""")]
    [InlineData("""{"dependencies":{"x":"git+ssh://example.org/x"}}""")]
    [InlineData("""{"dependencies":{},"overrides":{}}""")]
    [InlineData("""{"dependencies":{},"engines":{"node":">=24"}}""")]
    public void InvalidProductionGraphIsNotInstallable(string text)
    {
        using var dir = new TemporaryDirectory();
        File.WriteAllText(Path.Combine(dir.Path, "package.json"), text);
        Assert.Throws<InvalidDataException>(() => CoreNpmManifest.Read(dir.Path, []));
    }

    [Fact]
    public void ProjectionAndFingerprintTrackOnlyRuntimeRequirementsAndUpstreamLock()
    {
        using var dir = new TemporaryDirectory();
        var file = Path.Combine(dir.Path, "package.json");
        File.WriteAllText(file, """{"scripts":{"install":"no"},"dependencies":{"redis":"1","ms":"2"},"devDependencies":{"test":"1"}}""");
        var projected = CoreNpmManifest.Read(dir.Path, ["redis"]);
        Assert.Null(projected.Package["scripts"]);
        Assert.Null(projected.Package["devDependencies"]);
        Assert.Null(projected.Package["dependencies"]!["redis"]);
        File.WriteAllText(file, """{"dependencies":{"ms":"2","redis":"1"}}""");
        Assert.Equal(projected.Fingerprint, CoreNpmManifest.Read(dir.Path, []).Fingerprint);
        File.WriteAllText(file, """{"dependencies":{"ms":"3"}}""");
        var changed = CoreNpmManifest.Read(dir.Path, []);
        Assert.NotEqual(projected.Fingerprint, changed.Fingerprint);
        var lockFile = Path.Combine(dir.Path, "package-lock.json");
        File.WriteAllText(lockFile, """{"lockfileVersion":3,"packages":{"":{"dependencies":{"ms":"2"}}}}""");
        Assert.Throws<InvalidDataException>(() => CoreNpmManifest.Read(dir.Path, []));
        File.WriteAllText(lockFile, """{"lockfileVersion":3,"packages":{"":{"dependencies":{"ms":"3"}}}}""");
        Assert.NotEqual(changed.Fingerprint, CoreNpmManifest.Read(dir.Path, []).Fingerprint);
    }

    [Theory]
    [InlineData("node_modules/../ms", "https://registry.npmjs.org/ms", false)]
    [InlineData("node_modules/ms", "https://registry.npmjs.org/ms", true)]
    [InlineData("node_modules/ms", "https://another.invalid/ms", false)]
    [InlineData("node_modules/ms", "http://registry.npmjs.org/ms", false)]
    [InlineData("node_modules/ms", "file:../local", false)]
    public void RejectsUntrustedLockEntries(string path, string url, bool link)
    {
        var entry = new JsonObject { ["version"] = "2.1.3", ["resolved"] = url,
            ["integrity"] = "sha512-" + Convert.ToBase64String(new byte[64]) };
        if (link) entry["link"] = true;
        var locked = new JsonObject { ["lockfileVersion"] = 3,
            ["packages"] = new JsonObject { [""] = new JsonObject(), [path] = entry } };
        Assert.Throws<InvalidDataException>(() => CoreNpmManifest.ValidateLock(locked));
    }

    [SkippableTheory]
    [InlineData("exit", "exit 17")]
    [InlineData("timeout", "超时")]
    [InlineData("cancel", "已取消")]
    [InlineData("native", "原生模块")]
    [InlineData("hook", "安装脚本")]
    [InlineData("missing", "核心依赖不兼容")]
    public async Task NpmFailuresNeverPublishOrLeaveToolsRunning(string mode, string diagnostic)
    {
        using var dir = new TemporaryDirectory();
        var node = Environment.GetEnvironmentVariable("DANMU_TEST_NODE_EXE");
        Skip.If(node is null, "Requires Node 22");
        var project = Path.Combine(dir.Path, "host");
        var cache = Path.Combine(dir.Path, "cache");
        var publicTree = Directory.CreateDirectory(Path.Combine(project, "node_modules")).FullName;
        File.WriteAllText(Path.Combine(publicTree, "sentinel"), "unchanged");
        var pid = Path.Combine(dir.Path, "pid");
        var cli = Path.Combine(dir.Path, "npm.zip");
        using (var zip = ZipFile.Open(cli, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("bin/npm-cli.js").Open()))
            writer.Write($$"""
                const fs = require('fs'), mode = '{{mode}}';
                const action = process.argv[2];
                if (!process.argv.includes('--ignore-scripts') || process.env.NODE_OPTIONS) process.exit(19);
                if (action === 'install') {
                  fs.writeFileSync({{JsonSerializer.Serialize(pid)}}, String(process.pid));
                  console.error('registry failure: https://name:hidden@registry.npmjs.org/test?key=hidden');
                  if (mode === 'exit') process.exitCode=17;
                  else if (mode === 'cancel' || mode === 'timeout') setInterval(()=>{}, 5000);
                  else fs.writeFileSync('package-lock.json', JSON.stringify({lockfileVersion:3, packages:{'':{dependencies:{fixture:'1'} } } }));
                } else if (action === 'ci') {
                  fs.mkdirSync('node_modules/fixture', {recursive:true});
                  fs.writeFileSync('node_modules/fixture/package.json', JSON.stringify({name:'fixture',version:'1.0.0',scripts:mode==='hook'?{install:'build'}:{} }));
                  if (mode !== 'missing') fs.writeFileSync('node_modules/fixture/index.js','module.exports=1');
                  if (mode === 'native') fs.writeFileSync('node_modules/fixture/module.node','unused');
                } else if (action === 'ls') console.log('{}');
                """);
        var installer = new CoreInstaller(project, cache, new Download(FixtureArchive(dir.Path, new JsonObject { ["fixture"] = "1" })),
            npmDependencies: new CoreNpmDependencySynchronizer(node!, cli, cache,
                timeout: TimeSpan.FromSeconds(mode == "timeout" ? 2 : 15)));
        var core = Path.Combine(project, Stable.ToDirectoryName());
        Directory.CreateDirectory(Path.Combine(core, "node_modules"));
        File.WriteAllText(Path.Combine(core, "node_modules", "old"), "old dep");
        File.WriteAllText(Path.Combine(core, "worker.js"), "old worker");
        var before = Snapshot(project);
        using var cancel = new CancellationTokenSource();
        var operation = installer.InstallAsync(Request(), cancellationToken: cancel.Token);
        if (mode == "cancel")
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(pid) && !operation.IsCompleted) await Task.Delay(10, wait.Token);
            cancel.Cancel();
        }
        var error = await Record.ExceptionAsync(() => operation);
        Assert.NotNull(error);
        Assert.Contains(diagnostic, error.Message);
        Assert.DoesNotContain("hidden", error.Message);
        if (mode == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(error);
        if (mode == "timeout") Assert.IsType<TimeoutException>(error);
        if (mode == "exit") Assert.Contains("registry failure", error.Message);
        Assert.Equal(before, Snapshot(project));
        Assert.Empty(Directory.GetDirectories(cache, ".npm-*"));
        var toolPid = int.Parse(File.ReadAllText(pid));
        Assert.Throws<ArgumentException>(() => { using var process = Process.GetProcessById(toolPid); });
    }

    [SkippableFact]
    public async Task MergeUsesStagedDependenciesAndRestoresOriginalOnHealthFailure()
    {
        var node = Environment.GetEnvironmentVariable("DANMU_TEST_NODE_EXE");
        Skip.If(node is null, "Requires Node 22");
        using var dir = new TemporaryDirectory();
        var project = Path.Combine(dir.Path, "host");
        var cache = Path.Combine(dir.Path, "cache");
        var installer = new CoreInstaller(project, cache, new Download(FixtureArchive(dir.Path, new JsonObject())),
            npmDependencies: new CoreNpmDependencySynchronizer(node!, Path.Combine(dir.Path, "absent.zip"), cache));
        var baseline = await installer.InstallAsync(Request());
        var original = Snapshot(baseline.Directory);
        var bad = Merge("""{"dependencies":{"fixture":"1"}}""");
        await Assert.ThrowsAsync<FileNotFoundException>(() => installer.InstallPreparedAsync(bad));
        Assert.False(Directory.Exists(bad.StagingDirectory));
        Assert.Equal(original, Snapshot(baseline.Directory));
        var candidate = await installer.InstallPreparedAsync(Merge("""{"dependencies":{}}"""));
        await installer.CheckBeforeStartAsync(Stable, default);
        await installer.RestorePreparedBackupAsync(Stable, candidate.BackupDirectory!);
        Assert.Equal(original, Snapshot(baseline.Directory));
        File.WriteAllText(Path.Combine(baseline.Directory, "package.json"), """{"dependencies":{"x":"1"}}""");
        Assert.Contains("声明", (await Assert.ThrowsAsync<IOException>(() => installer.CheckBeforeStartAsync(Stable, default))).Message);
        File.WriteAllText(Path.Combine(baseline.Directory, ".danmuapi-npm.json"), "{}");
        Assert.Contains("回执", (await Assert.ThrowsAsync<IOException>(() => installer.CheckBeforeStartAsync(Stable, default))).Message);

        CorePreparedInstallRequest Merge(string package)
        {
            var staging = Path.Combine(project, $".danmu_api_stable.merge-staging-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path.Combine(staging, "configs"));
            File.WriteAllText(Path.Combine(staging, "package.json"), package);
            File.WriteAllText(Path.Combine(staging, "worker.js"), "export default {};");
            File.WriteAllText(Path.Combine(staging, "configs", "globals.js"), "export const VERSION = '2.1.0';");
            File.WriteAllText(Path.Combine(staging, "configs", "envs.js"), "export const envVarConfig = {};");
            return new(Stable, staging, baseline.Manifest!, Request().CommitSha, new string('b', 40),
                [new(605, "owner/core", "feature", new string('c', 40), Request().CommitSha)]);
        }
    }

    private static CoreInstallRequest Request() => new(Stable, GithubRepositoryReference.Official("main"),
        "main", new string('a', 40), "stable", CoreInstallKind.Branch, GithubProxyCatalog.OriginalId);

    private sealed class Download(string source) : IGithubFileDownloader
    {
        public Task DownloadAsync(Uri originalUri, string proxyId, string targetPath,
            IProgress<GithubDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            File.Copy(source, targetPath);
            return Task.CompletedTask;
        }
    }
}
