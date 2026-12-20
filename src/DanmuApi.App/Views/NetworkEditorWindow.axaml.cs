using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DanmuApi.App.ViewModels;

namespace DanmuApi.App.Views;

public enum NetworkEditorKind { Route, Node, Import }

public partial class NetworkEditorWindow : Window
{
    private readonly NetworkEditorKind _kind;
    public NetworkEditorWindow() => InitializeComponent();
    public NetworkEditorWindow(NetworkSettingsViewModel model, NetworkEditorKind kind) : this()
    {
        _kind = kind;
        DataContext = model;
        RouteForm.IsVisible = kind == NetworkEditorKind.Route;
        NodeForm.IsVisible = kind == NetworkEditorKind.Node;
        ImportForm.IsVisible = kind == NetworkEditorKind.Import;
        EditorTitle.Text = kind == NetworkEditorKind.Route ? model.EditingSource?.Label : kind == NetworkEditorKind.Node ? model.NodeEditorTitle : "导入代理节点";
        Title = EditorTitle.Text;
        EditorSubtitle.Text = kind == NetworkEditorKind.Route ? "保存后才更改线路，取消或关闭会保留原选择。节点延迟与管理页同步。" : kind == NetworkEditorKind.Node ? "保存后，可在来源线路中选择使用这个节点。" : "批量添加 HTTP、HTTPS 或 SOCKS5 节点。";
        SaveEditor.Content = kind == NetworkEditorKind.Route ? "保存线路" : kind == NetworkEditorKind.Import ? "导入节点" : "保存节点";
        Closing += (_, args) => { if (model.IsBusy) args.Cancel = true; };
        Closed += (_, _) => model.EndEditor();
        AddHandler(KeyDownEvent, (_, args) => { if (args.Key == Key.Escape && !model.IsBusy) { args.Handled = true; Close(); } }, RoutingStrategies.Bubble, handledEventsToo: true);
        Opened += (_, _) => { if (kind == NetworkEditorKind.Node) NodeNameField.Focus(); else if (kind == NetworkEditorKind.Import) ImportLinks.Focus(); else RouteChoices.Focus(); };
    }
    private async void CheckNode(object? sender, RoutedEventArgs args)
    {
        if (DataContext is NetworkSettingsViewModel model && sender is Button { Tag: NetworkNodeRow row })
        { args.Handled = true; await model.CheckNodeCommand.ExecuteAsync(row); }
    }
    private void CancelEdit(object? sender, RoutedEventArgs args) => Close();
    private async void SaveEdit(object? sender, RoutedEventArgs args)
    {
        if (DataContext is not NetworkSettingsViewModel { CanEdit: true } model) return;
        try
        {
            if (_kind == NetworkEditorKind.Route) await model.SaveRouteCommand.ExecuteAsync(model.EditingSource);
            else if (_kind == NetworkEditorKind.Node) await model.SaveNodeWithConfirmationAsync(ConfirmInsecureTlsAsync);
            else await model.ImportNodesCommand.ExecuteAsync(null);
            if (model.LastSaveSucceeded) Close();
        }
        catch (Exception error) { model.ReportEditorFailure(error); }
    }
    private async Task<bool> ConfirmInsecureTlsAsync()
    {
        var cancel = new Button { Content = "取消", IsCancel = true };
        var confirm = new Button { Content = "仍然保存", Name = "ConfirmInsecureTls" };
        cancel.Classes.Add("secondary"); confirm.Classes.Add("primary");
        var dialog = new Window
        {
            Title = "关闭代理证书验证", Name = "ProxyCertificateWarning", Width = Math.Min(460, Bounds.Width), SizeToContent = SizeToContent.Height,
            CanResize = false, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, RequestedThemeVariant = ActualThemeVariant,
            Content = new StackPanel
            {
                Margin = new Avalonia.Thickness(24), Spacing = 16,
                Children =
                {
                    new TextBlock { Text = "确认关闭代理证书验证？", FontSize = 18, FontWeight = Avalonia.Media.FontWeight.SemiBold, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new TextBlock { Text = "关闭后无法验证代理服务器的身份，可能遭受中间人攻击。此设置不影响目标网站的证书验证。", TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                    new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right, Spacing = 10, Children = { cancel, confirm } },
                },
            },
        };
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        return await dialog.ShowDialog<bool>(this);
    }

}
