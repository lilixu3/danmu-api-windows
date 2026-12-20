namespace DanmuApi.Tests;

/// <summary>Installer source contracts only; never executes Setup or touches installation registration.</summary>
public sealed class InstallerInteractiveFlowTests
{
    [Fact]
    public void SetupAdvertisesTheExactInteractiveProtocolWithoutChangingItsElevationOrLogging()
    {
        var setup = Section(InstallerScript(), "[Setup]", "[Files]");
        Assert.Contains("VersionInfoDescription=DanmuApi.Setup.InteractiveUpdate.1", setup);
        Assert.Contains("PrivilegesRequired=admin", setup);
        Assert.Contains("SetupLogging=yes", setup);
        Assert.Contains("CloseApplications=no", setup);
        Assert.Contains("RestartApplications=no", setup);
    }

    [Fact]
    public void ParameterValidationRunsBeforeVersionChecksMigrationOrAnyReadyMarker()
    {
        var initialize = Section(InstallerScript(), "function InitializeSetup(", "procedure InitializeWizard(");
        InOrder(initialize, "Result := False", "InitializeInteractiveUpdateParameters()", "if Failure <> '' then begin",
            "MsgBox(Failure, mbError, MB_OK); exit", "RegQueryStringValue", "MsiQueryProductState",
            "if InteractiveUpdateMode and LegacyPresent then begin", "legacy_migration_requires_manual_install",
            "if InteractiveUpdateMode then begin", "CreateInteractiveUpdateStatus()", "Result := True");
    }

    [Fact]
    public void ParameterReaderRejectsBareEmptyOrDuplicateValuesInsteadOfUsingParameterDefaults()
    {
        var reader = Section(InstallerScript(), "function ReadInteractiveParameter(", "function IsInteractiveOrdinaryPath(");
        InOrder(reader, "for I := 1 to ParamCount", "Argument := ParamStr(I)", "Uppercase(Argument) = Prefix",
            "'_missing_value'", "if Present then begin", "'_duplicate'", "Present := True", "Value := Copy(",
            "if Value = '' then begin", "'_empty'");
        Assert.DoesNotContain("{param:", reader);
    }

    [Fact]
    public void InteractiveModeRequiresExactlyOneAndRejectsMixedLegacyOrSilentInvocations()
    {
        var parameters = Section(InstallerScript(), "function InitializeInteractiveUpdateParameters(", "function CreateInteractiveUpdateStatus(");
        InOrder(parameters, "InteractiveUpdateMode := False", "ReadInteractiveParameter('UPDATEUI', Present, Value)",
            "if not Present then begin", "HasSetupParameter('UPDATESTATUS')", "status_without_updateui",
            "if Value <> '1' then begin", "unsupported_updateui", "mixed_update_protocols", "interactive_mode_required",
            "ReadInteractiveParameter('DIR', Present, Value)", "dir_required",
            "ReadInteractiveParameter('UPDATESTATUS', Present, InteractiveUpdateStatusPath)", "status_required",
            "ValidateInteractiveStatusPath()", "InteractiveUpdateMode := True");
        foreach (var parameter in new[] { "UPDATEPARENT", "UPDATEREADY", "SILENT", "VERYSILENT", "SUPPRESSMSGBOXES" })
            Assert.Contains($"HasSetupParameter('{parameter}')", parameters);
        Assert.Contains("if WizardSilent or", parameters);
    }

