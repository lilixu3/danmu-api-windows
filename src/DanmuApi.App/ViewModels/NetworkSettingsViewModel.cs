using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DanmuApi.App.Services;
using DanmuApi.Core;
using DanmuApi.Platform;
using DanmuApi.Runtime;

namespace DanmuApi.App.ViewModels;

public sealed record NetworkRouteOption(string Value, string Label, string Description = "", bool IsAvailable = true, NetworkNodeRow? Node = null)
{
    public override string ToString() => Label;
}

public sealed partial class NetworkSourceRow : ObservableObject
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string State { get; init; }
    public required IReadOnlyList<NetworkRouteOption> Routes { get; init; }
    public string SavedRouteValue { get; init; } = "inherit";
    public string CurrentRoute { get; init; } = "";
    public string RouteDescription { get; init; } = "";
    public bool NeedsAttention { get; init; }
    public bool SupportsEnhanced => ProxySettings.EnhancedSources.Contains(Id);
    public bool HasRouteChanges => SelectedRoute is not null && SelectedRoute.Value != SavedRouteValue;
    public bool CanSaveRoute => HasRouteChanges || NeedsAttention;
    [ObservableProperty] private NetworkRouteOption? _selectedRoute;
    partial void OnSelectedRouteChanged(NetworkRouteOption? value) { OnPropertyChanged(nameof(HasRouteChanges)); OnPropertyChanged(nameof(CanSaveRoute)); }
}

public sealed partial class NetworkNodeRow(ProxyNode node) : ObservableObject
{
    public ProxyNode Node { get; } = node;
    public string Name => Node.Name;
    public string Endpoint => $"{Node.Host}:{Node.Port}";
    public string Protocol => Node.Type.ToUpperInvariant() + (Node.Type == "socks5" && Node.Tls ? " + TLS" : "");
    public string SecurityNote => Node.SkipCertVerify ? "代理证书验证已关闭" : "";
    public bool HasSecurityWarning => Node.SkipCertVerify;
    [ObservableProperty] private bool _isChecking;
    [ObservableProperty] private ProxyNodeCheckResult? _result;
    [ObservableProperty] private string _checkState = "未测速";
    public bool CanCheck => !IsChecking;
    public bool IsCheckSuccess => !IsChecking && Result?.Succeeded == true;
    public bool IsCheckFailure => !IsChecking && Result?.Succeeded == false;
    public string Detail => IsChecking ? "正在通过此节点请求 HTTPS 检测站…" : Result is null ? "仅手动检测，不会自动联网。" : Result.Diagnostic;
    public string CheckedTime => Result is null ? "" : $"{Result.CheckedAt:HH:mm:ss} 检测";
    partial void OnIsCheckingChanged(bool value) => NotifyCheck();
    partial void OnResultChanged(ProxyNodeCheckResult? value) => NotifyCheck();
    private void NotifyCheck()
    {
        OnPropertyChanged(nameof(CanCheck)); OnPropertyChanged(nameof(IsCheckSuccess)); OnPropertyChanged(nameof(IsCheckFailure)); OnPropertyChanged(nameof(Detail)); OnPropertyChanged(nameof(CheckedTime));
    }
}

