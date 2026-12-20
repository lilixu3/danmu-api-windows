using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DanmuApi.App.Services;
using DanmuApi.App.ViewModels;
using DanmuApi.App.Views;
using DanmuApi.Platform;

namespace DanmuApi.Tests;

public sealed class NetworkSettingsTests
{
    [Theory]
    [InlineData("http://u%40ser:p%3Aass@proxy.test:2080/#中文", "http", "u@ser", "p:ass", 2080)]
    [InlineData("https://proxy.test", "https", "", "", 443)]
    [InlineData("socks5h://user:password@[::1]#IPv6", "socks5", "user", "password", 1080)]
    public void ImportDecodesCredentialsAndDefaults(string link, string protocol, string username, string password, int port)
    {
        var node = Assert.Single(ProxyNode.Import(link));
        Assert.Equal(protocol, node.Type); Assert.Equal(username, node.Username); Assert.Equal(password, node.Password); Assert.Equal(port, node.Port);
        Assert.DoesNotContain("p:ass", node.ToString());
    }
    [Theory]
    [InlineData("http://user:private@proxy.test:0")]
    [InlineData("http://user:private@proxy.test/path")]
    [InlineData("ss://user:private@proxy.test")]
    [InlineData("http://proxy.test\nhttps://user:private@bad.test/path")]
    public void InvalidImportIsAtomicAndDoesNotEchoCredentials(string input)
    {
        var error = Assert.Throws<FormatException>(() => ProxyNode.Import(input));
        Assert.DoesNotContain("private", error.ToString());
    }
    [Fact]
    public void VersionOneSurvivesUpgradeAndVersionTwoHasRestrictedAclAndReadback()
    {
        using var dir = new TemporaryDirectory(); var paths = Paths(dir); var store = new OutboundSettingsStore(paths);
        store.Write(OutboundSettings.Default); var original = File.ReadAllBytes(store.SettingsPath);
        var config = Config(); store.Write(config);
        Assert.Equal(original, File.ReadAllBytes(store.SettingsPath + ".v1.bak"));
        Assert.True(OutboundSettings.Equivalent(config, store.Read()));
        store.Write(config with { ConnectTimeoutMs = 4000 }); Assert.Equal(original, File.ReadAllBytes(store.SettingsPath + ".v1.bak"));
        Assert.Empty(Directory.GetFiles(store.DirectoryPath, "*.tmp-*"));
        if (OperatingSystem.IsWindows())
        {
            var acl = new DirectoryInfo(store.DirectoryPath).GetAccessControl(); Assert.True(acl.AreAccessRulesProtected);
            var permitted = new[] { WindowsIdentity.GetCurrent().User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) };
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
                if (rule.AccessControlType == AccessControlType.Allow) Assert.Contains(rule.IdentityReference, permitted);
        }
    }
    [Fact]
    public void StrictSchemaRejectsUnknownDuplicateMissingAndNullNodeFields()
    {
        var raw = JsonSerializer.Serialize(Config());
        foreach (var bad in new[] { raw.Replace("\"tls\":false", "\"tls\":true"), raw.Replace("\"tls\":false", "\"tls\":null"), raw.Replace("\"tls\":false,", ""), raw.Replace("\"password\":\"private\"", "\"password\":\"private\",\"password\":\"second\""), raw.Replace("\"tls\":false", "\"tls\":false,\"unknown\":true"), raw.Replace("\"id\":\"one\"", "\"id\":\"one/bad\"") })
        {
            using var doc = JsonDocument.Parse(bad); var error = Assert.Throws<FormatException>(() => OutboundSettings.Parse(doc.RootElement)); Assert.DoesNotContain("private", error.Message);
        }
    }
    [Fact]
    public void FrozenProxyCollectionsAndRuleOrderCannotChangeSavedMeaning()
    {
        var rules = new Dictionary<string,string> { ["aiyifan"] = "node:one", ["douban"] = "direct" }; var nodes = new List<ProxyNode> { Node() };
        var config = Config() with { Proxy = ProxySettings.Empty with { Rules = rules, Nodes = nodes } }; var frozen = OutboundSettings.Freeze(config);
        rules["douban"] = "enhanced"; nodes.Clear(); Assert.Single(frozen.Proxy!.Nodes); Assert.Equal("direct", frozen.Proxy.Rules["douban"]);
        var reordered = frozen with { Proxy = frozen.Proxy with { Rules = new Dictionary<string,string> { ["douban"] = "direct", ["aiyifan"] = "node:one" } } };
        Assert.True(OutboundSettings.Equivalent(frozen, reordered));
    }
    [AvaloniaFact]
    public async Task DynamicCatalogRulesAndDeletionPreserveCoreSourceOrderAndMissingBindings()
    {
        using var dir = new TemporaryDirectory(); var paths = PrepareCatalog(dir); var coreEnv = Path.Combine(paths.NodeProjectDirectory,"config",".env"); var original=File.ReadAllText(coreEnv);
        var service = new OutboundUiTestService(Config()); var dialogs = new RecordingDialogService { Confirmation = false };
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(Path.Combine(dir.Path,"settings.properties")), service, dialogs);
        Assert.Equal(new[]{"renamed","douban","tmdb"}, model.Sources.Take(3).Select(row=>row.Id)); Assert.DoesNotContain(model.Sources,row=>row.Id=="local");
        Assert.Contains(model.Sources,row=>row.Id=="removed" && row.SelectedRoute!.Label.Contains("已删除",StringComparison.Ordinal));
        foreach(var source in ProxySettings.EnhancedSources) Assert.Contains(model.Sources.Single(row=>row.Id==source).Routes, route=>route.Value=="enhanced");
        Assert.DoesNotContain(model.Sources.Single(row=>row.Id=="renamed").Routes, route=>route.Value=="enhanced");
        var douban=model.Sources.Single(row=>row.Id=="douban");douban.SelectedRoute=douban.Routes.Single(route=>route.Value=="enhanced");await model.SaveRouteCommand.ExecuteAsync(douban);
        Assert.True(service.Settings.Enabled);Assert.Contains("douban",service.Settings.Sources);Assert.Equal("enhanced",service.Settings.Proxy!.Rules["douban"]);Assert.Equal("private",Assert.Single(service.Settings.Proxy.Nodes).Password);
        model.SelectedNode=Assert.Single(model.Nodes);await model.DeleteNodeCommand.ExecuteAsync(null);Assert.Single(model.Nodes);
        dialogs.Confirmation=true;await model.DeleteNodeCommand.ExecuteAsync(null);Assert.Empty(service.Settings.Proxy.Nodes);Assert.Equal("node:one",service.Settings.Proxy.Rules["aiyifan"]);Assert.Equal(original,File.ReadAllText(coreEnv));
    }
    [AvaloniaTheory]
    [InlineData("", "enhanced", "enhanced")]
    [InlineData("@https://legacy.test/", "inherit", "inherit")]
    [InlineData("tmdb@https://legacy.test/", "enhanced", "inherit")]
    public void LegacyEnhancedPresentationPreservesApplicableCoreProxy(string proxy, string bahamut, string tmdb)
    {
        using var dir = new TemporaryDirectory();var paths=PrepareCatalog(dir);
        File.WriteAllText(Path.Combine(paths.NodeProjectDirectory,"config",".env"),"SOURCE_ORDER=douban,tmdb\nPROXY_URL="+proxy+"\n");
        var service=new OutboundUiTestService(OutboundSettings.Default with {Enabled=true});
        using var model=new NetworkSettingsViewModel(paths,new SettingsStore(Path.Combine(dir.Path,"settings")),service,new RecordingDialogService());
        Assert.Equal(bahamut,model.Sources.Single(row=>row.Id=="bahamut").SelectedRoute!.Value);
        Assert.Equal(tmdb,model.Sources.Single(row=>row.Id=="tmdb").SelectedRoute!.Value);
        Assert.Equal(1,service.Settings.SchemaVersion);
    }
    [AvaloniaTheory]
    [InlineData(960, false)]
    [InlineData(1280, true)]
    public void RedesignedPageAndOwnedEditorsWorkAtWindowWidths(int width, bool dark)
    {
        using var dir = new TemporaryDirectory(); var paths = PrepareCatalog(dir); var service = new OutboundUiTestService(Config());
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService { Confirmation = true });
        using var outbound = new OutboundDirectViewModel(service, new OutboundUiTestDiagnostics(), network: model);
        var view = new OutboundDirectView { DataContext = outbound };
        var window = new Window { Width = width, Height = 800, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light,
            Content = new Grid { ColumnDefinitions = new ColumnDefinitions("200,216,14,*") } };
        var grid = (Grid)window.Content;
        grid.Children.Add(new TextBlock { Text = "弹幕 API\n\n设置", Margin = new Thickness(14) });
        var categories = new TextBlock { Text = "设置分类\n\n网络设置\n来源线路与代理节点", Margin = new Thickness(14) }; Grid.SetColumn(categories, 1); grid.Children.Add(categories);
        var scroller = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }; Grid.SetColumn(scroller, 3); grid.Children.Add(scroller);
        window.Show();
        try
        {
            Layout(window);
            Assert.False(view.FindControl<Expander>("EnhancedAdvanced")!.IsExpanded);
            Assert.False(view.FindControl<ToggleSwitch>("EnabledToggle")!.IsEffectivelyVisible);
            var network = view.GetVisualDescendants().OfType<NetworkSettingsView>().Single();
            Assert.DoesNotContain(network.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "网络设置");
            Assert.DoesNotContain(network.GetVisualDescendants().OfType<ListBox>(), _ => true);
            Assert.Contains(network.GetVisualDescendants().OfType<Button>(), button => button.Classes.Contains("route-selector"));
            Assert.DoesNotContain(network.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "应用") || Equals(button.Content, "节点 / 测速"));
            AssertButtonsFit(window); SaveImage(window, $"redesign-sources-{width}");
            var row = model.Sources.Single(row => row.Id == "douban"); model.BeginRouteEdit(row);
            var routeEditor = new NetworkEditorWindow(model, NetworkEditorKind.Route) { RequestedThemeVariant = window.RequestedThemeVariant };
            _ = routeEditor.ShowDialog(window); Layout(routeEditor);
            Assert.Contains(routeEditor.FindControl<ListBox>("RouteChoices")!.Items.OfType<NetworkRouteOption>(), route => route.Value == "enhanced");
            var choices = routeEditor.FindControl<ListBox>("RouteChoices")!;
            var enhanced = choices.GetVisualDescendants().OfType<ListBoxItem>().Single(item => item.DataContext is NetworkRouteOption { Value: "enhanced" });
            Click(routeEditor, enhanced); Assert.Equal("enhanced", model.EditingSource!.SelectedRoute!.Value); Assert.NotSame(row, model.EditingSource); Assert.Equal(row.SavedRouteValue, row.SelectedRoute!.Value);
            SaveImage(routeEditor, $"redesign-route-editor-{width}"); Click(routeEditor, routeEditor.FindControl<Button>("SaveEditor")!); Layout(window);
            Assert.False(routeEditor.IsVisible); Assert.Equal("enhanced", service.Settings.Proxy!.Rules["douban"]); Assert.True(service.Settings.Enabled);
            Assert.True(outbound.Enabled);
            network.FindControl<TabControl>("NetworkTabs")!.SelectedIndex = 1; Layout(window); SaveImage(window, $"redesign-nodes-{width}");
            var add = network.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "添加节点")); Click(window, add); Layout(window);
            var editor = window.OwnedWindows.OfType<NetworkEditorWindow>().Single(); Layout(editor);
            model.NodeName = "本机测试节点"; model.NodeHost = "127.0.0.1"; model.NodePassword = "private"; model.NodeUsername = "user"; Layout(editor);
            Assert.NotEqual('\0', editor.FindControl<TextBox>("NodePasswordField")!.PasswordChar); AssertButtonsFit(editor);
            SaveImage(editor, $"redesign-node-editor-{width}"); Click(editor, editor.FindControl<Button>("SaveEditor")!); Layout(window);
            Assert.False(editor.IsVisible); Assert.Equal(2, model.Nodes.Count); Assert.Empty(model.NodePassword);
        }
        finally { foreach (var child in window.OwnedWindows.ToArray()) child.Close(); window.Close(); }
    }

    [AvaloniaFact]
    public async Task EmptyStateSearchAndFailedEditorPreserveDraftWithoutSavingUntilConfirmed()
    {
        using var dir = new TemporaryDirectory(); var service = new OutboundUiTestService();
        using var model = new NetworkSettingsViewModel(PrepareCatalog(dir), new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService());
        var view = new NetworkSettingsView { DataContext = model }; var owner = new Window { Width = 760, Height = 760, Content = view }; owner.Show();
        try
        {
            view.FindControl<TabControl>("NetworkTabs")!.SelectedIndex = 1; Layout(owner);
            Assert.True(view.FindControl<Border>("EmptyNodes")!.IsEffectivelyVisible); Assert.False(view.FindControl<ItemsControl>("NodeList")!.IsEffectivelyVisible);
            SaveImage(owner, "redesign-empty-nodes");
            model.SearchText = "豆瓣"; Assert.Equal("douban", Assert.Single(model.FilteredSources).Id);
            model.SearchText = "no-match"; Assert.False(model.HasVisibleSources); model.SearchText = "";
            var row = model.Sources.Single(row => row.Id == "douban"); model.BeginRouteEdit(row); var draft = model.EditingSource!; draft.SelectedRoute = draft.Routes.Single(route => route.Value == "enhanced"); model.EndEditor();
            model.BeginRouteEdit(row); Assert.Equal(row.SavedRouteValue, row.SelectedRoute!.Value); Assert.Empty(service.Saves);
            model.EndEditor(); model.NewNodeCommand.Execute(null); model.NodeName = "Draft"; model.NodeHost = "127.0.0.1"; model.NodePort = "0";
            await model.SaveNodeCommand.ExecuteAsync(null); Assert.False(model.LastSaveSucceeded); Assert.Contains("端口", model.EditorMessage); Assert.Empty(service.Saves);
            model.NodePort = "8080"; model.NodeUsername = "user"; model.NodePassword = "private"; service.SaveError = new IOException("injected failure");
            var editor = new NetworkEditorWindow(model, NetworkEditorKind.Node); _ = editor.ShowDialog(owner); Layout(editor);
            Click(editor, editor.FindControl<Button>("SaveEditor")!); Layout(editor);
            Assert.True(editor.IsVisible); Assert.Equal("private", model.NodePassword); Assert.Equal("Draft", model.NodeName); Assert.True(model.HasEditorMessage);
            SaveImage(editor, "redesign-save-error"); editor.Close(); Assert.Empty(model.NodePassword); Assert.Empty(model.NodeUsername);
        }
        finally { foreach (var child in owner.OwnedWindows.ToArray()) child.Close(); owner.Close(); }
    }
    [AvaloniaFact]
    public void ImportDialogIsAtomicAndClearsSecretsOnCancelAndSuccess()
    {
        using var dir = new TemporaryDirectory(); var service = new OutboundUiTestService();
        using var model = new NetworkSettingsViewModel(PrepareCatalog(dir), new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService());
        var owner = new Window { Width = 760, Height = 760 }; owner.Show();
        try
        {
            model.BeginImport(); var editor = new NetworkEditorWindow(model, NetworkEditorKind.Import); _ = editor.ShowDialog(owner); Layout(editor);
            model.ImportText = "https://user:private@proxy.test:443/#Main\nss://bad";
            Click(editor, editor.FindControl<Button>("SaveEditor")!); Layout(editor);
            Assert.True(editor.IsVisible); Assert.Empty(service.Saves); Assert.Empty(model.Nodes); Assert.True(model.HasEditorMessage); Assert.DoesNotContain("private", model.EditorMessage);
            model.ImportText = "https://user:private@proxy.test:443/#Main\nsocks5://127.0.0.1:1080/#Local";
            SaveImage(editor, "redesign-import"); Click(editor, editor.FindControl<Button>("SaveEditor")!); Layout(owner);
            Assert.False(editor.IsVisible); Assert.Equal(2, model.Nodes.Count); Assert.Empty(model.ImportText);
            model.BeginImport(); var cancel = new NetworkEditorWindow(model, NetworkEditorKind.Import); _ = cancel.ShowDialog(owner); model.ImportText = "http://user:private@proxy.test"; cancel.Close(); Assert.Empty(model.ImportText); Assert.Single(service.Saves);
        }
        finally { foreach (var child in owner.OwnedWindows.ToArray()) child.Close(); owner.Close(); }
    }

    [AvaloniaFact]
    public void CertificateWarningIsOwnedByEditorAndBlocksSavesAndClosingUntilAnswered()
    {
        using var dir = new TemporaryDirectory(); var service = new OutboundUiTestService();
        using var model = new NetworkSettingsViewModel(PrepareCatalog(dir), new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService());
        var owner = new Window { Width = 760, Height = 760 }; owner.Show();
        try
        {
            model.NewNodeCommand.Execute(null); model.NodeName = "TLS node"; model.NodeHost = "proxy.test"; model.NodeType = "https"; model.NodeSkipCertVerify = true;
            var editor = new NetworkEditorWindow(model, NetworkEditorKind.Node); _ = editor.ShowDialog(owner); Layout(editor);
            Click(editor, editor.FindControl<Button>("SaveEditor")!); Layout(editor);
            var warning = Assert.Single(editor.OwnedWindows); Assert.Equal("ProxyCertificateWarning", warning.Name); Assert.True(model.IsBusy); Assert.Empty(service.Saves);
            editor.Close(); Assert.True(editor.IsVisible); SaveImage(warning, "redesign-tls-warning"); warning.Close(false); Layout(editor);
            Assert.False(model.IsBusy); Assert.True(editor.IsVisible); Assert.Empty(service.Saves);
            Click(editor, editor.FindControl<Button>("SaveEditor")!); Layout(editor); warning = Assert.Single(editor.OwnedWindows);
            Click(warning, warning.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ConfirmInsecureTls")); Layout(owner);
            Assert.False(editor.IsVisible); Assert.True(Assert.Single(model.Nodes).SkipCertVerify); Assert.Single(service.Saves);
        }
        finally { foreach (var child in owner.OwnedWindows.ToArray()) child.Close(); owner.Close(); }
    }

    [AvaloniaFact]
    public async Task SlowSaveRejectsSecondSaveAndKeepsEditorOpenThenRetryCanSucceed()
    {
        using var dir = new TemporaryDirectory(); var service = new OutboundUiTestService();
        using var model = new NetworkSettingsViewModel(PrepareCatalog(dir), new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService());
        var completion = new TaskCompletionSource<OutboundOperationResult>(); service.SaveAction = (_, _) => completion.Task;
        var owner = new Window { Width = 760, Height = 760 }; owner.Show();
        try
        {
            var row = model.Sources.Single(row => row.Id == "douban"); model.BeginRouteEdit(row); var draft = model.EditingSource!; draft.SelectedRoute = draft.Routes.Single(route => route.Value == "enhanced");
            var editor = new NetworkEditorWindow(model, NetworkEditorKind.Route); _ = editor.ShowDialog(owner); Layout(editor);
            Click(editor, editor.FindControl<Button>("SaveEditor")!); Assert.True(model.IsBusy); Assert.False(editor.FindControl<Button>("SaveEditor")!.IsEnabled);
            editor.Close(); Assert.True(editor.IsVisible); await model.SaveRouteCommand.ExecuteAsync(row); Assert.Single(service.Saves);
            completion.SetResult(new OutboundOperationResult(false, "Injected rejected save")); Layout(editor);
            Assert.True(editor.IsVisible); Assert.Equal("enhanced", model.EditingSource!.SelectedRoute!.Value); Assert.False(model.LastSaveSucceeded); Assert.True(model.HasEditorMessage);
            service.SaveAction = null; Click(editor, editor.FindControl<Button>("SaveEditor")!); Layout(owner);
            Assert.False(editor.IsVisible); Assert.Equal("enhanced", service.Settings.Proxy!.Rules["douban"]);
        }
        finally { completion.TrySetResult(new OutboundOperationResult(false, "cleanup")); foreach (var child in owner.OwnedWindows.ToArray()) child.Close(); owner.Close(); }
    }

    [AvaloniaFact]
    public void BrokenBindingsAreVisiblePausedEnhancementAndFailuresAreNotHidden()
    {
        using var dir = new TemporaryDirectory(); var service = new OutboundUiTestService(Config() with { Enabled = false, Proxy = Config().Proxy! with { Rules = new Dictionary<string, string> { ["douban"] = "enhanced", ["tmdb"] = "node:deleted" } } });
        using var model = new NetworkSettingsViewModel(PrepareCatalog(dir), new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService());
        Assert.True(model.Sources.Single(row => row.Id == "douban").NeedsAttention);
        Assert.Contains("暂停", model.Sources.Single(row => row.Id == "douban").CurrentRoute);
        var missing = model.Sources.Single(row => row.Id == "tmdb"); Assert.True(missing.NeedsAttention); Assert.False(missing.SelectedRoute!.IsAvailable);
        service.Publish(new("failed", "Injected runtime failure", service.Settings)); Assert.True(model.IsStatusError); Assert.Contains("Injected runtime failure", model.StatusMessage);
        service.ReadError = new IOException("Injected read failure"); model.ReloadCommand.Execute(null); Assert.False(model.CanEdit); Assert.True(model.CanReload); Assert.True(model.IsMessageError);
        service.ReadError = null; model.ReloadCommand.Execute(null); Assert.True(model.CanEdit);
    }
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void NarrowTlsEditorHasNoHorizontalOverflowAndEscapeClearsDraft(bool dark)
    {
        using var dir = new TemporaryDirectory(); var service = new OutboundUiTestService();
        using var model = new NetworkSettingsViewModel(PrepareCatalog(dir), new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService());
        var owner = new Window { Width = 760, Height = 760 }; owner.Show();
        try
        {
            model.NewNodeCommand.Execute(null); model.NodeType = "socks5"; model.NodeTls = true; model.NodeUsername = "user"; model.NodePassword = "private";
            var editor = new NetworkEditorWindow(model, NetworkEditorKind.Node) { Width = 380, Height = 500, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light }; _ = editor.ShowDialog(owner); Layout(editor);
            Assert.True(model.IsTlsNode); AssertButtonsFit(editor); SaveImage(editor, $"redesign-narrow-tls-{dark}");
            editor.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Escape, "\u001b"); Layout(owner); Assert.False(editor.IsVisible); Assert.Empty(model.NodePassword); Assert.Empty(service.Saves);
        }
        finally { foreach (var child in owner.OwnedWindows.ToArray()) child.Close(); owner.Close(); }
    }
    [AvaloniaFact]
    public async Task FailedReadbackShowsPersistedRouteWhileKeepingUnsavedDraftAndSanitizesSocksCredentials()
    {
        using var dir = new TemporaryDirectory(); var service = new OutboundUiTestService();
        using var model = new NetworkSettingsViewModel(PrepareCatalog(dir), new SettingsStore(Path.Combine(dir.Path, "settings")), service, new RecordingDialogService());
        var row = model.Sources.Single(row => row.Id == "douban"); model.BeginRouteEdit(row); var draft = model.EditingSource!; draft.SelectedRoute = draft.Routes.Single(route => route.Value == "enhanced");
        service.SaveAction = (config, _) => { service.Settings = config; return Task.FromResult(new OutboundOperationResult(false, "readback failed socks5://user:private@proxy.test:1080/")); };
        await model.SaveRouteCommand.ExecuteAsync(draft);
        Assert.False(model.LastSaveSucceeded); Assert.Same(draft, model.EditingSource); Assert.NotSame(row, draft); Assert.Equal("enhanced", draft.SelectedRoute!.Value);
        Assert.Equal("enhanced", model.Sources.Single(source => source.Id == "douban").SavedRouteValue);
        Assert.DoesNotContain("private", model.EditorMessage); Assert.DoesNotContain("user:", model.EditorMessage);
    }
    private static void AssertButtonsFit(Window window)
    {
        Layout(window);
        foreach (var button in window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible))
        {
            var point = button.TranslatePoint(default, window)!.Value;
            Assert.True(point.X >= -1 && point.X + button.Bounds.Width <= window.Bounds.Width + 1, $"{button.Content}: {point.X}, {button.Bounds.Width}");
        }
    }
    private static void Click(Window window, Control control)
    {
        Layout(window); var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point); window.MouseDown(point, Avalonia.Input.MouseButton.Left); window.MouseUp(point, Avalonia.Input.MouseButton.Left); Dispatcher.UIThread.RunJobs();
    }
    private static void Layout(Window window){Dispatcher.UIThread.RunJobs();window.UpdateLayout();Dispatcher.UIThread.RunJobs();}
    private static void SaveImage(Window window,string name){var directory=Environment.GetEnvironmentVariable("DANMU_TEST_RENDER_DIRECTORY");if(string.IsNullOrEmpty(directory))return;Directory.CreateDirectory(directory);using var bitmap=new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)window.Bounds.Width,(int)window.Bounds.Height));bitmap.Render(window);bitmap.Save(Path.Combine(directory,name+".png"));}
    private static ProxyNode Node()=>new("one","本机节点","http","127.0.0.1",8080,"user","private");
    private static OutboundSettings Config()=>OutboundSettings.Default with {SchemaVersion=2,Proxy=ProxySettings.Empty with {Nodes=new[]{Node()},Rules=new Dictionary<string,string>{["aiyifan"]="node:one",["removed"]="node:deleted"}}};
    private static AppPaths Paths(TemporaryDirectory dir)=>new(Path.Combine(dir.Path,"runtime"),Path.Combine(dir.Path,"appdata"));
    private static AppPaths PrepareCatalog(TemporaryDirectory dir){var paths=Paths(dir);var configs=Path.Combine(paths.NodeProjectDirectory,"danmu_api_stable","configs");Directory.CreateDirectory(configs);File.WriteAllText(Path.Combine(configs,"envs.js"),"""
        const envVarConfig = { 'PROXY_URL': {category: 'network', type: 'text', description: 'Proxy'}, 'SOURCE_ORDER': { category: 'source', type: 'multi-select', options: ['renamed','douban','tmdb','local'], description: '来源' } };
        this.get('SOURCE_ORDER', 'douban,tmdb', 'string');
        this.get('PROXY_URL', '', 'string');
        """);Directory.CreateDirectory(Path.Combine(paths.NodeProjectDirectory,"config"));File.WriteAllText(Path.Combine(paths.NodeProjectDirectory,"config",".env"),"SOURCE_ORDER=renamed,douban,tmdb\nPROXY_URL=@https://legacy.test/\n");return paths;}
}
