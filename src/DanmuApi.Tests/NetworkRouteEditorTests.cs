using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DanmuApi.App.Services;
using DanmuApi.App.ViewModels;
using DanmuApi.App.Views;
using DanmuApi.Platform;

namespace DanmuApi.Tests;

public sealed class NetworkRouteEditorTests
{
    [AvaloniaTheory]
    [InlineData("inherit", "cancel", false)]
    [InlineData("inherit", "close", false)]
    [InlineData("direct", "escape", false)]
    [InlineData("enhanced", "cancel", false)]
    [InlineData("node:one", "close", false)]
    [InlineData("node:deleted", "escape", false)]
    [InlineData("inherit", "cancel", true)]
    [InlineData("inherit", "close", true)]
    [InlineData("direct", "escape", true)]
    [InlineData("enhanced", "cancel", true)]
    [InlineData("node:one", "close", true)]
    [InlineData("node:deleted", "escape", true)]
    public void UnsavedDialogCloseNeverClearsOrChangesSourceSelection(string saved, string exit, bool changeDraft)
    {
        using var dir = new TemporaryDirectory();
        var paths = new AppPaths(Path.Combine(dir.Path, "root"), Path.Combine(dir.Path, "settings"));
        var service = new OutboundUiTestService(OutboundSettings.Default with
        {
            SchemaVersion = 2, Enabled = true, Sources = ["douban"],
            Proxy = ProxySettings.Empty with
            {
                Rules = new Dictionary<string, string> { ["douban"] = saved },
                Nodes = [new ProxyNode("one", "Example proxy", "http", "127.0.0.1", 8080)]
            }
        });
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), service, new RecordingDialogService());
        var view = new NetworkSettingsView { DataContext = model };
        var owner = new Window { Width = 960, Height = 640, Content = new ScrollViewer { Content = view } };
        owner.Show();
        try
        {
            var source = model.Sources.Single(row => row.Id == "douban");
            for (var attempt = 0; attempt < 2; attempt++)
            {
                Layout(owner);
                var trigger = view.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Tag, source) && !Equals(button.Content, "应用"));
                Click(owner, trigger); Layout(owner);
                var dialog = Assert.Single(owner.OwnedWindows.OfType<NetworkEditorWindow>()); Layout(dialog);
                var choices = dialog.FindControl<ListBox>("RouteChoices")!;
                Assert.Equal(saved, Assert.IsType<NetworkRouteOption>(choices.SelectedItem).Value);
                if (changeDraft) choices.SelectedItem = choices.Items.OfType<NetworkRouteOption>().Single(option => option.Value == (saved == "direct" ? "enhanced" : "direct"));
                Layout(dialog);
                Assert.Equal(saved, source.SelectedRoute?.Value);
                Assert.NotSame(source, model.EditingSource);
                dialog.Activate();
                var selectedItem = choices.GetVisualDescendants().OfType<ListBoxItem>().Single(item => ReferenceEquals(item.DataContext, choices.SelectedItem));
                Click(dialog, selectedItem);
                if (exit == "cancel") Click(dialog, dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "取消")));
                else if (exit == "escape") dialog.KeyPress(Avalonia.Input.Key.Escape, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Escape, "\u001b");
                else dialog.Close();
                Layout(owner);
                Assert.False(dialog.IsVisible, $"attempt={attempt}, exit={exit}, active={dialog.IsActive}, focused={dialog.FocusManager?.GetFocusedElement()}, busy={model.IsBusy}");
                Assert.NotNull(source.SelectedRoute);
                Assert.Equal(saved, source.SelectedRoute.Value);
                Assert.Equal(saved, source.SavedRouteValue);
                Assert.False(string.IsNullOrWhiteSpace(source.CurrentRoute));
                Assert.Empty(service.Saves);
                Assert.Contains(trigger.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == source.CurrentRoute);
            }
        }
        finally { foreach (var child in owner.OwnedWindows.ToArray()) child.Close(); owner.Close(); }
    }
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void SavedOrReadbackFailedRouteRemainsVisibleAfterCloseAndNextCancel(bool failReadback)
    {
        using var dir = new TemporaryDirectory();
        var paths = new AppPaths(Path.Combine(dir.Path, "root"), Path.Combine(dir.Path, "settings"));
        var service = new OutboundUiTestService();
        if (failReadback) service.SaveAction = (config, _) =>
        {
            service.Settings = config;
            return Task.FromResult(new OutboundOperationResult(false, "Injected readback failure"));
        };
        using var model = new NetworkSettingsViewModel(paths, new SettingsStore(paths.SettingsFile), service, new RecordingDialogService());
        var view = new NetworkSettingsView { DataContext = model };
        var owner = new Window { Width = 960, Height = 640, Content = new ScrollViewer { Content = view } };
        owner.Show();
        try
        {
            var source = model.Sources.Single(row => row.Id == "douban");
            var trigger = view.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Tag, source));
            Click(owner, trigger);
            var dialog = Assert.Single(owner.OwnedWindows.OfType<NetworkEditorWindow>()); Layout(dialog);
            var choices = dialog.FindControl<ListBox>("RouteChoices")!;
            choices.SelectedItem = choices.Items.OfType<NetworkRouteOption>().Single(option => option.Value == "enhanced");
            Layout(dialog); Assert.Equal("inherit", source.SelectedRoute!.Value); Assert.Empty(service.Saves);
            Click(dialog, dialog.FindControl<Button>("SaveEditor")!); Layout(owner);
            if (failReadback)
            {
                Assert.True(dialog.IsVisible); Assert.True(model.HasEditorMessage);
                Assert.Equal("enhanced", model.EditingSource!.SelectedRoute!.Value);
                dialog.Close(); Layout(owner);
            }
            Assert.False(dialog.IsVisible);
            source = model.Sources.Single(row => row.Id == "douban");
            Assert.Equal("enhanced", source.SavedRouteValue); Assert.Equal("enhanced", source.SelectedRoute!.Value);
            Assert.Equal("增强直连", source.CurrentRoute); Assert.Single(service.Saves);
            trigger = view.GetVisualDescendants().OfType<Button>().Single(button => ReferenceEquals(button.Tag, source));
            Click(owner, trigger); dialog = Assert.Single(owner.OwnedWindows.OfType<NetworkEditorWindow>()); Layout(dialog);
            choices = dialog.FindControl<ListBox>("RouteChoices")!;
            Assert.Equal("enhanced", Assert.IsType<NetworkRouteOption>(choices.SelectedItem).Value);
            choices.SelectedItem = choices.Items.OfType<NetworkRouteOption>().Single(option => option.Value == "direct");
            Click(dialog, dialog.GetVisualDescendants().OfType<Button>().Single(button => Equals(button.Content, "取消"))); Layout(owner);
            Assert.False(dialog.IsVisible); Assert.Equal("enhanced", source.SelectedRoute!.Value); Assert.Single(service.Saves);
            Assert.Contains(trigger.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == "增强直连");
        }
        finally { foreach (var child in owner.OwnedWindows.ToArray()) child.Close(); owner.Close(); }
    }
    private static void Layout(Window window) { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); }
    private static void Click(Window window, Control control)
    {
        Layout(window); var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseMove(point); window.MouseDown(point, Avalonia.Input.MouseButton.Left); window.MouseUp(point, Avalonia.Input.MouseButton.Left); Dispatcher.UIThread.RunJobs();
    }
}
