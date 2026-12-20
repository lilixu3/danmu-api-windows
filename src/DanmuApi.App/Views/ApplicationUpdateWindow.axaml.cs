using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using DanmuApi.App.ViewModels;

namespace DanmuApi.App.Views;

internal partial class ApplicationUpdateWindow : Window
{
    public ApplicationUpdateWindow()
    {
        AvaloniaXamlLoader.Load(this);
        Closing += (_, args) =>
        {
            if (DataContext is not ApplicationUpdateWindowViewModel viewModel) return;
            args.Cancel = true;
            viewModel.RequestClose();
        };
    }
}
