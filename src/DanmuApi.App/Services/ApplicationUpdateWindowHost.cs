using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using DanmuApi.App.ViewModels;
using DanmuApi.App.Views;

namespace DanmuApi.App.Services;

internal static class ApplicationUpdateWindowHost
{
    internal const string Argument = "--apply-app-update-ui";

    internal static void Initialize(IClassicDesktopStyleApplicationLifetime desktop, string directory)
    {
        var viewModel = new ApplicationUpdateWindowViewModel(directory);
        var window = new ApplicationUpdateWindow { DataContext = viewModel };
        var shown = false;
        desktop.Exit += (_, _) => viewModel.StopProgressUpdates();
        viewModel.ShowWindow = () =>
        {
            shown = true;
            desktop.MainWindow = window;
            window.Show(); window.Activate();
        };
        viewModel.CloseWindow = code => StartupExit.Request(desktop, code);
        // This process is the updater only: no instance lock, tray, core preparation or foreground checks.
        Dispatcher.UIThread.Post(async () =>
        {
            ApplicationUpdateOutcome outcome;
            try { outcome = await Task.Run(() => ApplicationUpdateHelper.RunInteractive(directory, viewModel)); }
            catch (Exception error)
            {
                Console.Error.WriteLine($"更新助手初始化失败：{error.GetType().Name} 0x{error.HResult:X8}");
                outcome = new(1, $"更新助手初始化失败：{ApplicationUpdateHelper.SafeFailure(error)}");
            }
            if (!shown) StartupExit.Request(desktop, outcome.ExitCode);
            else viewModel.Finish(outcome);
        }, DispatcherPriority.Background);
    }
}