public sealed partial class NetworkSettingsViewModel : ViewModelBase, IDisposable
{
    private readonly AppPaths _paths;
    private readonly ISettingsStore _settings;
    private readonly IOutboundDirectService _outbound;
    private readonly IUiDialogService _dialogs;
    private string? _editingId;
    private bool _disposed;
    private readonly IProxyNodeProbeService _probes;
    private readonly SemaphoreSlim _probeSlots = new(3, 3);
    private readonly Dictionary<NetworkNodeRow, CancellationTokenSource> _checks = [];
    [ObservableProperty] private bool _isCheckingAll;
    [ObservableProperty] private int _activeChecks;
    [ObservableProperty] private string _nodeSearchText = "";
    public ObservableCollection<NetworkNodeRow> NodeRows { get; } = [];
    public ObservableCollection<NetworkNodeRow> FilteredNodes { get; } = [];
    public bool HasFilteredNodes => FilteredNodes.Count > 0;
    public bool CanCheckAll => CanCheckRouteNodes && HasFilteredNodes;
    public bool CanCheckRouteNodes => CanEdit && HasNodes && !IsCheckingAll && ActiveChecks == 0;
    public bool HasActiveChecks => ActiveChecks > 0;
    public string CheckSummary => HasActiveChecks ? $"正在测速 {ActiveChecks} 个节点 · 最多 3 个并行" : $"{NodeRows.Count(row => row.Result?.Succeeded == true)} 个可用 · {NodeRows.Count(row => row.Result?.Succeeded == false)} 个失败 · {NodeRows.Count(row => row.Result is null)} 个未测";
    partial void OnNodeSearchTextChanged(string value) => FilterNodes();
    partial void OnIsCheckingAllChanged(bool value) => NotifyChecks();
    partial void OnActiveChecksChanged(int value) => NotifyChecks();
    private void NotifyChecks() { OnPropertyChanged(nameof(CanCheckAll)); OnPropertyChanged(nameof(CanCheckRouteNodes)); OnPropertyChanged(nameof(HasActiveChecks)); OnPropertyChanged(nameof(CheckSummary)); }
    private void FilterNodes()
    {
        FilteredNodes.Clear();
        var query = NodeSearchText.Trim();
        foreach (var row in NodeRows.Where(row => query.Length == 0 || row.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Endpoint.Contains(query, StringComparison.OrdinalIgnoreCase))) FilteredNodes.Add(row);
        OnPropertyChanged(nameof(HasFilteredNodes)); OnPropertyChanged(nameof(CanCheckAll));
    }
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task CheckNodeAsync(NetworkNodeRow? row)
    {
        if (_disposed || !CanEdit || row is null || row.IsChecking || !NodeRows.Contains(row)) return;
        using var stop = new CancellationTokenSource(); _checks.Add(row, stop);
        row.IsChecking = true; row.CheckState = "等待测速…"; ActiveChecks++;
        var entered = false;
        try
        {
            await _probeSlots.WaitAsync(stop.Token); entered = true; row.CheckState = "测速中…";
            var result = await _probes.CheckAsync(row.Node, stop.Token);
            stop.Token.ThrowIfCancellationRequested();
            if (!_disposed && NodeRows.Contains(row))
            { row.Result = result; row.CheckState = result.Succeeded ? $"{result.DurationMs} ms" : "不可用"; }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { row.CheckState = "已取消"; row.Result = null; }
        catch (Exception) { row.Result = new(false, 0, "测速组件异常，未改为直连。请重试或重新准备运行环境。", DateTimeOffset.Now); row.CheckState = "检测失败"; }
        finally
        {
            if (entered) _probeSlots.Release();
            _checks.Remove(row); row.IsChecking = false; ActiveChecks--; NotifyChecks();
        }
    }
    [RelayCommand]
    private async Task CheckAllNodesAsync()
    {
        if (!CanCheckAll) return;
        await CheckSnapshotAsync(FilteredNodes.ToArray());
    }
    [RelayCommand]
    private async Task CheckAllRouteNodesAsync()
    {
        if (CanCheckRouteNodes) await CheckSnapshotAsync(NodeRows.ToArray());
    }
    private async Task CheckSnapshotAsync(NetworkNodeRow[] rows)
    {
        IsCheckingAll = true;
        try { await Task.WhenAll(rows.Select(CheckNodeAsync)); }
        finally { IsCheckingAll = false; }
    }
    [RelayCommand]
    private void CancelChecks() { foreach (var check in _checks.Values.ToArray()) check.Cancel(); }

    [ObservableProperty] private string _statusMessage = "正在读取应用状态。";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isConfigurationLoaded;
    [ObservableProperty] private bool _isStatusError;
    [ObservableProperty] private bool _isMessageError;
    partial void OnIsConfigurationLoadedChanged(bool value) { OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanEditSelected)); OnPropertyChanged(nameof(ShowEmptyNodes)); NotifyChecks(); }
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private string _editorMessage = "";
    [ObservableProperty] private bool _lastSaveSucceeded;
    [ObservableProperty] private string _searchText = "";
    public bool HasMessage => Message.Length > 0;
    public bool HasEditorMessage => EditorMessage.Length > 0;
    public bool HasNodes => Nodes.Count > 0;
    public bool ShowEmptyNodes => IsConfigurationLoaded && !HasNodes;
    public bool HasVisibleSources => FilteredSources.Count > 0;
    public string SourceCount => $"{Sources.Count} 个来源";
    public string NodeCount => $"{Nodes.Count} 个节点";
    public string NodeEditorTitle => _editingId is null ? "添加代理节点" : "编辑代理节点";
    public ObservableCollection<NetworkSourceRow> FilteredSources { get; } = [];
    partial void OnMessageChanged(string value) => OnPropertyChanged(nameof(HasMessage));
    partial void OnEditorMessageChanged(string value) => OnPropertyChanged(nameof(HasEditorMessage));
    partial void OnSearchTextChanged(string value) => FilterSources();
    private void FilterSources()
    {
        FilteredSources.Clear();
        var query = SearchText.Trim();
        foreach (var row in Sources.Where(row => query.Length == 0 || row.Label.Contains(query, StringComparison.OrdinalIgnoreCase) || row.Id.Contains(query, StringComparison.OrdinalIgnoreCase))) FilteredSources.Add(row);
        OnPropertyChanged(nameof(HasVisibleSources));
    }
    [ObservableProperty] private string _catalogMessage = "";
    [ObservableProperty] private bool _isCatalogError;
    [ObservableProperty] private ProxyNode? _selectedNode;
    [ObservableProperty] private bool _isEditingNode;
    [ObservableProperty] private string _nodeName = "";
    [ObservableProperty] private string _nodeType = "http";
    [ObservableProperty] private string _nodeHost = "";
    [ObservableProperty] private string _nodePort = "8080";
    [ObservableProperty] private string _nodeUsername = "";
    [ObservableProperty] private string _nodePassword = "";
    [ObservableProperty] private bool _nodeTls;
    [ObservableProperty] private string _nodeTlsServerName = "";
    [ObservableProperty] private bool _nodeSkipCertVerify;
    [ObservableProperty] private string _importText = "";
    [ObservableProperty] private NetworkSourceRow? _editingSource;
    public void BeginRouteEdit(NetworkSourceRow row)
    {
        if (!CanEdit) return;
        EditorMessage = ""; LastSaveSucceeded = false;
        // A selection control clears SelectedItem when its ItemsSource is detached on close.
        // Keep that two-way binding on an editor-only draft, never on the displayed source row.
        EditingSource = new NetworkSourceRow
        {
            Id = row.Id, Label = row.Label, State = row.State, Routes = row.Routes,
            SavedRouteValue = row.SavedRouteValue, CurrentRoute = row.CurrentRoute,
            RouteDescription = row.RouteDescription, NeedsAttention = row.NeedsAttention,
            SelectedRoute = row.SelectedRoute ?? row.Routes.Single(route => route.Value == row.SavedRouteValue),
        };
    }
    public void BeginImport() { if (!CanEdit) return; EditorMessage = ""; LastSaveSucceeded = false; ImportText = ""; }
    public void ReportEditorFailure(Exception error) { LastSaveSucceeded = false; EditorMessage = "操作失败：" + OutboundDirectViewModel.SafeText(error.Message); }
    public void EndEditor()
    {
        if (IsBusy) return;
        CancelNodeEdit(); ImportText = ""; EditingSource = null;
    }
    public ObservableCollection<NetworkSourceRow> Sources { get; } = [];
    public ObservableCollection<ProxyNode> Nodes { get; } = [];
    public IReadOnlyList<string> NodeTypes { get; } = ["http", "https", "socks5"];
    public bool IsSocksNode => NodeType == "socks5";
    public bool IsTlsNode => NodeType == "https" || IsSocksNode && NodeTls;
    partial void OnNodeTypeChanged(string value) { OnPropertyChanged(nameof(IsSocksNode)); OnPropertyChanged(nameof(IsTlsNode)); }
    partial void OnNodeTlsChanged(bool value) => OnPropertyChanged(nameof(IsTlsNode));
    public bool CanEdit => !IsBusy && IsConfigurationLoaded;
    public bool CanReload => !IsBusy;
    public bool CanEditSelected => CanEdit && SelectedNode is not null;
    public NetworkSettingsViewModel(AppPaths paths, ISettingsStore settings, IOutboundDirectService outbound, IUiDialogService dialogs, IProxyNodeProbeService? probes = null)
    {
        _paths = paths; _settings = settings; _outbound = outbound; _dialogs = dialogs; _probes = probes ?? new ProxyNodeProbeService(paths);
        _outbound.Changed += OnOutboundChanged;
        Reload();
        UpdateStatus(_outbound.Snapshot);
    }
    private void OnOutboundChanged(object? sender, OutboundDirectSnapshot snapshot)
    {
        if (_disposed) return;
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) UpdateStatus(snapshot);
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => { if (!_disposed) UpdateStatus(snapshot); });
    }
    private void UpdateStatus(OutboundDirectSnapshot snapshot)
    {
        IsStatusError = snapshot.Status == "failed";
        StatusMessage = IsStatusError ? "网络配置应用失败：" + OutboundDirectViewModel.SafeText(snapshot.Reason)
            : !snapshot.ServiceRunning ? "弹幕服务未运行，线路配置将在服务启动时应用。"
            : snapshot.Applied ? "网络配置已应用。" : "正在等待运行中的服务应用网络配置。";
    }
    public void Dispose() { _disposed = true; CancelChecks(); _outbound.Changed -= OnOutboundChanged; }
    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanEdit)); OnPropertyChanged(nameof(CanEditSelected)); OnPropertyChanged(nameof(CanReload)); NotifyChecks();
    }
    partial void OnSelectedNodeChanged(ProxyNode? value) => OnPropertyChanged(nameof(CanEditSelected));
    private ProxySettings Proxy(OutboundSettings config) => config.Proxy ?? ProxySettings.Empty;
    [RelayCommand]
    private void Reload()
    {
        if (IsBusy) return;
        if (IsMessageError) { Message = ""; IsMessageError = false; }
        try
        {
            var config = _outbound.ReadSettings(); var proxy = Proxy(config); IsConfigurationLoaded = true;
            var selectedId = SelectedNode?.Id;
            Nodes.Clear(); foreach (var node in proxy.Nodes) Nodes.Add(node);
            var cached = NodeRows.ToArray();
            foreach (var removed in cached.Where(row => !proxy.Nodes.Contains(row.Node))) if (_checks.TryGetValue(removed, out var check)) check.Cancel();
            NodeRows.Clear(); foreach (var node in proxy.Nodes) NodeRows.Add(cached.FirstOrDefault(row => row.Node == node) ?? new NetworkNodeRow(node));
            FilterNodes(); NotifyChecks();
            SelectedNode = Nodes.FirstOrDefault(node => node.Id == selectedId);
            OnPropertyChanged(nameof(HasNodes)); OnPropertyChanged(nameof(NodeCount)); OnPropertyChanged(nameof(ShowEmptyNodes));
            var coreProxy = "";
            var known = new List<string>(); var enabled = new HashSet<string>(StringComparer.Ordinal);
            var missingCore = false;
            IsCatalogError = false;
            try
            {
                var values = _settings.Read();
                var variant = values.GetValueOrDefault("variant_override")?.Trim();
                if (string.IsNullOrEmpty(variant)) variant = DotEnvFile.ReadValue(Path.Combine(_paths.NodeProjectDirectory, "config", ".env"), "DANMU_API_VARIANT") ?? "stable";
                var coreVariant = ManagedCoreVariantExtensions.ParseManagedVariant(variant);
                missingCore = !Directory.Exists(Path.Combine(_paths.NodeProjectDirectory, coreVariant.ToDirectoryName()));
                var snapshot = new CoreEnvRepository(_paths.NodeProjectDirectory).ReadSnapshot(coreVariant);
                if (snapshot.Values.TryGetValue("PROXY_URL", out var proxyValue)) coreProxy = proxyValue.EffectiveValue ?? "";
                var order = snapshot.Definitions.Single(definition => definition.Key == "SOURCE_ORDER");
                if (snapshot.Values.TryGetValue("SOURCE_ORDER", out var state))
                    foreach (var source in (state.EffectiveValue ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)) enabled.Add(source);
                known.AddRange((state?.EffectiveValue ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
                known.AddRange(order.Options); known.AddRange(order.Sources);
                foreach (var definition in snapshot.Definitions) known.AddRange(definition.Sources);
                CatalogMessage = "来源来自当前核心配置；停用来源和暂不可用来源的线路仍会保留。";
            }
            catch (DirectoryNotFoundException) when (missingCore)
            {
                CatalogMessage = "尚未安装当前核心，暂列出增强来源和已保存规则；可先添加代理节点。";
            }
            catch (Exception error)
            {
                IsCatalogError = true;
                CatalogMessage = "来源目录读取失败（节点设置不受影响）：" + OutboundDirectViewModel.SafeText(error.Message);
                if (error is not (IOException or FormatException or InvalidOperationException or UnauthorizedAccessException)) throw;
            }
            known.AddRange(config.Sources); known.AddRange(ProxySettings.EnhancedSources); known.AddRange(proxy.Rules.Keys);
            var previousRows = Sources.ToDictionary(row => row.Id, StringComparer.Ordinal);
            Sources.Clear();
            foreach (var source in known.Where(source => source != "local" && !string.IsNullOrWhiteSpace(source)).Distinct(StringComparer.Ordinal))
            {
                var options = new List<NetworkRouteOption> { new("inherit", "沿用核心配置", "使用核心的代理规则；未配置时使用本机网络。"), new("direct", "当前网络", "绕过核心和应用代理；系统代理、VPN 或路由器策略仍可能生效。") };
                if (ProxySettings.EnhancedSources.Contains(source)) options.Add(new("enhanced", "增强直连", "优化域名解析和安全连接，不改变出口地区。保存时自动启用，连接失败不会退回普通直连。"));
                options.AddRange(proxy.Nodes.Select(node => new NetworkRouteOption("node:" + node.Id, node.Name, $"{node.Type.ToUpperInvariant()} · {node.Host}:{node.Port}", Node: NodeRows.Single(row => row.Node.Id == node.Id))));
                var route = proxy.Enabled && proxy.Rules.TryGetValue(source, out var saved) ? saved : config.Enabled && config.Sources.Contains(source) && !UsesCoreProxy(source, coreProxy) ? "enhanced" : "inherit";
                if (options.All(option => option.Value != route)) options.Add(new(route, "节点已删除（请重新选择）", "原节点已失效，请选择其他线路；不会自动回退。", false));
                var selected = options.Single(option => option.Value == route);
                var paused = route == "enhanced" && !config.Enabled;
                var draft = previousRows.TryGetValue(source, out var previous) && previous.HasRouteChanges && previous.SavedRouteValue == route
                    ? options.FirstOrDefault(option => option.Value == previous.SelectedRoute?.Value) ?? selected : selected;
                Sources.Add(new() { Id = source, Label = OutboundDirectViewModel.SourceLabel(source), State = enabled.Contains(source) ? "核心已启用" : "核心未启用或暂不可用", Routes = options, SelectedRoute = draft,
                    SavedRouteValue = route, CurrentRoute = selected.Label + (paused ? " · 已暂停" : ""), NeedsAttention = paused || !selected.IsAvailable,
                    RouteDescription = paused ? "重新选择增强直连并保存即可恢复。" : selected.Description });
            }
            FilterSources(); OnPropertyChanged(nameof(SourceCount));
        }
        catch (Exception error) { IsConfigurationLoaded = false; IsMessageError = true; Message = "读取网络设置失败：" + OutboundDirectViewModel.SafeText(error.Message); }
    }
    private static bool UsesCoreProxy(string source, string value) => value.Split(',').Any(raw =>
    {
        var entry = raw.Trim();
        return entry.Length != 0 && (entry.StartsWith(source + "@", StringComparison.Ordinal) || entry.StartsWith('@') || !entry.Contains('@') || entry.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || entry.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
    });
    [RelayCommand]
    private async Task SaveRouteAsync(NetworkSourceRow? row)
    {
        if (!CanEdit || row?.SelectedRoute is null) return;
        if (!row.SelectedRoute.IsAvailable) { LastSaveSucceeded = false; EditorMessage = "原节点已删除，请选择一条可用线路。"; return; }
        var selectedRoute = row.SelectedRoute.Value;
        await SaveAsync(config => Proxy(config).WithRoute(config, row.Id, selectedRoute));
    }
    [RelayCommand]
    private void NewNode()
    {
        if (!CanEdit) return;
        EditorMessage = ""; LastSaveSucceeded = false;
        _editingId = null; OnPropertyChanged(nameof(NodeEditorTitle)); NodeName = ""; NodeType = "http"; NodeHost = ""; NodePort = "8080";
        NodeUsername = ""; NodePassword = ""; NodeTls = false; NodeTlsServerName = ""; NodeSkipCertVerify = false; IsEditingNode = true;
    }
    [RelayCommand]
    private void EditNode()
    {
        if (!CanEdit || SelectedNode is not { } node) return;
        EditorMessage = ""; LastSaveSucceeded = false;
        _editingId = node.Id; OnPropertyChanged(nameof(NodeEditorTitle)); NodeName = node.Name; NodeType = node.Type; NodeHost = node.Host; NodePort = node.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        NodeUsername = node.Username; NodePassword = node.Password; NodeTls = node.Tls; NodeTlsServerName = node.TlsServerName; NodeSkipCertVerify = node.SkipCertVerify; IsEditingNode = true;
    }
    [RelayCommand]
    private void CancelNodeEdit() { if (!IsBusy) { IsEditingNode = false; NodeUsername = ""; NodePassword = ""; EditorMessage = ""; } }
    [RelayCommand]
    private Task SaveNodeAsync() => SaveNodeWithConfirmationAsync(() => _dialogs.ConfirmAsync("关闭代理证书验证", "该选项仅影响到代理服务器的 TLS 连接。关闭后无法验证代理身份。", "仍然保存"));

    public async Task SaveNodeWithConfirmationAsync(Func<Task<bool>> confirmInsecureTls)
    {
        if (!CanEdit) return;
        LastSaveSucceeded = false; EditorMessage = "";
        if (string.IsNullOrWhiteSpace(NodeName)) { EditorMessage = "请输入节点名称。"; return; }
        if (string.IsNullOrWhiteSpace(NodeHost)) { EditorMessage = "请输入服务器地址，不含协议前缀。"; return; }
        if (NodePassword.Length > 0 && NodeUsername.Length == 0) { EditorMessage = "填写密码时也需要填写用户名。"; return; }
        if (!int.TryParse(NodePort, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535) { EditorMessage = "端口请输入 1 到 65535 的整数。"; return; }
        var node = new ProxyNode(_editingId ?? Guid.NewGuid().ToString("N"), NodeName.Trim(), NodeType, NodeHost.Trim(), port, NodeUsername, NodePassword, IsSocksNode && NodeTls, IsTlsNode ? NodeTlsServerName.Trim() : "", IsTlsNode && NodeSkipCertVerify);
        try { node.Validate(); }
        catch (FormatException error)
        {
            EditorMessage = error.Message switch
            {
                "Invalid proxy host." => "服务器地址无效：请填写域名或 IP，不要包含协议、路径或端口。",
                "Invalid node name." => "节点名称不能超过 200 个字符，也不能包含控制字符。",
                "Invalid TLS server name." => "TLS 服务器名无效：请填写域名，不要包含协议或端口。",
                "Invalid proxy credentials." => "用户名和密码各不能超过 255 个 UTF-8 字节，也不能包含换行或空字符。",
                _ => OutboundDirectViewModel.SafeText(error.Message),
            };
            return;
        }
        if (node.SkipCertVerify)
        {
            IsBusy = true;
            try { if (!await confirmInsecureTls()) return; }
            catch (Exception error) { ReportEditorFailure(error); return; }
            finally { IsBusy = false; }
        }
        if (await SaveAsync(config => { var proxy = Proxy(config); var nodes = proxy.Nodes.Where(n => n.Id != node.Id).Append(node).ToArray(); return config with { SchemaVersion = 2, Proxy = proxy with { Nodes = nodes } }; })) CancelNodeEdit();
    }
    [RelayCommand]
    private async Task DeleteNodeAsync()
    {
        if (!CanEdit || SelectedNode is not { } node) return;
        IsBusy = true;
        try { if (!await _dialogs.ConfirmAsync("删除代理节点", "引用此节点的来源规则将保留，直到重新选路前，这些请求会明确失败。", "删除节点")) return; }
        finally { IsBusy = false; }
        await SaveAsync(config => { var proxy = Proxy(config); return config with { SchemaVersion = 2, Proxy = proxy with { Nodes = proxy.Nodes.Where(n => n.Id != node.Id).ToArray() } }; });
    }
    [RelayCommand]
    private async Task ImportNodesAsync()
    {
        if (!CanEdit) return;
        if (await SaveAsync(config => { var nodes = ImportNodeLinks(); var proxy = Proxy(config); return config with { SchemaVersion = 2, Proxy = proxy with { Nodes = proxy.Nodes.Concat(nodes).ToArray() } }; })) ImportText = "";
    }
    private IReadOnlyList<ProxyNode> ImportNodeLinks()
    {
        try { return ProxyNode.Import(ImportText); }
        catch (FormatException error)
        {
            var line = System.Text.RegularExpressions.Regex.Match(error.Message, @"line (\d+)");
            throw new FormatException(line.Success ? $"第 {line.Groups[1].Value} 行链接无效，仅支持 HTTP、HTTPS 或 SOCKS5。请检查协议、地址和端口。"
                : error.Message == "Import exceeds 256 KiB." ? "导入内容不能超过 256 KiB。" : "请输入至少一个代理节点链接。");
        }
    }
    private async Task<bool> SaveAsync(Func<OutboundSettings, OutboundSettings> change)
    {
        IsBusy = true; LastSaveSucceeded = false; EditorMessage = ""; IsMessageError = false;
        try
        {
            var candidate = change(_outbound.ReadSettings());
            var result = await _outbound.SaveAsync(candidate);
            if (!result.Succeeded) { IsMessageError = true; EditorMessage = OutboundDirectViewModel.SafeText(result.Diagnostic); Message = EditorMessage; return false; }
            Message = "已保存，服务运行时自动应用。"; LastSaveSucceeded = true;
            return true;
        }
        catch (Exception error) { IsMessageError = true; EditorMessage = "保存失败：" + OutboundDirectViewModel.SafeText(error.Message); Message = EditorMessage; return false; }
        finally
        {
            IsBusy = false;
            // Read the persisted truth even after a write/readback failure, without replacing
            // EditingSource or clearing node/import drafts in the open editor.
            var failure = IsMessageError ? Message : null;
            Reload();
            if (failure is not null && IsConfigurationLoaded) { IsMessageError = true; Message = failure; }
        }
    }
}
