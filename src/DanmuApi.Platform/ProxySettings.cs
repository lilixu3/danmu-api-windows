using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DanmuApi.Platform;

public sealed record ProxyNode(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("host")] string Host,
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("username")] string Username = "",
    [property: JsonPropertyName("password")] string Password = "",
    [property: JsonPropertyName("tls")] bool Tls = false,
    [property: JsonPropertyName("tlsServerName")] string TlsServerName = "",
    [property: JsonPropertyName("skipCertVerify")] bool SkipCertVerify = false)
{
    public override string ToString() => Name;
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(Id) || Id.Length > 100 || Id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw new FormatException("Invalid node ID.");
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 200 || Name.Any(char.IsControl)) throw new FormatException("Invalid node name.");
        if (Type is not ("http" or "https" or "socks5")) throw new FormatException("Supported protocols: HTTP, HTTPS, SOCKS5.");
        if (string.IsNullOrWhiteSpace(Host) || Host.Length > 253 || Host.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "/@?#\\".Contains(c))) throw new FormatException("Invalid proxy host.");
        var host = Host.Trim('[', ']');
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown) throw new FormatException("Invalid proxy host.");
        if (Port is < 1 or > 65535) throw new FormatException("Port must be 1..65535.");
        if (Username is null || Password is null || new[] { Username, Password }.Any(v => Encoding.UTF8.GetByteCount(v) > 255 || v.Any(c => c is '\r' or '\n' or '\0'))) throw new FormatException("Invalid proxy credentials.");
        if (Password.Length > 0 && Username.Length == 0) throw new FormatException("A password requires a username.");
        if (TlsServerName is null || TlsServerName.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || "/@?#:\\".Contains(c)) || TlsServerName.Length > 253) throw new FormatException("Invalid TLS server name.");
        if (Type == "http" && Tls) throw new FormatException("HTTP 节点不能使用 SOCKS5 TLS 选项。");
        if (Type != "https" && !(Type == "socks5" && Tls) && (TlsServerName.Length > 0 || SkipCertVerify)) throw new FormatException("TLS options require HTTPS or SOCKS5 over TLS.");
    }
    public static IReadOnlyList<ProxyNode> Import(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) > 262144) throw new FormatException("Import exceeds 256 KiB.");
        var result = new List<ProxyNode>();
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim(); if (line.Length == 0) continue;
            try
            {
                var uri = new Uri(line.Replace("socks5h://", "socks5://").Replace("socks://", "socks5://"));
                if (uri.Scheme is not ("http" or "https" or "socks5") || uri.Query.Length != 0 || uri.AbsolutePath is not ("" or "/")) throw new FormatException();
                var auth = uri.UserInfo.Split(':', 2);
                var name = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));
                var node = new ProxyNode(Guid.NewGuid().ToString("N"), name.Length > 0 ? name : uri.Host, uri.Scheme, uri.Host.Trim('[', ']'),
                    uri.Port >= 0 ? uri.Port : uri.Scheme == "https" ? 443 : uri.Scheme == "http" ? 80 : 1080,
                    Uri.UnescapeDataString(auth[0]), auth.Length > 1 ? Uri.UnescapeDataString(auth[1]) : "");
                node.Validate(); result.Add(node);
                if (result.Count > 1000) throw new FormatException();
            }
            catch (Exception e) when (e is FormatException or ArgumentException) { throw new FormatException($"Invalid proxy link at line {i + 1}. Supported: HTTP, HTTPS, SOCKS5."); }
        }
        if (result.Count == 0) throw new FormatException("Enter at least one proxy link.");
        return result;
    }
}