    [Fact]
    public void StatusIsRestrictedToAnExistingOrdinaryGuidTaskDirectoryUnderLocalAppData()
    {
        var script = InstallerScript();
        var path = Section(script, "function ValidateInteractiveStatusPath(", "function InitializeInteractiveUpdateParameters(");
        InOrder(path, "IsInteractiveOrdinaryPath(InteractiveUpdateStatusPath)",
            "{localappdata}\\DanmuApi\\app-updates", "JobDirectory := ExtractFileDir(InteractiveUpdateStatusPath)",
            "CompareText(ExtractFileDir(JobDirectory), Root)", "IsInteractiveJobId(ExtractFileName(JobDirectory))",
            "ExtractFileName(InteractiveUpdateStatusPath) <> 'installer.status'", "ValidateInteractiveDirectories(JobDirectory)");
        var guid = Section(script, "function IsInteractiveJobId(", "function ValidateInteractiveStatusPath(");
        Assert.Contains("Length(Value) <> 32", guid);
        Assert.Contains("Character >= '0'", guid);
        Assert.Contains("Character <= '9'", guid);
        Assert.Contains("Character >= 'a'", guid);
        Assert.Contains("Character <= 'f'", guid);
        var directories = Section(script, "function ValidateInteractiveDirectories(", "function IsInteractiveJobId(");
        Assert.Contains("Attributes := GetInteractiveFileAttributes(Path)", directories);
        Assert.Contains("Attributes = $FFFFFFFF", directories);
        Assert.Contains("(Attributes and $10) = 0", directories);
        Assert.Contains("(Attributes and $400) <> 0", directories);
        Assert.Contains("directory_attributes_failed win32=", directories);
        Assert.Contains("RemoveBackslashUnlessRoot(ExtractFileDir(Path))", directories);
        Assert.DoesNotContain("ForceDirectories", path + directories);
    }

    [Fact]
    public void OrdinaryPathsRejectTraversalRelativeDeviceAdsAndAmbiguousComponents()
    {
        var path = Section(InstallerScript(), "function IsInteractiveOrdinaryPath(", "function ValidateInteractiveDirectories(");
        Assert.Contains("Length(Path) < 3", path);
        Assert.Contains("Drive < 'A'", path);
        Assert.Contains("Drive > 'Z'", path);
        Assert.Contains("Path[2] <> ':'", path);
        Assert.Contains("Path[3] <> '\\'", path);
        Assert.Contains("Pos('..', Path) > 0", path);
        foreach (var character in new[] { ':', '/', '"', '*', '?', '<', '>', '|' })
            Assert.Contains($"Character = '{character}'", path);
        Assert.Contains("Ord(Character) < 32", path);
        Assert.Contains("I = ComponentStart", path);
        Assert.Contains("Path[I - 1] = '.'", path);
        Assert.Contains("Path[I - 1] = ' '", path);
        Assert.Contains("Path[Length(Path)] = '.'", path);
        Assert.Contains("Path[Length(Path)] = ' '", path);
    }

    [Fact]
    public void InitialReadyUsesCreateNewAndEveryNativeWriteFailureRemainsExplicit()
    {
        var script = InstallerScript();
        var parameters = Section(script, "function InitializeInteractiveUpdateParameters(", "function CreateInteractiveUpdateStatus(");
        InOrder(parameters, "ValidateInteractiveStatusPath()", "FileExists(InteractiveUpdateStatusPath) or DirExists(InteractiveUpdateStatusPath)",
            "status_already_exists", "InteractiveUpdateMode := True");
        var create = Section(script, "function CreateInteractiveUpdateStatus(", "procedure WriteInteractiveUpdateStatus(");
        InOrder(create, "ValidateInteractiveStatusPath()", "CreateFile(InteractiveUpdateStatusPath, $40000000, 0, 0, 1, $80, 0)",
            "if Handle = $FFFFFFFF then begin", "ready_create_failed", "Text := 'ready'", "WriteManualFile(Handle",
            "ready_write_failed", "BytesWritten <> LongWord(Length(Text))", "ready_short_write", "CloseHandle(Handle)",
            "ready_close_failed", "if Result = '' then InteractiveUpdateStatus := 'ready'");
        Assert.DoesNotContain("SaveStringToFile", create);
        Assert.DoesNotContain("DeleteFile", create);
    }

