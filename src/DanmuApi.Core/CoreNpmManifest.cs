using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DanmuApi.Core;

// Pass only registry dependency declarations to npm. Never expose repository scripts, workspaces,
// .npmrc, overrides or local paths to the installer, and never rewrite the upstream manifests.
internal sealed record CoreNpmManifest(JsonObject Package, JsonObject? Lock, string Fingerprint)
{
    private static readonly string[] Sections = ["dependencies", "optionalDependencies", "peerDependencies", "peerDependenciesMeta"];
    internal bool NeedsResolution => Lock is not null || Package["optionalDependencies"] is JsonObject { Count: > 0 };

    public static CoreNpmManifest Read(string core, IReadOnlyCollection<string> excluded)
    {
        var source = ReadObject(Path.Combine(core, "package.json"));
        if (source["dependencies"] is not JsonObject)
            throw new InvalidDataException("核心 package.json 缺少有效的 dependencies，无法确定生产依赖");
        if (source.TryGetPropertyValue("engines", out var engines))
        {
            if (engines is not JsonObject requirements) throw new InvalidDataException("核心 engines 必须是对象");
            if (requirements.TryGetPropertyValue("node", out var node))
            {
                if (node is not JsonValue value || !value.TryGetValue<string>(out var range))
                    throw new InvalidDataException("核心 engines.node 必须是版本范围");
                if (!NodeEngineRange.TrySatisfies(range, BundledNodeRuntime.ExpectedVersion, out var problem))
                    throw new InvalidDataException("核心与内置 Node 不兼容：" + DiagnosticRedactor.Mask(problem!));
            }
        }
        if (source.ContainsKey("workspaces") || source.ContainsKey("overrides") || File.Exists(Path.Combine(core, "npm-shrinkwrap.json")))
            throw new InvalidDataException("核心依赖不支持 workspaces、overrides 或 npm-shrinkwrap.json");

        var package = Project(source, excluded);
        var lockPath = Path.Combine(core, "package-lock.json");
        JsonObject? locked = null;
        if (File.Exists(lockPath))
        {
            locked = ReadObject(lockPath);
            ValidateLock(locked);
            var root = (JsonObject)locked["packages"]![""]!;
            if (!JsonNode.DeepEquals(Project(source, []), Project(root, [])))
                throw new InvalidDataException("核心 package-lock.json 与 package.json 的生产依赖声明不一致");
            locked["packages"]![""] = package.DeepClone();
            locked.Remove("dependencies"); // npm v2's legacy copy is not used with the v3 packages map.
            locked["lockfileVersion"] = 3;
        }
        // Fingerprint the upstream graph, not optional host settings: enabling Redis later must
        // trigger a fresh probe rather than invalidating an otherwise compatible installation.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new { dependencies = Project(source, []),
            lockHash = locked is null ? null : Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(lockPath))) });
        return new(package, locked, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    private static JsonObject Project(JsonObject source, IReadOnlyCollection<string> excluded)
    {
        var result = new JsonObject { ["name"] = "danmu-core-runtime", ["version"] = "1.0.0", ["private"] = true };
        foreach (var section in Sections)
        {
            if (!source.TryGetPropertyValue(section, out var raw)) continue;
            if (raw is not JsonObject declarations || declarations.Count > 1000)
                throw new InvalidDataException($"核心 {section} 声明无效或数量超限");
            var selected = new JsonObject();
            foreach (var (name, item) in declarations.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                SignedCoreDependencyPack.ValidatePackageName(name);
                if (section == "peerDependenciesMeta")
                {
                    if (item is not JsonObject meta || (meta.ContainsKey("optional") &&
                        (meta["optional"] is not JsonValue optional || !optional.TryGetValue<bool>(out _))))
                        throw new InvalidDataException($"依赖 {name} 的 peerDependenciesMeta 无效");
                }
                else if (item is not JsonValue value || !value.TryGetValue<string>(out var range) ||
                    string.IsNullOrWhiteSpace(range) || range.Length > 256 ||
                    !Regex.IsMatch(range, @"\A[0-9xXv*^~<>=][A-Za-z0-9 .+*^~<>=|\-]*\z", RegexOptions.CultureInvariant))
                    throw new InvalidDataException($"依赖 {name} 必须声明 npm registry 版本范围，不支持文件、URL 或 Git 依赖");
                if (!excluded.Contains(name)) selected.Add(name, item!.DeepClone());
            }
            if (selected.Count > 0) result.Add(section, selected);
        }
        return result;
    }

    internal static JsonObject ReadObject(string path)
    {
        CoreDependencyService.EnsureNoLinks(path);
        var file = new FileInfo(path);
        if (!file.Exists || file.Length is 0 or > 4194304)
            throw new InvalidDataException($"依赖清单 {file.Name} 不存在、为空或超过 4 MiB");
        using var json = JsonDocument.Parse(File.ReadAllBytes(path));
        if (json.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidDataException($"{file.Name} 必须是 JSON 对象");
        CheckUnique(json.RootElement);
        return (JsonObject)JsonNode.Parse(json.RootElement.GetRawText())!;

        static void CheckUnique(JsonElement element)
        {
            if (element.ValueKind == JsonValueKind.Array)
                foreach (var child in element.EnumerateArray()) CheckUnique(child);
            if (element.ValueKind != JsonValueKind.Object) return;
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!keys.Add(property.Name)) throw new InvalidDataException("依赖清单包含重复字段");
                CheckUnique(property.Value);
            }
        }
    }

    internal static void ValidateLock(JsonObject locked)
    {
        if (locked["lockfileVersion"] is not JsonValue version || !version.TryGetValue<int>(out var number) ||
            number is not (2 or 3) || locked["packages"] is not JsonObject packages ||
            packages[""] is not JsonObject || packages.Count > 5001)
            throw new InvalidDataException("需要有效的 npm package-lock.json v2/v3 及根包声明");
        foreach (var (path, metadata) in packages)
        {
            if (path.Length == 0) continue;
            SignedCoreDependencyPack.ValidateArchivePath(path, false);
            if (!Regex.IsMatch(path, @"\A(?:node_modules/(?:@[a-z0-9._-]+/)?[a-z0-9._-]+/)*node_modules/(?:@[a-z0-9._-]+/)?[a-z0-9._-]+\z", RegexOptions.NonBacktracking) ||
                metadata is not JsonObject pkg || pkg.ContainsKey("link") || pkg.ContainsKey("inBundle") ||
                pkg["resolved"] is not JsonValue resolved || !resolved.TryGetValue<string>(out var url) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.Host != "registry.npmjs.org" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.Query.Length != 0 ||
                pkg["integrity"] is not JsonValue digest || !digest.TryGetValue<string>(out var integrity) ||
                !Regex.IsMatch(integrity, @"\Asha(?:512|384|256)-[A-Za-z0-9+/]+=*\z"))
                throw new InvalidDataException("npm 锁文件包含非 registry 包、链接或缺少完整性摘要：" + path);
            _ = Project(pkg, []);
        }
    }
}
