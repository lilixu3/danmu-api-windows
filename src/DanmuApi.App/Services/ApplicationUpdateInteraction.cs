namespace DanmuApi.App.Services;

internal sealed record ApplicationUpdatePrompt(string CurrentVersion, string NewVersion, string TargetDirectory, string Kind, bool LegacyInstaller);
internal sealed record ApplicationUpdateStep(string Title, string Detail, int Completed = 0, int Total = 0);
internal sealed record ApplicationUpdateOutcome(int ExitCode, string Message, bool CanReopenOriginal = false, bool CanRecover = false, bool CanRunInstaller = false, string? Title = null, string? Summary = null);

/// <summary>The worker owns files and processes; the UI only observes or answers an explicit confirmation.</summary>
internal interface IApplicationUpdateInteraction
{
    void Show();
    bool Confirm(ApplicationUpdatePrompt prompt);
    void Report(ApplicationUpdateStep step);
}
