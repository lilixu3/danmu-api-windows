using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DanmuApi.App.Services;
using DanmuApi.App.ViewModels;
using DanmuApi.App.Views;
using DanmuApi.Core;
using DanmuApi.Platform;
using DanmuApi.Runtime;

namespace DanmuApi.Tests;

public sealed class ProxyNodeProbeTests
{
    private static ProxyNode Node(string id = "one") => new(id, "Fixture " + id, "http", "127.0.0.1", 8080, "user", "private");
    private static OutboundSettings Config(int count = 1) => OutboundSettings.Default with { SchemaVersion = 2, Proxy = ProxySettings.Empty with { Nodes = Enumerable.Range(1, count).Select(i => Node("n" + i)).ToArray() } };
    private static AppPaths Paths(TemporaryDirectory dir) => new(Path.Combine(dir.Path, "root"), Path.Combine(dir.Path, "settings"));

    [AvaloniaFact]
    public void AbsentCoreReproducesCatalogExceptionButEmptyNodesAreNotAnErrorAndRealErrorsRemain()
    {
        using var dir = new TemporaryDirectory(); var paths = Paths(dir); var service = new OutboundUiTestService(); var probe = new FakeProbe();
        Assert.Throws<DirectoryNotFoundException>(() => new CoreEnvRepository(paths.NodeProjectDirectory).ReadSnapshot(ManagedCoreVariant.Stable));
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), service, new RecordingDialogService(), probe);
        Assert.False(model.HasNodes); Assert.False(model.IsMessageError); Assert.Contains("尚未安装", model.CatalogMessage);
        var view = new NetworkSettingsView { DataContext = model }; var owner = new Window { Width = 540, Height = 640, Content = view }; owner.Show();
        try
        {
            view.FindControl<TabControl>("NetworkTabs")!.SelectedIndex = 1; Layout(owner);
            service.Publish(new("failed", "Actual helper failure", service.Settings)); Layout(owner);
            var visible = view.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text ?? "").ToArray();
            Assert.Contains("还没有代理节点", visible); Assert.DoesNotContain(visible, t => t.Contains("Actual helper failure") || t.Contains("来源目录") || t.Contains("读取失败"));
            Assert.True(model.IsStatusError); // The genuine runtime failure still exists in the source/advanced area.
            service.ReadError = new IOException("Actual broken config"); model.ReloadCommand.Execute(null); Assert.True(model.IsMessageError); Assert.Contains("Actual broken config", model.Message);
            Assert.Empty(probe.Calls);
        }
        finally { owner.Close(); }
    }
    [AvaloniaFact]
    public void MissingCatalogInsideInstalledCoreRemainsARealSourceErrorNotAnEmptyNodeFailure()
    {
        using var dir = new TemporaryDirectory(); var paths = Paths(dir);
        Directory.CreateDirectory(Path.Combine(paths.NodeProjectDirectory, ManagedCoreVariant.Stable.ToDirectoryName()));
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), new OutboundUiTestService(), new RecordingDialogService(), new FakeProbe());
        Assert.True(model.IsCatalogError); Assert.Contains("读取失败", model.CatalogMessage); Assert.DoesNotContain("尚未安装", model.CatalogMessage);
        Assert.False(model.HasNodes); Assert.True(model.ShowEmptyNodes); Assert.True(model.CanEdit);
    }
    [AvaloniaFact]
    public async Task ManualChecksAreSharedByInlineChoicesAndPickerAndPreservedOnlyForUnchangedNode()
    {
        using var dir = new TemporaryDirectory(); var paths = Paths(dir); var service = new OutboundUiTestService(Config()); var probe = new FakeProbe();
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), service, new RecordingDialogService(), probe);
        Assert.Empty(probe.Calls); var node = Assert.Single(model.NodeRows); var source = model.Sources.Single(s => s.Id == "douban");
        Assert.True(source.SupportsEnhanced); Assert.Equal(ProxySettings.EnhancedSources.Order(), model.Sources.Where(s => s.SupportsEnhanced).Select(s => s.Id).Order());
        await model.CheckNodeCommand.ExecuteAsync(node); Assert.Single(probe.Calls); Assert.Equal("42 ms", node.CheckState); Assert.True(node.IsCheckSuccess);
        Assert.Same(node, source.Routes.Single(r => r.Node is not null).Node); model.BeginRouteEdit(source); Assert.Same(node, model.EditingSource!.Routes.Single(r => r.Node is not null).Node); model.EndEditor();
        model.ReloadCommand.Execute(null); Assert.Same(node, Assert.Single(model.NodeRows)); Assert.Equal("42 ms", node.CheckState);
        Assert.Empty(service.Saves); Assert.Equal(0, service.RefreshCalls); Assert.Equal(0, service.DiagnoseCalls);
        service.Settings = service.Settings with { Proxy = service.Settings.Proxy! with { Nodes = new[] { node.Node with { Password = "changed" } } } };
        model.ReloadCommand.Execute(null); Assert.NotSame(node, Assert.Single(model.NodeRows)); Assert.Null(model.NodeRows[0].Result); Assert.Equal("未测速", model.NodeRows[0].CheckState);
    }
    [AvaloniaFact]
    public async Task BatchIsBoundedCancelableAndNeverCommitsOrReusesStaleCredentialResults()
    {
        using var dir = new TemporaryDirectory(); var paths = Paths(dir); var service = new OutboundUiTestService(Config(7)); var probe = new FakeProbe { Wait = true };
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), service, new RecordingDialogService(), probe);
        var batch = model.CheckAllNodesCommand.ExecuteAsync(null); Assert.Equal(3, probe.Calls.Count); Assert.Equal(7, model.ActiveChecks); Assert.True(model.HasActiveChecks); Assert.False(model.CanCheckAll);
        await model.CheckNodeCommand.ExecuteAsync(model.NodeRows[0]); Assert.Equal(3, probe.Calls.Count);
        model.CancelChecksCommand.Execute(null); await batch; Assert.Equal(0, model.ActiveChecks); Assert.True(model.CanCheckAll); Assert.All(model.NodeRows, r => { Assert.False(r.IsChecking); Assert.Null(r.Result); Assert.Equal("已取消", r.CheckState); });
        Assert.Equal(3, probe.Maximum); Assert.Empty(service.Saves);
        probe.Wait = false; model.NodeSearchText = "Fixture n2"; await model.CheckAllNodesCommand.ExecuteAsync(null); Assert.Equal("n2", probe.Calls.Last()); Assert.Single(model.NodeRows,r => r.Result is not null);
    }
    [AvaloniaFact]
    public async Task InlineDraftSurvivesUnrelatedSaveButAppliedSelectionUsesPersistedTruth()
    {
        using var dir = new TemporaryDirectory(); var paths = Paths(dir); var service = new OutboundUiTestService(Config());
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), service, new RecordingDialogService(), new FakeProbe());
        var douban = model.Sources.Single(s => s.Id == "douban"); var tmdb = model.Sources.Single(s => s.Id == "tmdb");
        douban.SelectedRoute = douban.Routes.Single(r => r.Value == "enhanced"); Assert.True(douban.HasRouteChanges);
        tmdb.SelectedRoute = tmdb.Routes.Single(r => r.Value == "direct"); await model.SaveRouteCommand.ExecuteAsync(tmdb);
        douban = model.Sources.Single(s => s.Id == "douban"); Assert.True(douban.HasRouteChanges); Assert.Equal("inherit", douban.SavedRouteValue);
        await model.SaveRouteCommand.ExecuteAsync(douban); Assert.Equal("enhanced", service.Settings.Proxy!.Rules["douban"]); Assert.False(model.Sources.Single(s => s.Id == "douban").HasRouteChanges); Assert.True(service.Settings.Enabled);
    }
    [AvaloniaTheory]
    [InlineData(960,640,false)]
    [InlineData(1280,800,true)]
    public async Task DesktopRowsShowLatencyAndChecksInPickerFitAtMinimumWidth(int width,int height,bool dark)
    {
        using var dir = new TemporaryDirectory(); var paths = Paths(dir); var service = new OutboundUiTestService(Config(3)); var probe = new FakeProbe();
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), service, new RecordingDialogService(), probe);
        var view = new NetworkSettingsView { DataContext = model }; var owner = new Window { Width = width, Height = height, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("200,216,14,*") }; var scroller = new ScrollViewer { Content = view }; Grid.SetColumn(scroller, 3); grid.Children.Add(scroller); owner.Content = grid; owner.Show();
        try
        {
            Layout(owner); Assert.Equal(model.FilteredSources.Count, view.GetVisualDescendants().OfType<Button>().Count(button => button.Classes.Contains("route-selector"))); Assert.DoesNotContain(view.GetVisualDescendants().OfType<Button>(), button => Equals(button.Content, "应用") || Equals(button.Content, "节点 / 测速")); SaveImage(owner, "desktop-v2-sources-" + width);
            view.FindControl<TabControl>("NetworkTabs")!.SelectedIndex = 1; Layout(owner);
            var button = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content,"测速") && ReferenceEquals(b.Tag,model.NodeRows[0])); Click(owner,button); Layout(owner);
            Assert.Equal("42 ms", model.NodeRows[0].CheckState); Assert.Single(probe.Calls); SaveImage(owner, "desktop-v2-latency-" + width);
            model.BeginRouteEdit(model.Sources.Single(s=>s.Id=="douban")); var editor = new NetworkEditorWindow(model,NetworkEditorKind.Route) { Width=380,Height=500,RequestedThemeVariant=owner.RequestedThemeVariant }; _=editor.ShowDialog(owner); Layout(editor);
            var choices=editor.FindControl<ListBox>("RouteChoices")!;choices.ScrollIntoView(model.EditingSource!.Routes.Single(r=>ReferenceEquals(r.Node,model.NodeRows[1])));Layout(editor);
            var check=editor.GetVisualDescendants().OfType<Button>().Single(b=>Equals(b.Content,"测速") && ReferenceEquals(b.Tag,model.NodeRows[1])); Click(editor,check); Layout(editor); Assert.Equal(2,probe.Calls.Count); Assert.Empty(service.Saves);
            foreach(var b in editor.GetVisualDescendants().OfType<Button>().Where(b=>b.IsEffectivelyVisible)){var point=b.TranslatePoint(default,editor)!.Value;Assert.True(point.X>=-1 && point.X+b.Bounds.Width<=editor.Bounds.Width+1);}
            SaveImage(editor,"desktop-v2-picker-"+width);editor.Close();
            await model.CheckAllNodesCommand.ExecuteAsync(null);Assert.All(model.NodeRows,r=>Assert.True(r.IsCheckSuccess));
        }
        finally { foreach(var child in owner.OwnedWindows.ToArray())child.Close();owner.Close(); }
    }
    [AvaloniaFact]
    public async Task FailedProbeIsVisibleAndEditingNodeCancelsOldCheckWithoutChangingSourceRule()
    {
        using var dir=new TemporaryDirectory();var paths=Paths(dir);var service=new OutboundUiTestService(Config());var probe=new FakeProbe { Fail=true };
        using var model=new NetworkSettingsViewModel(paths,new SettingsStore(paths.SettingsFile),service,new RecordingDialogService(),probe);
        var node=model.NodeRows[0];await model.CheckNodeCommand.ExecuteAsync(node);Assert.True(node.IsCheckFailure);Assert.Equal("不可用",node.CheckState);Assert.Contains("fixture rejected",node.Detail);
        probe.Fail=false;probe.Wait=true;var work=model.CheckNodeCommand.ExecuteAsync(node);Assert.True(node.IsChecking);
        service.Settings=service.Settings with { Proxy=service.Settings.Proxy! with { Nodes=new[]{node.Node with { Host="changed.test" }} } };model.ReloadCommand.Execute(null);await work;
        Assert.Null(model.NodeRows[0].Result);Assert.False(model.NodeRows[0].IsChecking);Assert.Empty(service.Saves);Assert.Empty(service.Settings.Proxy.Rules);
    }
    [AvaloniaFact]
    public void CancelingPickerRestoresInlineDraftRatherThanSilentlyCommittingItsSelection()
    {
        using var dir=new TemporaryDirectory();var paths=Paths(dir);var service=new OutboundUiTestService(Config());
        using var model=new NetworkSettingsViewModel(paths,new SettingsStore(paths.SettingsFile),service,new RecordingDialogService(),new FakeProbe());
        var source=model.Sources.Single(s=>s.Id=="douban");source.SelectedRoute=source.Routes.Single(r=>r.Value=="enhanced");model.BeginRouteEdit(source);
        Assert.Equal("enhanced",source.SelectedRoute!.Value);Assert.NotSame(source,model.EditingSource);model.EditingSource!.SelectedRoute=source.Routes.Single(r=>r.Node is not null);model.EndEditor();
        Assert.Equal("enhanced",source.SelectedRoute!.Value);Assert.True(source.HasRouteChanges);Assert.Empty(service.Saves);
    }
    [Theory]
    [InlineData("{\"ok\":true,\"code\":\"ok\",\"status\":204,\"durationMs\":42}",true)]
    [InlineData("{\"ok\":true,\"code\":\"ok\",\"status\":200,\"durationMs\":42}",false)]
    [InlineData("{\"ok\":false,\"code\":\"private socks5://user:pass@host\",\"status\":null,\"durationMs\":42}",false)]
    [InlineData("{}",false)]
    [InlineData("42",false)]
    [InlineData("{\"ok\":true,\"code\":\"ok\",\"status\":204,\"durationMs\":\"42\"}",false)]
    [InlineData("{\"ok\":true,\"code\":\"ok\",\"status\":204,\"durationMs\":10001}",false)]
    [InlineData("{\"ok\":true,\"code\":\"ok\",\"status\":204,\"durationMs\":0}",false)]
    [InlineData("{\"ok\":true,\"code\":\"ok\",\"status\":\"204\",\"durationMs\":42}",false)]
    public void IpcResultsAreStrictAndNeverEchoUntrustedText(string text,bool success)
    {
        var result=ProxyNodeProbeService.Parse(text);Assert.Equal(success,result.Succeeded);Assert.DoesNotContain("private",result.Diagnostic);Assert.DoesNotContain("user:",result.Diagnostic);
    }
    [Fact]
    public async Task MissingRuntimeIsSpecificFailureNotNodeListLoadFailure()
    {
        using var dir=new TemporaryDirectory();var result=await new ProxyNodeProbeService(Paths(dir)).CheckAsync(Node(),default);Assert.False(result.Succeeded);Assert.Contains("运行组件",result.Diagnostic);
    }
    [SkippableFact]
    public async Task RealOneShotIpcUsesAuthAndCancellationOnlyThroughLoopbackProxy()
    {
        var executable=Environment.GetEnvironmentVariable("DANMU_TEST_NODE_EXE");Skip.If(string.IsNullOrWhiteSpace(executable)||!File.Exists(executable),"Set DANMU_TEST_NODE_EXE for isolated Node IPC.");
        var script=Path.Combine(FindRepo(),"runtime","node-host","app-proxy-routing.js");var service=new ProxyNodeProbeService(executable!,script);
        using var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();var port=((IPEndPoint)listener.LocalEndpoint).Port;
        var check=service.CheckAsync(Node() with { Port=port },default);
        using(var client=await listener.AcceptTcpClientAsync())
        {
            var stream=client.GetStream();var header=new StringBuilder();var buffer=new byte[1];while(!header.ToString().EndsWith("\r\n\r\n",StringComparison.Ordinal)){Assert.Equal(1,await stream.ReadAsync(buffer));header.Append((char)buffer[0]);}
            Assert.StartsWith("CONNECT cp.cloudflare.com:443 HTTP/1.1",header.ToString());Assert.Contains("Proxy-Authorization: Basic dXNlcjpwcml2YXRl",header.ToString());
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n"));
        }
        var result=await check;Assert.False(result.Succeeded);Assert.Contains("认证失败",result.Diagnostic);Assert.DoesNotContain("private",result.Diagnostic);
        using var stop=new CancellationTokenSource();var hanging=service.CheckAsync(Node() with { Port=port },stop.Token);using var stalled=await listener.AcceptTcpClientAsync();stop.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await hanging);
        using var drainTimeout=new CancellationTokenSource(3000);var bytes=new byte[1024];try{while(await stalled.GetStream().ReadAsync(bytes,drainTimeout.Token)>0){}}catch(IOException error) when(error.InnerException is SocketException { SocketErrorCode:SocketError.ConnectionReset or SocketError.ConnectionAborted }){} // child is reaped and tunnel closed
    }
    private static string FindRepo(){var dir=new DirectoryInfo(AppContext.BaseDirectory);while(dir is not null&&!Directory.Exists(Path.Combine(dir.FullName,"node-tests")))dir=dir.Parent;return dir?.FullName??throw new IOException("Repo not found");}
    private static void Layout(Window w){Dispatcher.UIThread.RunJobs();w.UpdateLayout();Dispatcher.UIThread.RunJobs();}
    private static void Click(Window w,Control c){Layout(w);var p=c.TranslatePoint(new Point(c.Bounds.Width/2,c.Bounds.Height/2),w)!.Value;w.MouseMove(p);w.MouseDown(p,Avalonia.Input.MouseButton.Left);w.MouseUp(p,Avalonia.Input.MouseButton.Left);Dispatcher.UIThread.RunJobs();}
    private static void SaveImage(Window w,string name){var dir=Environment.GetEnvironmentVariable("DANMU_TEST_RENDER_DIRECTORY");if(string.IsNullOrEmpty(dir))return;Directory.CreateDirectory(dir);using var bitmap=new Avalonia.Media.Imaging.RenderTargetBitmap(new PixelSize((int)w.Bounds.Width,(int)w.Bounds.Height));bitmap.Render(w);bitmap.Save(Path.Combine(dir,name+".png"));}
    private sealed class FakeProbe:IProxyNodeProbeService
    {
        public List<string> Calls {get;}=[];public bool Wait {get;set;}public bool Fail {get;set;}private int _running;public int Maximum {get;private set;}
        public async Task<ProxyNodeCheckResult> CheckAsync(ProxyNode node,CancellationToken token){Calls.Add(node.Id);_running++;Maximum=Math.Max(Maximum,_running);try{if(Wait)await Task.Delay(Timeout.Infinite,token);return new(!Fail,42,Fail?"fixture rejected":"Verified loopback fixture",DateTimeOffset.Now);}finally{_running--;}}
    }
}
