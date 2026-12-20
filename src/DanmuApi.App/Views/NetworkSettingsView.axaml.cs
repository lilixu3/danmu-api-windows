using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using DanmuApi.App.ViewModels;
using DanmuApi.Platform;

namespace DanmuApi.App.Views;

public partial class NetworkSettingsView : UserControl
{
    private Window? _editor;
    public NetworkSettingsView() => InitializeComponent();
    private async void EditRoute(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NetworkSettingsViewModel { CanEdit: true } model || sender is not Button { Tag: NetworkSourceRow row } || _editor is not null) return;
        model.BeginRouteEdit(row);
        await ShowEditorAsync(model, NetworkEditorKind.Route);
    }
    private async void ApplyRoute(object? sender, RoutedEventArgs args)
    {
        if (DataContext is NetworkSettingsViewModel { CanEdit: true } model && sender is Button { Tag: NetworkSourceRow row }) await model.SaveRouteCommand.ExecuteAsync(row);
    }
    private async void CheckNode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is NetworkSettingsViewModel model && sender is Button { Tag: NetworkNodeRow row }) await model.CheckNodeCommand.ExecuteAsync(row);
    }
    private async void AddNode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NetworkSettingsViewModel { CanEdit: true } model || _editor is not null) return;
        model.NewNodeCommand.Execute(null);
        await ShowEditorAsync(model, NetworkEditorKind.Node);
    }
    private async void EditNode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NetworkSettingsViewModel { CanEdit: true } model || sender is not Button { Tag: ProxyNode node } || _editor is not null) return;
        model.SelectedNode = node; model.EditNodeCommand.Execute(null);
        await ShowEditorAsync(model, NetworkEditorKind.Node);
    }
    private async void ImportNodes(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NetworkSettingsViewModel { CanEdit: true } model || _editor is not null) return;
        model.BeginImport();
        await ShowEditorAsync(model, NetworkEditorKind.Import);
    }
    private async void DeleteNode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NetworkSettingsViewModel { CanEdit: true } model || sender is not Button { Tag: ProxyNode node } || _editor is not null) return;
        try { model.SelectedNode = node; await model.DeleteNodeCommand.ExecuteAsync(null); }
        catch (Exception error) { model.ReportEditorFailure(error); }
    }
    private async Task ShowEditorAsync(NetworkSettingsViewModel model, NetworkEditorKind kind)
    {
        try
        {
            var owner = TopLevel.GetTopLevel(this) as Window ?? throw new InvalidOperationException("无法取得网络设置窗口。");
            var dialog = new NetworkEditorWindow(model, kind);
            var screen = owner.Screens.ScreenFromWindow(owner) ?? owner.Screens.Primary;
            dialog.Width = Math.Max(dialog.MinWidth, Math.Min(dialog.Width, owner.Bounds.Width - 32));
            if (screen is not null && screen.Scaling > 0) dialog.Height = Math.Max(dialog.MinHeight, Math.Min(dialog.Height, screen.WorkingArea.Height / screen.Scaling - 40));
            using var theme = dialog.Bind(ThemeVariantScope.RequestedThemeVariantProperty, owner.GetObservable(TopLevel.ActualThemeVariantProperty));
            _editor = dialog;
            await dialog.ShowDialog(owner);
        }
        catch (Exception error) { model.EndEditor(); model.ReportEditorFailure(error); }
        finally { _editor = null; }
    }
}
