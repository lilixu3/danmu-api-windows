using System.Diagnostics;
using System.Text;
using System.Text.Json;
using DanmuApi.Platform;

namespace DanmuApi.App.Services;

public sealed record ProxyNodeCheckResult(bool Succeeded, long DurationMs, string Diagnostic, DateTimeOffset CheckedAt);
public interface IProxyNodeProbeService
{
    Task<ProxyNodeCheckResult> CheckAsync(ProxyNode node, CancellationToken cancellationToken);
}

/// <summary>Explicit, isolated one-shot check; does not start the core or use a live helper session.</summary>
public sealed class ProxyNodeProbeService : IProxyNodeProbeService
{
    private readonly string _executable;
    private readonly string _script;
    public ProxyNodeProbeService(AppPaths paths) : this(Path.Combine(paths.RuntimeDirectory, "node.exe"), Path.Combine(paths.NodeProjectDirectory, "app-proxy-routing.js")) { }
    internal ProxyNodeProbeService(string executable, string script) { _executable = executable; _script = script; }
    public async Task<ProxyNodeCheckResult> CheckAsync(ProxyNode node, CancellationToken cancellationToken)
    {
        node.Validate();
        cancellationToken.ThrowIfCancellationRequested();
        if (!File.Exists(_executable) || !File.Exists(_script))
            return Failed("测速运行组件尚未准备，请先在核心页准备运行环境。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(_script)!,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        start.ArgumentList.Add(_script); start.ArgumentList.Add("--probe-node");
        // Do not let inherited preload/CA/debug settings inject code or weaken the
        // dedicated check. Credentials exist only in this child's redirected stdin.
        foreach (var key in new[] { "NODE_OPTIONS", "NODE_PATH", "NODE_EXTRA_CA_CERTS", "NODE_TLS_REJECT_UNAUTHORIZED", "SSLKEYLOGFILE", "NODE_DEBUG", "NODE_DEBUG_NATIVE" }) start.Environment.Remove(key);
        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) return Failed("无法启动节点测速组件。");
            var output = ReadBoundedAsync(process.StandardOutput, deadline.Token);
            var errors = ReadBoundedAsync(process.StandardError, deadline.Token);
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(node).AsMemory(), deadline.Token).ConfigureAwait(false);
            process.StandardInput.Close();
            await Task.WhenAll(output, errors, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            if (process.ExitCode != 0) return Failed("测速组件异常退出，请重新准备运行环境。");
            return Parse(await output.ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return Failed("测速超时（10 秒），未改为直连。"); }
        catch (OperationCanceledException) { throw; }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException)
        { return Failed("测速组件启动或响应异常，请重新准备运行环境。"); }
        finally
        {
            // Only the process created above is owned. Never enumerate/stop Node
            // belonging to the actual service or another application.
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync().ConfigureAwait(false); } }
            catch (InvalidOperationException) { /* Process.Start did not create a child. */ }
        }
    }
    private static async Task<string> ReadBoundedAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[512]; var text = new StringBuilder();
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false);
            if (count == 0) return text.ToString();
            if (text.Length + count > 4096) throw new IOException("Invalid check response size.");
            text.Append(buffer, 0, count);
        }
    }
    internal static ProxyNodeCheckResult Parse(string text)
    {
        using var document = JsonDocument.Parse(text);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 4 || !root.TryGetProperty("ok", out var ok) || ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !root.TryGetProperty("durationMs", out var duration) || duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt64(out var ms) || ms < 0 || ms > 10000
            || !root.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String || !root.TryGetProperty("status", out var status))
            return Failed("测速组件响应无效，请更新运行环境。");
        var success = ok.GetBoolean(); var name = code.GetString();
        if (success && (name != "ok" || status.ValueKind != JsonValueKind.Number || (!status.TryGetInt32(out var validatedStatus) || validatedStatus != 204) || ms == 0)) return Failed("测速结果校验失败。");
        var diagnostic = success ? "经此节点收到 HTTPS 204；延迟包含代理握手、TLS 和响应耗时。" : name switch
        {
            "timeout" => "连接超时（6 秒），未改为直连。", "cancelled" => "测速已取消。", "auth" => "代理认证失败，请检查用户名和密码。",
            "tls" => "TLS 证书或握手失败。目标网站的证书始终校验。", "refused" => "代理端口拒绝连接。", "dns" => "代理服务器域名解析失败。",
            "tunnel" => "代理隧道握手失败或无法连接检测站。", "response" => "检测站响应不完整。",
            "http" when status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var http) && http is >= 100 and <= 599 => $"检测站返回 HTTP {http}（预期 204），未跟随跳转。",
            "connection" => "代理连接失败或提前断开。", _ => "测速组件版本或节点配置无效，请更新运行环境。",
        };
        return new(success, ms, diagnostic, DateTimeOffset.Now);
    }
    private static ProxyNodeCheckResult Failed(string diagnostic) => new(false, 0, diagnostic, DateTimeOffset.Now);
}