    [Fact]
    public void VisibleWizardLocksTheOriginalDirectoryAndShortcutTasksButKeepsInstallAndFinishPages()
    {
        var script = InstallerScript();
        var parameters = Section(script, "function InitializeInteractiveUpdateParameters(", "function CreateInteractiveUpdateStatus(");
        foreach (var parameter in new[] { "TASKS", "MERGETASKS", "NOICONS" })
            Assert.Contains($"HasSetupParameter('{parameter}')", parameters);
        Assert.Contains("shortcut_override_forbidden", parameters);
        Assert.Contains("InteractiveUpdateDirectory := RemoveBackslashUnlessRoot(Value)", parameters);
        Assert.Contains("ValidateInteractiveDirectories(InteractiveUpdateDirectory)", parameters);
        Assert.Contains("not_ordinary_target", parameters);
        var wizard = Section(script, "procedure InitializeWizard(", "function OpenProcess(");
        InOrder(wizard, "if InteractiveUpdateMode then begin", "WizardForm.DirEdit.Text := InteractiveUpdateDirectory",
            "WizardForm.DirEdit.Enabled := False", "WizardForm.DirBrowseButton.Enabled := False",
            "WizardForm.GroupEdit.Enabled := False", "WizardForm.GroupBrowseButton.Enabled := False",
            "WizardForm.NoIconsCheck.Enabled := False", "WizardForm.TasksList.Enabled := False");
        var skip = Section(wizard, "function ShouldSkipPage(", "end;");
        Assert.Contains("InteractiveUpdateMode and", skip);
        foreach (var page in new[] { "wpSelectDir", "wpSelectProgramGroup", "wpSelectTasks" })
            Assert.Contains($"PageID = {page}", skip);
        Assert.DoesNotContain("wpReady", skip);
        Assert.DoesNotContain("wpInstalling", skip);
        Assert.DoesNotContain("wpFinished", skip);
    }

    [Fact]
    public void InteractivePreparationPreservesLegacyAndManualOrderWithoutStoppingAReappearingInstance()
    {
        var script = InstallerScript();
        var prepare = Section(script, "function PrepareToInstall(", "procedure CurStepChanged(");
        InOrder(prepare, "ParentPid := StrToIntDef(ExpandConstant('{param:UPDATEPARENT|0}'), 0)",
            "if ParentPid > 0 then begin", "SaveStringToFile(ReadyPath, 'ready', False)",
            "WaitForSingleObject(ParentHandle, 120000)", "FileExists(ExtractFilePath(ReadyPath) + 'cancel')",
            "{userappdata}\\DanmuApi\\instance.lock", "{userappdata}\\DanmuApi\\app.lock",
            "end else if InteractiveUpdateMode then begin", "Result := PrepareInteractiveUpdate()",
            "end else begin", "Result := StopRunningTarget()");
        var interactive = Section(script, "function CheckInteractiveUpdateTargetStopped(", "function PrepareToInstall(");
        InOrder(interactive, "CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), InteractiveUpdateDirectory)",
            "install_directory_changed", "ValidateInteractiveDirectories(InteractiveUpdateDirectory)",
            "GetInteractiveFileAttributes(TargetAppExecutable())", "target_unavailable", "not_ordinary_target",
            "CreateFile(TargetAppExecutable(), $40000000, 0, 0, 3, $80, 0)", "if Handle = $FFFFFFFF then begin",
            "target_probe_failed win32=", "请完全退出应用后重试", "CloseHandle(Handle)", "target_close_failed",
            "function PrepareInteractiveUpdate()", "Result := CheckInteractiveUpdateTargetStopped()",
            "if Result <> '' then exit", "WriteInteractiveUpdateStatus('prepared')");
        foreach (var forbidden in new[] { "StopRunningTarget", "StopTargetViaScript", "BeginManualExit", "TargetInstanceRunning", "Exec(", "OpenProcess(" })
            Assert.DoesNotContain(forbidden, interactive);
        Assert.DoesNotContain("--installer-update-lease", script);
    }