public sealed record ProxySettings(
    [property: JsonPropertyName("enabled")] bool Enabled,
    [property: JsonPropertyName("routeVersion")] int RouteVersion,
    [property: JsonPropertyName("defaultRoute")] string DefaultRoute,
    [property: JsonPropertyName("nodes")] IReadOnlyList<ProxyNode> Nodes,
    [property: JsonPropertyName("rules")] IReadOnlyDictionary<string, string> Rules)
{
    public static ProxySettings Empty => new(true, 2, "inherit", Array.Empty<ProxyNode>(), new Dictionary<string, string>());
    public static readonly string[] EnhancedSources = ["bahamut", "tmdb", "dandan", "animeko", "douban"];
    public void Validate()
    {
        if (RouteVersion != 2 || DefaultRoute != "inherit" || Nodes is null || Rules is null || Nodes.Count > 1000 || Rules.Count > 1000) throw new FormatException("Invalid routing configuration.");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in Nodes) { if (node is null) throw new FormatException("Invalid node."); node.Validate(); if (!ids.Add(node.Id)) throw new FormatException("Duplicate proxy node ID."); }
        foreach (var (source, route) in Rules)
        {
            if (string.IsNullOrWhiteSpace(source) || source.Length > 100 || source.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-')) || source == "local") throw new FormatException("Invalid source rule.");
            if (route is not ("inherit" or "direct" or "enhanced") && !(route?.StartsWith("node:", StringComparison.Ordinal) == true && route.Length is > 5 and <= 105)) throw new FormatException("Invalid source route.");
            if (route?.StartsWith("node:", StringComparison.Ordinal) == true && route[5..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw new FormatException("Invalid route node ID.");
            if (route == "enhanced" && !EnhancedSources.Contains(source)) throw new FormatException("This source does not support enhanced direct.");
        }
    }
    public static bool Equivalent(ProxySettings? left, ProxySettings? right) => ReferenceEquals(left, right) ||
        left is not null && right is not null && left.Enabled == right.Enabled && left.RouteVersion == right.RouteVersion &&
        left.DefaultRoute == right.DefaultRoute && left.Nodes.OrderBy(n => n.Id, StringComparer.Ordinal).SequenceEqual(right.Nodes.OrderBy(n => n.Id, StringComparer.Ordinal)) &&
        left.Rules.Count == right.Rules.Count && left.Rules.All(pair => right.Rules.TryGetValue(pair.Key, out var value) && pair.Value == value);
    public static ProxySettings Parse(JsonElement root)
    {
        Strict(root, ["enabled", "routeVersion", "defaultRoute", "nodes", "rules"]);
        if (root.GetProperty("nodes").ValueKind != JsonValueKind.Array || root.GetProperty("rules").ValueKind != JsonValueKind.Object) throw new FormatException("Invalid proxy settings.");
        foreach (var node in root.GetProperty("nodes").EnumerateArray()) Strict(node, ["id", "name", "type", "host", "port", "username", "password", "tls", "tlsServerName", "skipCertVerify"]);
        var keys = new HashSet<string>();
        foreach (var rule in root.GetProperty("rules").EnumerateObject()) if (!keys.Add(rule.Name)) throw new FormatException("Duplicate source rule.");
        try { var parsed = root.Deserialize<ProxySettings>() ?? throw new FormatException("Missing proxy settings."); parsed.Validate(); return parsed; }
        catch (JsonException) { throw new FormatException("Invalid proxy settings field type."); }
    }
    private static void Strict(JsonElement root, string[] allowed)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new FormatException("Expected object.");
        var names = new HashSet<string>();
        foreach (var field in root.EnumerateObject()) if (!names.Add(field.Name) || !allowed.Contains(field.Name)) throw new FormatException("Unknown or duplicate proxy field.");
        if (names.Count != allowed.Length) throw new FormatException("Missing proxy field.");
    }
    public OutboundSettings WithRoute(OutboundSettings settings, string source, string route)
    {
        var rules = new Dictionary<string, string>(Rules, StringComparer.Ordinal) { [source] = route };
        var sources = settings.Sources.ToList();
        if (route?.StartsWith("node:", StringComparison.Ordinal) == true && route[5..].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))) throw new FormatException("Invalid route node ID.");
            if (route == "enhanced" && !sources.Contains(source)) sources.Add(source);
        var result = settings with { SchemaVersion = 2, Proxy = this with { Enabled = true, Rules = rules }, Sources = sources.AsReadOnly(), Enabled = settings.Enabled || route == "enhanced" };
        OutboundSettings.Validate(result); return result;
    }
}

internal static class NetworkSettingsSecurity
{
    public static void Protect(string directory)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Network credentials require Windows file protection.");
        for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Network settings cannot use reparse paths.");
        var owner = WindowsIdentity.GetCurrent().User ?? throw new IOException("Current Windows identity unavailable.");
        var acl = new DirectorySecurity(); acl.SetOwner(owner); acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { owner, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(directory).SetAccessControl(acl);
        var actual = new DirectoryInfo(directory).GetAccessControl();
        if (!actual.AreAccessRulesProtected || actual.GetOwner(typeof(SecurityIdentifier))?.Equals(owner) != true) throw new IOException("Network settings ACL verification failed.");
        foreach (FileSystemAccessRule rule in actual.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            if (rule.AccessControlType == AccessControlType.Allow && !acl.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Any(a => a.IdentityReference.Equals(rule.IdentityReference))) throw new IOException("Network settings ACL grants another account access.");
    }
}
