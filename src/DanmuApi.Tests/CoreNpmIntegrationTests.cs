using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using DanmuApi.Core;
using DanmuApi.Platform;
using DanmuApi.Runtime;
using Xunit.Abstractions;

namespace DanmuApi.Tests;

public sealed class CoreNpmIntegrationTests(ITestOutputHelper output)
{
    private const string Legacy = "88dddea52ac8a540823b69f07cd188e09f9c7368";
    private const string Merged = "43f13338a565cb4f7dff01e3b013cf18714c7548";
    private const ManagedCoreVariant Stable = ManagedCoreVariant.Stable;

    [SkippableFact]
    public async Task RealCoreUpgradeAndRollbackWithBundledTools()
    {
        var samples = Environment.GetEnvironmentVariable("DANMU_TEST_NPM_SAMPLES");
        var baseline = Environment.GetEnvironmentVariable("DANMU_TEST_BASE_BUNDLE");
        Skip.If(samples is null || baseline is null, "Requires pinned upstream snapshots, Node 22.23.2 runtime bundle and public npm access");
        using var dir = new TemporaryDirectory();
        var paths = new AppPaths(dir.Path, Path.Combine(dir.Path, "settings"));
        BundledRuntimePreparer.Prepare(baseline!, paths);
        var project = paths.NodeProjectDirectory;
        var node = Path.Combine(paths.RuntimeDirectory, "node.exe");
        var download = new Archive(Path.Combine(samples!, "core1223", "core.zip"));
        var original = new CoreInstaller(project, paths.CoreCacheDirectory, download);
        var legacy = await original.InstallAsync(Request(Legacy));
        Assert.Equal("1.22.3", legacy.Version);
        await StartStopAsync("baseline runtime / 1.22.3");
        var published = Environment.GetEnvironmentVariable("DANMU_TEST_PUBLISHED_BUNDLE");
        var npm = Path.Combine(samples!, "npm-cli.zip");
        if (published is not null)
        {
            BundledRuntimePreparer.Prepare(published, paths);
            npm = Path.Combine(paths.RuntimeDirectory, "npm-cli.zip");
            Assert.True(File.Exists(npm));
            Assert.Equal(Legacy, original.Inspect(Stable).Manifest!.CommitSha);
        }
        var sharedDanAny = Version(project, "@dan-uni/dan-any");
        var sharedUndici = Version(project, "undici");
        var installer = new CoreInstaller(project, paths.CoreCacheDirectory, download,
            npmDependencies: new CoreNpmDependencySynchronizer(node, npm, paths.CoreCacheDirectory));
        await installer.CheckBeforeStartAsync(Stable, default);
        download.Source = Path.Combine(samples!, "merged605", "core.zip");
        var candidate = await installer.InstallUpdateCandidateAsync(Request(Merged), legacy.Manifest!, new Log(output));
        var upgraded = candidate.Installation;
        Assert.Equal("1.22.5", upgraded.Version);
        await installer.CheckBeforeStartAsync(Stable, default);
        await CheckPluginAsync(node, upgraded.Directory);
        await StartStopAsync("#605 / 1.22.5");
        await installer.ConfirmPreparedBackupAsync(Stable, candidate.BackupDirectory);
        var history = Assert.Single(installer.GetHistory(Stable));
        var restored = await installer.RestoreHistoryAsync(Stable, history.Id);
        Assert.Equal("1.22.3", restored.Version);
        Assert.False(Directory.Exists(Path.Combine(restored.Directory, "node_modules")));
        await installer.CheckBeforeStartAsync(Stable, default);
        await StartStopAsync("rollback / 1.22.3");
        var newer = installer.GetHistory(Stable).Single(h => h.Manifest.CommitSha == Merged);
        await installer.RestoreHistoryAsync(Stable, newer.Id);
        await CheckPluginAsync(node, upgraded.Directory);
        var before = Snapshot(upgraded.Directory);
        var baselineManifest = installer.Inspect(Stable).Manifest!;
        download.Source = FixtureArchive(dir.Path, new JsonObject { ["ms"] = "999999.0.0" });
        var failure = await Assert.ThrowsAsync<IOException>(() => installer.InstallUpdateCandidateAsync(
            Request(new string('a', 40)), baselineManifest, new Log(output)));
        Assert.Contains("ETARGET", failure.Message);
        Assert.Contains("exit 1", failure.Message);
        Assert.Equal(before, Snapshot(upgraded.Directory));
        await installer.CheckBeforeStartAsync(Stable, default);
        await StartStopAsync("npm ETARGET / unchanged 1.22.5");
        Assert.Equal(sharedDanAny, Version(project, "@dan-uni/dan-any"));
        Assert.Equal(sharedUndici, Version(project, "undici"));

        async Task StartStopAsync(string description)
        {
            int port;
            using (var listener = new TcpListener(IPAddress.Loopback, 0))
            {
                listener.Start();
                port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            await using var supervisor = new NodeSupervisor(new RuntimeHealthClient(), new WindowsProcessTerminator());
            var timer = Stopwatch.StartNew();
            var state = await supervisor.StartAsync(new StartConfig(node, project, port, "127.0.0.1",
                IdentityFile: paths.IdentityFile, StartupTimeout: TimeSpan.FromSeconds(90)));
            output.WriteLine($"{description}: {state.State}, port={port}, {timer.ElapsedMilliseconds}ms");
            Assert.True(state.State == DesktopRuntimeState.Running, DiagnosticRedactor.Mask(state.FailureReason ?? state.State.ToString()));
            Assert.Equal(DesktopRuntimeState.Stopped, (await supervisor.StopAsync("integration")).State);
            Assert.False(supervisor.HasOwnedProcess);
        }
    }

    [SkippableFact]
    public async Task RealLockedGraphChangesAndIntegrityFailureDoNotMixPrivateTrees()
    {
        var baseline = Environment.GetEnvironmentVariable("DANMU_TEST_BASE_BUNDLE");
        var tools = Environment.GetEnvironmentVariable("DANMU_TEST_PUBLISHED_BUNDLE") ??
            Environment.GetEnvironmentVariable("DANMU_TEST_NPM_SAMPLES");
        Skip.If(tools is null || baseline is null, "Requires bundled npm, Node and registry access");
        using var dir = new TemporaryDirectory();
        var project = Path.Combine(dir.Path, "host 测试");
        var cache = Path.Combine(dir.Path, "cache");
        var download = new Archive(Prepare("2.1.2", false, 2));
        var node = Path.Combine(baseline!, "node.exe");
        CoreInstaller Installer(string tool) => new(project, cache, download,
            npmDependencies: new CoreNpmDependencySynchronizer(node, Path.Combine(tools!, tool), cache));
        var installer = Installer("npm-cli.zip");
        var progress = new Log(output);
        var first = await installer.InstallAsync(Request(Legacy), progress);
        var core = first.Directory;
        Assert.Equal("2.1.2", Version(core, "ms"));
        Assert.False(Directory.Exists(Path.Combine(core, "node_modules", "pako")));
        download.Source = Prepare("2.1.3", true, 3);
        await installer.InstallAsync(Request(Merged), progress);
        Assert.Equal("2.1.3", Version(core, "ms"));
        Assert.Equal("2.1.0", Version(core, "pako"));
        await Installer("not-present.zip").InstallAsync(Request(new string('b', 40)), progress);
        Assert.Equal("2.1.3", Version(core, "ms"));
        download.Source = Prepare("2.1.3", false, 3);
        await installer.InstallAsync(Request(new string('c', 40)), progress);
        Assert.Equal("2.1.3", Version(core, "ms"));
        Assert.False(Directory.Exists(Path.Combine(core, "node_modules", "pako")));
        var before = Snapshot(core);
        download.Source = Prepare("2.1.2", false, 3, corrupt: true);
        var failure = await Assert.ThrowsAsync<IOException>(() => installer.InstallAsync(Request(new string('d', 40)), progress));
        Assert.Contains("EINTEGRITY", failure.Message);
        Assert.Equal(before, Snapshot(core));
        await installer.CheckBeforeStartAsync(Stable, default);
        File.AppendAllText(Path.Combine(core, "node_modules", "ms", "index.js"), "// modified");
        await Assert.ThrowsAsync<IOException>(() => installer.CheckBeforeStartAsync(Stable, default));
        download.Source = Prepare("2.1.3", false, 3);
        await installer.InstallAsync(Request(new string('c', 40)) with { Kind = CoreInstallKind.Reinstall }, progress);
        await installer.CheckBeforeStartAsync(Stable, default);
        Assert.DoesNotContain("// modified", File.ReadAllText(Path.Combine(core, "node_modules", "ms", "index.js")));

        string Prepare(string version, bool add, int format, bool corrupt = false)
        {
            const string old = "sha512-sGkPx+VjMtmA6MX27oA4FBFELFCZZ4S4XqeGOXCv68tT+jb3vk/RyaKWP0PTKyWtmLSM0b+adUTEvbs1PEaH2w==";
            const string next = "sha512-6FlzubTLZG3J2a/NVCAleEhjzq5oxgHyaCU9yYXvcLsvoVaHJq/s5xXI6/XXP6tz7R9xAOtHnSO/tXtF3WRTlA==";
            var dependencies = new JsonObject { ["ms"] = "^2.1.2" };
            var packages = new JsonObject { ["node_modules/ms"] = Entry("ms", version,
                corrupt ? old.Replace("sGk", "aGk") : version == "2.1.2" ? old : next) };
            if (add)
            {
                dependencies["pako"] = "2.1.0";
                packages["node_modules/pako"] = Entry("pako", "2.1.0",
                    "sha512-w+eufiZ1WuJYgPXbV/PO3NCMEc3xqylkKHzp8bxp1uW4qaSNQUkwmLLEc3kKsfz8lpV1F8Ht3U1Cm+9Srog2ug==");
            }
            packages[""] = new JsonObject { ["dependencies"] = dependencies.DeepClone() };
            return FixtureArchive(dir.Path, dependencies, new JsonObject { ["lockfileVersion"] = format, ["packages"] = packages });
        }

        static JsonObject Entry(string name, string version, string integrity) => new()
        {
            ["version"] = version, ["integrity"] = integrity,
            ["resolved"] = $"https://registry.npmjs.org/{name}/-/{name}-{version}.tgz",
        };
    }

    internal static string[] Snapshot(string root) => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(p => Path.GetRelativePath(root, p) + ":" +
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p)))).ToArray();

    internal static string FixtureArchive(string root, JsonObject dependencies, JsonObject? locked = null)
    {
        var file = Path.Combine(root, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(file, ZipArchiveMode.Create);
        Add("package.json", new JsonObject { ["dependencies"] = dependencies }.ToJsonString());
        if (locked is not null) Add("package-lock.json", locked.ToJsonString());
        Add("danmu_api/worker.js", "export default {};" + new string(' ', 2048));
        Add("danmu_api/configs/globals.js", "export const VERSION = '2.0.0';");
        Add("danmu_api/configs/envs.js", "export const envVarConfig = {};");
        return file;

        void Add(string name, string text)
        {
            using var writer = new StreamWriter(zip.CreateEntry("fixture/" + name, CompressionLevel.NoCompression).Open());
            writer.Write(text);
        }
    }

    private async Task CheckPluginAsync(string node, string core)
    {
        var names = new[] { "@dan-uni/dan-any", "@ani-uni/dan-any", "undici" };
        var shared = Path.GetDirectoryName(core)!;
        var hasPrivate = Directory.Exists(Path.Combine(core, "node_modules"));
        var tree = hasPrivate ? core : shared;
        foreach (var name in names)
            output.WriteLine($"{(hasPrivate ? "private" : "public")}: {name}@{Version(tree, name)}");
        Assert.Equal("3.6.6", Version(tree, "@dan-uni/dan-any"));
        Assert.Equal("3.6.6", Version(tree, "@ani-uni/dan-any"));
        Assert.Equal("7.30.5", Version(tree, "undici"));
        var resolution = hasPrivate
            ? "for (const name of ['@dan-uni/dan-any','@ani-uni/dan-any','undici']) assert.ok(import.meta.resolve(name).startsWith(pathToFileURL(process.cwd()+'/node_modules/').href));"
            : "for (const name of ['@dan-uni/dan-any','@ani-uni/dan-any','undici']) assert.ok(import.meta.resolve(name).length > 0);";
        var script = "import { timelineLiteSync } from '@dan-uni/dan-any/lite/plugins/timeline';\n" +
            "import { pathToFileURL } from 'node:url';\n" +
            "import assert from 'node:assert/strict';\n" + resolution + "\n" +
            "assert.deepEqual(timelineLiteSync([]).records, []);";
        var start = new ProcessStartInfo(node) { WorkingDirectory = core, UseShellExecute = false,
            RedirectStandardError = true, CreateNoWindow = true };
        start.ArgumentList.Add("--input-type=module");
        start.ArgumentList.Add("-e");
        start.ArgumentList.Add(script);
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
        Assert.True(process.ExitCode == 0, DiagnosticRedactor.Mask(await errors));
    }

    private static string Version(string root, string name) => CoreNpmManifest.ReadObject(
        Path.Combine(root, "node_modules", name, "package.json"))["version"]!.GetValue<string>();

    private static CoreInstallRequest Request(string sha) => new(Stable, GithubRepositoryReference.Official("main"),
        "main", sha, "stable", CoreInstallKind.Branch, GithubProxyCatalog.OriginalId);

    private sealed class Archive(string source) : IGithubFileDownloader
    {
        public string Source { get; set; } = source;
        public Task DownloadAsync(Uri originalUri, string proxyId, string targetPath,
            IProgress<GithubDownloadProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            File.Copy(Source, targetPath);
            return Task.CompletedTask;
        }
    }

    private sealed class Log(ITestOutputHelper writer) : IProgress<CoreInstallProgress>
    {
        public void Report(CoreInstallProgress value) => writer.WriteLine(value.Detail);
    }
}