    [Fact]
    public void InstallingIsPublishedBeforeCopyAndInstalledOnlyAfterPostInstall()
    {
        var script = InstallerScript();
        var steps = Section(script, "procedure CurStepChanged(", "procedure CurInstallProgressChanged(");
        InOrder(steps, "if (CurStep = ssInstall) and InteractiveUpdateMode then begin",
            "CheckInteractiveUpdateTargetStopped()", "if Failure <> '' then RaiseException(Failure)",
            "WriteInteractiveUpdateStatus('installing')", "if CurStep = ssInstall then EnsureManualExit()",
            "if CurStep = ssPostInstall then begin", "FinishManualExit(0)",
            "if InteractiveUpdateMode then WriteInteractiveUpdateStatus('installed')");
        var prepare = Section(script, "function PrepareToInstall(", "procedure CurStepChanged(");
        Assert.DoesNotContain("WriteInteractiveUpdateStatus('installed')", prepare);
        var cleanup = Section(script, "procedure DeinitializeSetup(", "procedure CurUninstallStepChanged(");
        Assert.DoesNotContain("InteractiveUpdateStatus", cleanup);
        Assert.DoesNotContain("'installed'", cleanup);
    }

    [Fact]
    public void StatusWritesCannotRegressInstallingToPreparedOrSilentlyDiscardMissingOrReparseMarkers()
    {
        var write = Section(InstallerScript(), "procedure WriteInteractiveUpdateStatus(", "function InitializeSetup(");
        InOrder(write, "if not InteractiveUpdateMode then exit", "Value = 'prepared'", "InteractiveUpdateStatus = 'ready'",
            "InteractiveUpdateStatus = 'prepared'", "Value = 'installing'", "InteractiveUpdateStatus = 'prepared'",
            "Value = 'installed'", "InteractiveUpdateStatus = 'installing'", "RaiseException(InteractiveUpdateFailure('status', 'invalid_transition'))",
            "ValidateInteractiveStatusPath()", "if Failure <> '' then RaiseException(Failure)",
            "GetInteractiveFileAttributes(InteractiveUpdateStatusPath)", "marker_unavailable", "not_ordinary_marker",
            "if not SaveStringToFile(InteractiveUpdateStatusPath, Value, False) then", "RaiseException(",
            "InteractiveUpdateStatus := Value");
        Assert.Contains("(Attributes and $10) <> 0", write);
        Assert.Contains("(Attributes and $400) <> 0", write);
    }

    [Fact]
    public void InteractiveUpdateDisablesSetupLaunchWhileNormalManualPostInstallRunRemainsAvailable()
    {
        var script = InstallerScript();
        var run = Section(script, "[Run]", "[Code]");
        Assert.Contains("Flags: postinstall nowait skipifsilent unchecked; Check: ManualExitAllowsPostInstallRun", run);
        var check = Section(script, "function ManualExitAllowsPostInstallRun(", "function TargetAppExecutable(");
        InOrder(check, "if InteractiveUpdateMode then begin Result := False; exit; end", "if ManualExitStarted",
            "RaiseException(ManualExitFailure('run', 'release_not_confirmed'))", "Result := True");
    }

    private static string InstallerScript()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "installer", "DanmuApi.iss");
            if (File.Exists(path)) return File.ReadAllText(path).Replace("\r\n", "\n");
        }
        throw new FileNotFoundException("Cannot locate the production installer template.");
    }

    private static string Section(string script, string start, string end)
    {
        var begin = script.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0, $"Missing section: {start}");
        var finish = script.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(finish > begin, $"Missing section end: {end}");
        return script[begin..finish];
    }

    private static void InOrder(string text, params string[] expected)
    {
        var position = 0;
        foreach (var item in expected)
        {
            var next = text.IndexOf(item, position, StringComparison.Ordinal);
            Assert.True(next >= position, $"Missing or out-of-order source contract: {item}");
            position = next + item.Length;
        }
    }
}
