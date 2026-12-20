#ifndef SourceDir
  #define SourceDir "..\artifacts\release-publish"
#endif
#ifndef AppVersion
  #define AppVersion "0.1.1"
#endif
#ifndef OutputRoot
  #define OutputRoot "..\artifacts\release"
#endif
#ifndef ArchName
  #define ArchName "x64"
#endif
[Setup]
AppId={{D6F1E4DB-9C73-4DE2-B985-9DAF96B8E9B4}
AppName=弹幕API
AppVersion={#AppVersion}
AppPublisher=Danmu API
VersionInfoDescription=DanmuApi.Setup.InteractiveUpdate.1
DefaultDirName={autopf}\DanmuApi
DefaultGroupName=弹幕API
DisableProgramGroupPage=yes
#if ArchName == "x86"
; 32-bit Windows only: a 64-bit machine should use its own package.
ArchitecturesAllowed=x86
#elif ArchName == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
; x64compatible also matches Arm64 Windows 11, so an existing x64 install keeps updating itself.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
PrivilegesRequired=admin
OutputDir={#OutputRoot}
OutputBaseFilename=DanmuApi-{#AppVersion}-win-{#ArchName}-setup
SetupIconFile=..\assets\icons\danmuapi.ico
UninstallDisplayIcon={app}\DanmuApi.App.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=no
RestartApplications=no
SignTool=DanmuSign
SignedUninstaller=yes
; 每次安装都写日志。旧文案让人“查看安装日志”，但双击安装默认不产生日志，失败后无从排查。
SetupLogging=yes

[Files]
; 手工安装的停止逻辑只做“按精确路径结束目标进程”：枚举与结束由这份脚本完成，不再启动随包的退出控制器。
Source: "Stop-TargetInstance.ps1"; DestDir: "{tmp}"; Flags: dontcopy
Source: "{#SourceDir}\*.exe"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: EnsureManualExit
Source: "{#SourceDir}\*.dll"; DestDir: "{app}"; Flags: ignoreversion; BeforeInstall: EnsureManualExit
Source: "{#SourceDir}\runtime-bundle\*"; DestDir: "{app}\runtime-bundle"; Flags: ignoreversion recursesubdirs createallsubdirs; BeforeInstall: EnsureManualExit
Source: "{#SourceDir}\git\*"; DestDir: "{app}\git"; Flags: ignoreversion recursesubdirs createallsubdirs; BeforeInstall: EnsureManualExit

[Icons]
Name: "{autoprograms}\弹幕API"; Filename: "{app}\DanmuApi.App.exe"; AppUserModelID: "DanmuApi.Windows"
Name: "{autodesktop}\弹幕API"; Filename: "{app}\DanmuApi.App.exe"; Tasks: desktopicon; AppUserModelID: "DanmuApi.Windows"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加快捷方式："

[InstallDelete]
Type: files; Name: "{autoprograms}\Danmu API.lnk"
Type: files; Name: "{autodesktop}\Danmu API.lnk"

[Run]
; Postinstall uses Inno's default RunAsOriginalUser context, not the helper's captured
; target token. If Setup was already elevated at launch, Inno cannot recover an
; unelevated original user; never substitute another profile/token as a fallback.
Filename: "{app}\DanmuApi.App.exe"; Description: "启动 弹幕API"; Flags: postinstall nowait skipifsilent unchecked; Check: ManualExitAllowsPostInstallRun

[Code]
type
  { Inno's script host is 32-bit for every target architecture: 68/16/12 bytes. }
  TRelayStartupInfo = record
    Size: LongWord;
    Reserved, Desktop, Title: LongWord;
    X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute, Flags: LongWord;
    ShowWindow, ReservedSize: Word;
    ReservedBytes, InputHandle, OutputHandle, ErrorHandle: LongWord;
  end;
  TRelayProcessInformation = record
    ProcessHandle, ThreadHandle, ProcessId, ThreadId: LongWord;
  end;
  TManualSecurityAttributes = record
    Size, Descriptor, InheritHandle: LongWord;
  end;
const
  LegacyCode = '{E56FCF01-A357-33A6-8C20-41C23E8D1B97}';
  LegacyUninstall = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{E56FCF01-A357-33A6-8C20-41C23E8D1B97}';
  CurrentUninstall = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{D6F1E4DB-9C73-4DE2-B985-9DAF96B8E9B4}_is1';
// A 32-bit build cannot read the 64-bit registry view, so its uninstall and legacy lookups use HKLM32.
#if ArchName == "x86"
  RegRoot = HKLM32;
#else
  RegRoot = HKLM64;
#endif
var
  LegacyPresent: Boolean;
  LegacyDirectory: String;
  ManualExitHandle, ManualExitPid: LongWord;
  ManualExitDirectory, ManualExitLog: String;
  ManualExitStarted, ManualExitPrepared, ManualExitReleased: Boolean;
  ManualExitCancelExpected: Boolean;
  InteractiveUpdateMode: Boolean;
  InteractiveUpdateDirectory, InteractiveUpdateStatusPath, InteractiveUpdateStatus: String;

function CreateFile(Name: String; Access, Share, Security, Creation, Flags, Template: LongWord): LongWord;
  external 'CreateFileW@kernel32.dll stdcall';
function CreateInheritedManualFile(Name: String; Access, Share: LongWord;
  var Security: TManualSecurityAttributes; Creation, Flags, Template: LongWord): LongWord;
  external 'CreateFileW@kernel32.dll stdcall';
function CreateManualDirectory(Name: String; Security: LongWord): Boolean;
  external 'CreateDirectoryW@kernel32.dll stdcall';
function CloseHandle(Handle: LongWord): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function NativeGetLastError(): LongWord;
  external 'GetLastError@kernel32.dll stdcall';
function GetInteractiveFileAttributes(Name: String): LongWord;
  external 'GetFileAttributesW@kernel32.dll stdcall';
function ReadManualFile(Handle: LongWord; Buffer: AnsiString; Count: LongWord;
  var BytesRead: LongWord; Overlapped: LongWord): Boolean;
  external 'ReadFile@kernel32.dll stdcall';
function WriteManualFile(Handle: LongWord; Buffer: AnsiString; Count: LongWord;
  var BytesWritten: LongWord; Overlapped: LongWord): Boolean;
  external 'WriteFile@kernel32.dll stdcall';
function MoveManualFile(ExistingPath, NewPath: String): Boolean;
  external 'MoveFileW@kernel32.dll stdcall';

function MsiQueryProductState(Product: String): Integer;
  external 'MsiQueryProductStateW@msi.dll stdcall';

function CompareVersion(Left, Right: String): Integer;
var
  I, P, A, B: Integer;
  Part: String;
begin
  Result := 0;
  for I := 1 to 3 do begin
    P := Pos('.', Left);
    if P = 0 then P := Length(Left) + 1;
    Part := Copy(Left, 1, P - 1);
    A := StrToIntDef(Part, -1);
    Delete(Left, 1, P);
    P := Pos('.', Right);
    if P = 0 then P := Length(Right) + 1;
    Part := Copy(Right, 1, P - 1);
    B := StrToIntDef(Part, -1);
    Delete(Right, 1, P);
    if (A < 0) or (B < 0) then RaiseException('安装版本号无效');
    if A > B then begin Result := 1; exit; end;
    if A < B then begin Result := -1; exit; end;
  end;
end;

{ InteractiveUpdate.1 is selected by the helper only after package trust/hash checks.
  Old UPDATEPARENT/UPDATEREADY invocations retain their complete external handshake. }
function InteractiveUpdateFailure(Phase, Reason: String): String;
begin
  Log('ERROR: installer-interactive-update phase=' + Phase + ' reason=' + Reason);
  Result := '可见更新准备或安装失败，已停止安装。请查看安装日志：' + ExpandConstant('{log}');
end;

function HasSetupParameter(Name: String): Boolean;
var
  I: Integer;
  Argument, Prefix: String;
begin
  Result := False;
  Prefix := '/' + Uppercase(Name);
  for I := 1 to ParamCount do begin
    Argument := Uppercase(ParamStr(I));
    if (Argument = Prefix) or (Copy(Argument, 1, Length(Prefix) + 1) = Prefix + '=') then begin
      Result := True; exit;
    end;
  end;
end;

function ReadInteractiveParameter(Name: String; var Present: Boolean; var Value: String): String;
var
  I: Integer;
  Argument, Prefix: String;
begin
  Result := '';
  Present := False;
  Value := '';
  Prefix := '/' + Uppercase(Name);
  for I := 1 to ParamCount do begin
    Argument := ParamStr(I);
    if Uppercase(Argument) = Prefix then begin
      Result := InteractiveUpdateFailure('parameters', Lowercase(Name) + '_missing_value'); exit;
    end;
    if Uppercase(Copy(Argument, 1, Length(Prefix) + 1)) = Prefix + '=' then begin
      if Present then begin
        Result := InteractiveUpdateFailure('parameters', Lowercase(Name) + '_duplicate'); exit;
      end;
      Present := True;
      Value := Copy(Argument, Length(Prefix) + 2, Length(Argument));
      if Value = '' then begin
        Result := InteractiveUpdateFailure('parameters', Lowercase(Name) + '_empty'); exit;
      end;
    end;
  end;
end;

{ No UNC/device/relative paths, ADS, dot components, trailing dots/spaces, or
  ambiguous separators. Existing directories are checked separately for reparse points. }
function IsInteractiveOrdinaryPath(Path: String): Boolean;
var
  I, ComponentStart: Integer;
  Character: Char;
  Drive: String;
begin
  Result := False;
  if Length(Path) < 3 then exit;
  Drive := Uppercase(Copy(Path, 1, 1));
  if (Drive < 'A') or (Drive > 'Z') or (Path[2] <> ':') or (Path[3] <> '\') then exit;
  if Pos('..', Path) > 0 then exit;
  ComponentStart := 4;
  for I := 4 to Length(Path) do begin
    Character := Path[I];
    if (Ord(Character) < 32) or (Character = ':') or (Character = '/') or
       (Character = '"') or (Character = '*') or (Character = '?') or
       (Character = '<') or (Character = '>') or (Character = '|') then exit;
    if Character = '\' then begin
      if (I = ComponentStart) or (Path[I - 1] = '.') or (Path[I - 1] = ' ') then exit;
      ComponentStart := I + 1;
    end;
  end;
  if Length(Path) > 3 then
    if (ComponentStart > Length(Path)) or (Path[Length(Path)] = '.') or
       (Path[Length(Path)] = ' ') then exit;
  Result := True;
end;

function ValidateInteractiveDirectories(Directory: String): String;
var
  Path: String;
  Attributes, WinError: LongWord;
begin
  Result := '';
  Path := Directory;
  while True do begin
    Attributes := GetInteractiveFileAttributes(Path);
    if Attributes = $FFFFFFFF then begin
      WinError := NativeGetLastError();
      Log('ERROR: installer-interactive-update phase=path reason=directory_attributes_failed win32=' + IntToStr(WinError));
      Result := InteractiveUpdateFailure('path', 'directory_unavailable'); exit;
    end;
    if ((Attributes and $10) = 0) or ((Attributes and $400) <> 0) then begin
      Result := InteractiveUpdateFailure('path', 'not_ordinary_directory'); exit;
    end;
    if Length(Path) = 3 then exit;
    Path := RemoveBackslashUnlessRoot(ExtractFileDir(Path));
  end;
end;

function IsInteractiveJobId(Value: String): Boolean;
var
  I: Integer;
  Character: Char;
begin
  Result := False;
  { ApplicationUpdateViewModel creates Guid.NewGuid().ToString("N") task directories. }
  if Length(Value) <> 32 then exit;
  Value := Lowercase(Value);
  for I := 1 to Length(Value) do begin
    Character := Value[I];
    if not (((Character >= '0') and (Character <= '9')) or
      ((Character >= 'a') and (Character <= 'f'))) then exit;
  end;
  Result := True;
end;

function ValidateInteractiveStatusPath(): String;
var
  Root, JobDirectory: String;
begin
  Result := '';
  if not IsInteractiveOrdinaryPath(InteractiveUpdateStatusPath) then begin
    Result := InteractiveUpdateFailure('path', 'invalid_status_path'); exit;
  end;
  Root := RemoveBackslashUnlessRoot(ExpandConstant('{localappdata}\DanmuApi\app-updates'));
  JobDirectory := ExtractFileDir(InteractiveUpdateStatusPath);
  if (CompareText(ExtractFileDir(JobDirectory), Root) <> 0) or
     not IsInteractiveJobId(ExtractFileName(JobDirectory)) or
     (ExtractFileName(InteractiveUpdateStatusPath) <> 'installer.status') then begin
    Result := InteractiveUpdateFailure('path', 'status_outside_update_job'); exit;
  end;
  Result := ValidateInteractiveDirectories(JobDirectory);
end;

function InitializeInteractiveUpdateParameters(): String;
var
  Present: Boolean;
  Value: String;
  Attributes, WinError: LongWord;
begin
  Result := '';
  InteractiveUpdateMode := False;
  Result := ReadInteractiveParameter('UPDATEUI', Present, Value);
  if Result <> '' then exit;
  if not Present then begin
    if HasSetupParameter('UPDATESTATUS') then
      Result := InteractiveUpdateFailure('parameters', 'status_without_updateui');
    exit;
  end;
  if Value <> '1' then begin
    Result := InteractiveUpdateFailure('parameters', 'unsupported_updateui'); exit;
  end;
  if HasSetupParameter('UPDATEPARENT') or HasSetupParameter('UPDATEREADY') then begin
    Result := InteractiveUpdateFailure('parameters', 'mixed_update_protocols'); exit;
  end;
  if WizardSilent or HasSetupParameter('SILENT') or HasSetupParameter('VERYSILENT') or
     HasSetupParameter('SUPPRESSMSGBOXES') then begin
    Result := InteractiveUpdateFailure('parameters', 'interactive_mode_required'); exit;
  end;
  if HasSetupParameter('TASKS') or HasSetupParameter('MERGETASKS') or HasSetupParameter('NOICONS') then begin
    Result := InteractiveUpdateFailure('parameters', 'shortcut_override_forbidden'); exit;
  end;
  Result := ReadInteractiveParameter('DIR', Present, Value);
  if Result <> '' then exit;
  if not Present then begin
    Result := InteractiveUpdateFailure('parameters', 'dir_required'); exit;
  end;
  InteractiveUpdateDirectory := RemoveBackslashUnlessRoot(Value);
  if not IsInteractiveOrdinaryPath(InteractiveUpdateDirectory) then begin
    Result := InteractiveUpdateFailure('path', 'invalid_install_directory'); exit;
  end;
  Result := ValidateInteractiveDirectories(InteractiveUpdateDirectory);
  if Result <> '' then exit;
  Attributes := GetInteractiveFileAttributes(AddBackslash(InteractiveUpdateDirectory) + 'DanmuApi.App.exe');
  if Attributes = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    Log('ERROR: installer-interactive-update phase=path reason=target_attributes_failed win32=' + IntToStr(WinError));
    Result := InteractiveUpdateFailure('path', 'target_unavailable'); exit;
  end;
  if ((Attributes and $10) <> 0) or ((Attributes and $400) <> 0) then begin
    Result := InteractiveUpdateFailure('path', 'not_ordinary_target'); exit;
  end;
  Result := ReadInteractiveParameter('UPDATESTATUS', Present, InteractiveUpdateStatusPath);
  if Result <> '' then exit;
  if not Present then begin
    Result := InteractiveUpdateFailure('parameters', 'status_required'); exit;
  end;
  Result := ValidateInteractiveStatusPath();
  if Result <> '' then exit;
  if FileExists(InteractiveUpdateStatusPath) or DirExists(InteractiveUpdateStatusPath) then begin
    Result := InteractiveUpdateFailure('status', 'status_already_exists'); exit;
  end;
  InteractiveUpdateMode := True;
end;

function CreateInteractiveUpdateStatus(): String;
var
  Handle, BytesWritten, WinError: LongWord;
  Text: AnsiString;
begin
  Result := ValidateInteractiveStatusPath();
  if Result <> '' then exit;
  { CREATE_NEW rejects reused jobs and closes the check/create race. Never overwrite
    an initial marker; the helper must also inspect Setup exit code and original EXE hash. }
  Handle := CreateFile(InteractiveUpdateStatusPath, $40000000, 0, 0, 1, $80, 0);
  if Handle = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    Log('ERROR: installer-interactive-update phase=status reason=create_new_failed win32=' + IntToStr(WinError));
    Result := InteractiveUpdateFailure('status', 'ready_create_failed'); exit;
  end;
  try
    Text := 'ready';
    if not WriteManualFile(Handle, Text, Length(Text), BytesWritten, 0) then begin
      WinError := NativeGetLastError();
      Log('ERROR: installer-interactive-update phase=status reason=ready_write_failed win32=' + IntToStr(WinError));
      Result := InteractiveUpdateFailure('status', 'ready_write_failed');
    end else if BytesWritten <> LongWord(Length(Text)) then
      Result := InteractiveUpdateFailure('status', 'ready_short_write');
  finally
    if not CloseHandle(Handle) then begin
      WinError := NativeGetLastError();
      Log('ERROR: installer-interactive-update phase=status reason=ready_close_failed win32=' + IntToStr(WinError));
      Result := InteractiveUpdateFailure('status', 'ready_close_failed');
    end;
  end;
  if Result = '' then InteractiveUpdateStatus := 'ready';
end;

procedure WriteInteractiveUpdateStatus(Value: String);
var
  Failure: String;
  Attributes, WinError: LongWord;
begin
  if not InteractiveUpdateMode then exit;
  { Never regress installing to prepared if Inno calls preparation again. Unknown,
    missing or partial markers cannot become evidence of an untouched cancellation. }
  if not (((Value = 'prepared') and ((InteractiveUpdateStatus = 'ready') or (InteractiveUpdateStatus = 'prepared'))) or
          ((Value = 'installing') and (InteractiveUpdateStatus = 'prepared')) or
          ((Value = 'installed') and (InteractiveUpdateStatus = 'installing'))) then
    RaiseException(InteractiveUpdateFailure('status', 'invalid_transition'));
  Failure := ValidateInteractiveStatusPath();
  if Failure <> '' then RaiseException(Failure);
  Attributes := GetInteractiveFileAttributes(InteractiveUpdateStatusPath);
  if Attributes = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    Log('ERROR: installer-interactive-update phase=status reason=marker_attributes_failed win32=' + IntToStr(WinError));
    RaiseException(InteractiveUpdateFailure('status', 'marker_unavailable'));
  end;
  if ((Attributes and $10) <> 0) or ((Attributes and $400) <> 0) then
    RaiseException(InteractiveUpdateFailure('status', 'not_ordinary_marker'));
  if not SaveStringToFile(InteractiveUpdateStatusPath, Value, False) then
    RaiseException(InteractiveUpdateFailure('status', Value + '_write_failed'));
  InteractiveUpdateStatus := Value;
  Log('installer-interactive-update phase=status state=' + Value);
end;

function InitializeSetup(): Boolean;
var
  Version, Name, Failure: String;
begin
  Result := False;
  Failure := InitializeInteractiveUpdateParameters();
  if Failure <> '' then begin
    MsgBox(Failure, mbError, MB_OK); exit;
  end;
  if RegQueryStringValue(RegRoot, CurrentUninstall, 'DisplayVersion', Version) then
    if CompareVersion(Version, '{#AppVersion}') > 0 then begin
      MsgBox('已安装更新版本，不能降级。', mbError, MB_OK);
      exit;
    end;
  LegacyPresent := MsiQueryProductState(LegacyCode) = 5;
  if InteractiveUpdateMode and LegacyPresent then begin
    MsgBox(InteractiveUpdateFailure('parameters', 'legacy_migration_requires_manual_install'), mbError, MB_OK); exit;
  end;
  if LegacyPresent then begin
    if not RegQueryStringValue(RegRoot, LegacyUninstall, 'DisplayName', Name) or
       not RegQueryStringValue(RegRoot, LegacyUninstall, 'DisplayVersion', Version) then begin
      MsgBox('旧版 MSI 身份信息不完整，停止迁移。', mbError, MB_OK);
      exit;
    end;
    if (Name <> '弹幕API') or (Version <> '0.1.0') then begin
      MsgBox('旧版 MSI 元数据与发布记录不一致，停止迁移。', mbError, MB_OK);
      exit;
    end;
    RegQueryStringValue(RegRoot, LegacyUninstall, 'InstallLocation', LegacyDirectory);
    if MsgBox('检测到 Kotlin 测试版。安装将移除旧应用并保留核心、配置和日志。请先从旧版托盘退出并停止服务。继续？', mbConfirmation, MB_YESNO) <> IDYES then exit;
  end;
  if InteractiveUpdateMode then begin
    Failure := CreateInteractiveUpdateStatus();
    if Failure <> '' then begin
      MsgBox(Failure, mbError, MB_OK); exit;
    end;
  end;
  Result := True;
end;

procedure InitializeWizard();
begin
  if InteractiveUpdateMode then begin
    WizardForm.DirEdit.Text := InteractiveUpdateDirectory;
    WizardForm.DirEdit.Enabled := False;
    WizardForm.DirBrowseButton.Enabled := False;
    WizardForm.GroupEdit.Enabled := False;
    WizardForm.GroupBrowseButton.Enabled := False;
    WizardForm.NoIconsCheck.Enabled := False;
    WizardForm.TasksList.Enabled := False;
  end else if LegacyPresent and (LegacyDirectory <> '') then
    WizardForm.DirEdit.Text := RemoveBackslashUnlessRoot(LegacyDirectory);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := InteractiveUpdateMode and ((PageID = wpSelectDir) or
    (PageID = wpSelectProgramGroup) or (PageID = wpSelectTasks));
end;

function OpenProcess(Access: LongWord; Inherit: Boolean; Pid: LongWord): LongWord;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle, Timeout: LongWord): LongWord;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function GetCurrentProcessId(): LongWord;
  external 'GetCurrentProcessId@kernel32.dll stdcall';
function GetExitCodeProcess(Handle: LongWord; var ExitCode: LongWord): Boolean;
  external 'GetExitCodeProcess@kernel32.dll stdcall';
function CreateProcess(ApplicationName, CommandLine: String;
  ProcessSecurity, ThreadSecurity: LongWord; InheritHandles: Boolean;
  CreationFlags: LongWord; Environment: String; CurrentDirectory: String;
  var StartupInfo: TRelayStartupInfo; var ProcessInfo: TRelayProcessInformation): Boolean;
  external 'CreateProcessW@kernel32.dll stdcall';
function GetRelayEnvironmentStrings(): LongWord;
  external 'GetEnvironmentStringsW@kernel32.dll stdcall';
function FreeRelayEnvironmentStrings(Environment: LongWord): Boolean;
  external 'FreeEnvironmentStringsW@kernel32.dll stdcall';
function RelayStringLength(Value: LongWord): Integer;
  external 'lstrlenW@kernel32.dll stdcall';
function CopyRelayString(Destination: String; Source: LongWord): LongWord;
  external 'lstrcpyW@kernel32.dll stdcall';
function NativeCompareRelayKeys(LeftKey: String; LeftCount: Integer;
  RightKey: String; RightCount: Integer; IgnoreCase: Boolean): Integer;
  external 'CompareStringOrdinal@kernel32.dll stdcall';

function IsRelayRuntimeEnvironment(Entry: String): Boolean;
begin
  Entry := Uppercase(Entry);
  Result := (Pos('DOTNET_', Entry) = 1) or (Pos('CORECLR_', Entry) = 1) or
    (Pos('COMPLUS_', Entry) = 1) or (Pos('COR_', Entry) = 1) or
    (Pos('COREHOST_', Entry) = 1);
end;

{ String indexes/Copy/Length are UTF-16 code-unit based. Inno Pos may return an
  ANSI byte index, so it must not locate a delimiter in a Unicode environment entry.
  Ordinary entries use their first '='; drive entries such as '=C:=C:\dir' use the second. }
function RelayEnvironmentKey(Entry: String): String;
var
  I, StartIndex: Integer;
begin
  if Length(Entry) = 0 then RaiseException('安装辅助程序环境变量为空');
  StartIndex := 1;
  if Entry[1] = '=' then StartIndex := 2;
  for I := StartIndex to Length(Entry) do begin
    if Entry[I] = '=' then begin
      if I = StartIndex then RaiseException('安装辅助程序环境变量键无效');
      Result := Copy(Entry, 1, I - 1);
      exit;
    end;
  end;
  RaiseException('安装辅助程序环境变量缺少分隔符');
end;

function CompareRelayEnvironmentKeys(Left, Right: String): Integer;
var
  LeftKey, RightKey: String;
  Order: Integer;
  WinError: LongWord;
begin
  LeftKey := RelayEnvironmentKey(Left);
  RightKey := RelayEnvironmentKey(Right);
  Order := NativeCompareRelayKeys(LeftKey, Length(LeftKey), RightKey, Length(RightKey), True);
  if Order = 0 then begin
    WinError := NativeGetLastError();
    Log('ERROR: installer-manual-exit phase=environment reason=ordinal_compare_failed win32=' + IntToStr(WinError));
    RaiseException('无法按键名排序安装辅助程序环境，错误码 ' + IntToStr(WinError));
  end;
  if (Order < 1) or (Order > 3) then
    RaiseException('安装辅助程序环境键比较返回无效结果');
  Result := Order - 2;
end;

{ Copy while the Win32 snapshot is owned. Preserve non-runtime entries including
  SystemRoot/TEMP and =C: keys; never change Setup's own environment. }
function BuildRelayEnvironmentBlock(): String;
var
  Snapshot, Cursor, WinError: LongWord;
  EntryLength, I, J, Count: Integer;
  Entry, Failure: String;
  Entries: TArrayOfString;
begin
  Result := '';
  Failure := '';
  Snapshot := GetRelayEnvironmentStrings();
  if Snapshot = 0 then
    RaiseException('无法读取安装辅助程序的运行环境，错误码 ' + IntToStr(NativeGetLastError()));
  try
    try
      Cursor := Snapshot;
      EntryLength := RelayStringLength(Cursor);
      while EntryLength <> 0 do begin
        SetLength(Entry, EntryLength);
        if CopyRelayString(Entry, Cursor) = 0 then
          RaiseException('无法复制安装辅助程序的运行环境，错误码 ' + IntToStr(NativeGetLastError()));
        if not IsRelayRuntimeEnvironment(Entry) then begin
          Count := GetArrayLength(Entries);
          SetArrayLength(Entries, Count + 1);
          Entries[Count] := Entry;
        end;
        Cursor := Cursor + (EntryLength + 1) * 2;
        EntryLength := RelayStringLength(Cursor);
      end;
      Count := GetArrayLength(Entries);
      SetArrayLength(Entries, Count + 1);
      Entries[Count] := 'DOTNET_EnableDiagnostics=0';
      { Stable Windows ordinal key-name order, independently owned UTF-16, double NUL.
        Comparing full entries is wrong for CommonProgramFiles vs CommonProgramFiles(x86). }
      for I := 1 to GetArrayLength(Entries) - 1 do begin
        Entry := Entries[I];
        J := I;
        while J > 0 do begin
          if CompareRelayEnvironmentKeys(Entries[J - 1], Entry) <= 0 then break;
          Entries[J] := Entries[J - 1];
          J := J - 1;
        end;
        Entries[J] := Entry;
      end;
      for I := 0 to GetArrayLength(Entries) - 1 do
        Result := Result + Entries[I] + #0;
      Result := Result + #0;
    except
      Failure := GetExceptionMessage();
    end;
  finally
    if not FreeRelayEnvironmentStrings(Snapshot) then begin
      WinError := NativeGetLastError();
      if Failure <> '' then Failure := Failure + #13#10;
      Failure := Failure + '无法释放安装辅助程序环境快照，错误码 ' + IntToStr(WinError);
    end;
  end;
  if Failure <> '' then RaiseException(Failure);
end;

procedure LogManualNativeFailure(Phase, Reason: String; WinError: LongWord);
begin
  Log('ERROR: installer-manual-exit phase=' + Phase + ' reason=' + Reason +
    ' win32=' + IntToStr(WinError));
end;

{ Native reads are bounded even if the helper failed before writing any marker.
  Sharing permits reading the inherited stdout/stderr file while the helper lives. }
function ReadBoundedManualFile(Path: String; Limit: Integer; var Text: AnsiString): Boolean;
var
  Handle, BytesRead, WinError: LongWord;
begin
  Result := False;
  Text := '';
  Handle := CreateFile(Path, $80000000, 3, 0, 3, $80, 0);
  if Handle = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    LogManualNativeFailure('diagnostic', 'open_failed', WinError); exit;
  end;
  try
    SetLength(Text, Limit + 1);
    if not ReadManualFile(Handle, Text, Limit + 1, BytesRead, 0) then begin
      WinError := NativeGetLastError();
      LogManualNativeFailure('diagnostic', 'read_failed', WinError); exit;
    end;
    SetLength(Text, BytesRead);
    Result := True;
  finally
    if not CloseHandle(Handle) then begin
      WinError := NativeGetLastError();
      LogManualNativeFailure('diagnostic', 'close_failed', WinError);
      Result := False;
    end;
  end;
end;

procedure LogManualDiagnosticFile(Path: String);
var
  Text: AnsiString;
  Line: String;
  I, P: Integer;
  Safe: Boolean;
begin
  if not FileExists(Path) then exit;
  if not ReadBoundedManualFile(Path, 8192, Text) then exit;
  if Length(Text) > 8192 then begin
    Log('ERROR: installer-manual-exit phase=diagnostic reason=output_bounded limit=8192');
    SetLength(Text, 8192);
    { Do not log a partially read final diagnostic. }
    while (Length(Text) > 0) and (Text[Length(Text)] <> #10) do
      SetLength(Text, Length(Text) - 1);
  end;
  while Length(Text) > 0 do begin
    P := Pos(#10, Text);
    if P = 0 then P := Length(Text) + 1;
    Line := String(Copy(Text, 1, P - 1));
    Delete(Text, 1, P);
    if (Length(Line) > 0) and (Line[Length(Line)] = #13) then
      SetLength(Line, Length(Line) - 1);
    { Only the helper's fixed safe phase/reason/type/HRESULT format enters logs.
      Arbitrary runtime stderr, exception bodies, environment and commands do not. }
    Safe := (Length(Line) <= 512) and
      (Pos('installer-manual-exit phase=', Line) = 1) and
      (Pos(' reason=', Line) > 0) and (Pos(' type=', Line) > 0) and
      (Pos(' HRESULT=', Line) > 0);
    for I := 1 to Length(Line) do
      if (Ord(Line[I]) < 32) or (Ord(Line[I]) > 126) then Safe := False;
    if Safe then Log(Line)
    else if Line <> '' then
      Log('ERROR: installer-manual-exit phase=diagnostic reason=non_protocol_output_omitted');
  end;
end;

procedure LogManualDiagnostics();
begin
  if ManualExitDirectory <> '' then
    LogManualDiagnosticFile(ManualExitDirectory + '\error.txt');
  if ManualExitLog <> '' then LogManualDiagnosticFile(ManualExitLog);
end;

function ManualExitFailure(Phase, Reason: String): String;
begin
  Log('ERROR: installer-manual-exit phase=' + Phase + ' reason=' + Reason);
  LogManualDiagnostics();
  Result := '无法确认弹幕 API 已安全退出或安装保护已完成，已停止安装。' + #13#10 +
    '请完全退出应用后重新运行安装器；详细原因请查看安装日志。';
end;

function ReadManualMarker(Name: String; var Present: Boolean): Boolean;
var
  Text: AnsiString;
begin
  Present := False;
  Result := True;
  if not FileExists(ManualExitDirectory + '\' + Name) then exit;
  Result := ReadBoundedManualFile(ManualExitDirectory + '\' + Name, 32, Text);
  if not Result then exit;
  if String(Text) <> Name then begin
    Log('ERROR: installer-manual-exit phase=marker reason=invalid_' + Name);
    Result := False; exit;
  end;
  Present := True;
end;

function SignalManualExit(Name: String): Boolean;
var
  Handle, BytesWritten, WinError: LongWord;
  Present: Boolean;
  Text: AnsiString;
begin
  { A repeated finish is idempotent only after validating its fixed contents. }
  Result := ReadManualMarker(Name, Present);
  if not Result or Present then exit;
  Result := False;
  Handle := CreateFile(ManualExitDirectory + '\' + Name + '.pending', $40000000, 0, 0, 1, $80, 0);
  if Handle = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    LogManualNativeFailure('signal', Name + '_create_failed', WinError); exit;
  end;
  try
    Text := AnsiString(Name);
    if not WriteManualFile(Handle, Text, Length(Text), BytesWritten, 0) then begin
      WinError := NativeGetLastError();
      LogManualNativeFailure('signal', Name + '_write_failed', WinError); exit;
    end;
    Result := BytesWritten = LongWord(Length(Text));
    if not Result then
      Log('ERROR: installer-manual-exit phase=signal reason=' + Name + '_short_write expected=' +
        IntToStr(Length(Text)) + ' written=' + IntToStr(BytesWritten));
  finally
    if not CloseHandle(Handle) then begin
      WinError := NativeGetLastError();
      LogManualNativeFailure('signal', Name + '_close_failed', WinError);
      Result := False;
    end;
  end;
  if not Result then exit;
  { Publish only closed, complete contents; the helper must never see an empty signal. }
  Result := MoveManualFile(ManualExitDirectory + '\' + Name + '.pending',
    ManualExitDirectory + '\' + Name);
  if not Result then begin
    WinError := NativeGetLastError();
    LogManualNativeFailure('signal', Name + '_publish_failed', WinError);
  end;
end;

function LogManualExitCode(Phase: String; var Code: LongWord): Boolean;
var
  WinError: LongWord;
begin
  Result := GetExitCodeProcess(ManualExitHandle, Code);
  if not Result then begin
    WinError := NativeGetLastError();
    LogManualNativeFailure(Phase, 'exit_code_failed', WinError);
  end else
    Log('installer-manual-exit phase=' + Phase + ' exitCode=' + IntToStr(Int64(Code)));
end;

function ManualHelperAlive(Phase: String): Boolean;
var
  WaitResult, WinError, Code: LongWord;
begin
  Result := False;
  if ManualExitHandle = 0 then begin
    Log('ERROR: installer-manual-exit phase=' + Phase + ' reason=missing_process_handle'); exit;
  end;
  WaitResult := WaitForSingleObject(ManualExitHandle, 0);
  if WaitResult = 258 then begin Result := True; exit; end;
  if WaitResult = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    LogManualNativeFailure(Phase, 'WAIT_FAILED', WinError);
  end else if WaitResult = 0 then begin
    LogManualExitCode(Phase, Code);
    Log('ERROR: installer-manual-exit phase=' + Phase + ' reason=helper_exited');
  end else
    Log('ERROR: installer-manual-exit phase=' + Phase + ' unexpectedWait=' + IntToStr(Int64(WaitResult)));
  LogManualDiagnostics();
end;

procedure EnsureManualExit();
begin
  if not ManualExitStarted or ManualExitReleased then exit;
  if not ManualExitPrepared then RaiseException(ManualExitFailure('copy', 'not_prepared'));
  if not ManualHelperAlive('copy') then RaiseException(ManualExitFailure('copy', 'helper_not_alive'));
  if FileExists(ManualExitDirectory + '\error.txt') then
    RaiseException(ManualExitFailure('copy', 'helper_error'));
end;

function StartManualExit(): String;
var
  RelayPath, CommandLine, EnvironmentBlock: String;
  OutputHandle, InputHandle, WinError: LongWord;
  StartupInfo: TRelayStartupInfo;
  ProcessInfo: TRelayProcessInformation;
  Security: TManualSecurityAttributes;
  Started: Boolean;
begin
  Result := '';
  ManualExitDirectory := ExpandConstant('{tmp}\manual-exit');
  ManualExitLog := ExpandConstant('{tmp}\manual-exit-stderr.log');
  if not CreateManualDirectory(ManualExitDirectory, 0) then begin
    WinError := NativeGetLastError();
    LogManualNativeFailure('start', 'state_directory_create_failed', WinError);
    Result := ManualExitFailure('start', 'state_directory_failed'); exit;
  end;
  { The elevated Setup creates the fixed directory under protected Inno temp;
    the helper verifies its creator, trust and exact target, not string short paths. }
  ExtractTemporaryFile('DanmuApi.InstallExit.exe');
  RelayPath := ExpandConstant('{tmp}\DanmuApi.InstallExit.exe');
  CommandLine := '"' + RelayPath + '" --installer-manual-exit ' +
    IntToStr(GetCurrentProcessId()) + ' "' + ExpandConstant('{app}') + '"';
  EnvironmentBlock := BuildRelayEnvironmentBlock();
  OutputHandle := 0;
  InputHandle := 0;
  Started := False;
  Security.Size := 12;
  Security.Descriptor := 0;
  Security.InheritHandle := 1;
  try
    OutputHandle := CreateInheritedManualFile(ManualExitLog, $40000000, 3, Security, 1, $80, 0);
    if OutputHandle = $FFFFFFFF then begin
      WinError := NativeGetLastError();
      OutputHandle := 0;
      LogManualNativeFailure('start', 'stderr_create_failed', WinError);
      Result := ManualExitFailure('start', 'stderr_unavailable'); exit;
    end;
    InputHandle := CreateInheritedManualFile('NUL', $80000000, 3, Security, 3, $80, 0);
    if InputHandle = $FFFFFFFF then begin
      WinError := NativeGetLastError();
      InputHandle := 0;
      LogManualNativeFailure('start', 'stdin_create_failed', WinError);
      Result := ManualExitFailure('start', 'stdin_unavailable'); exit;
    end;
    StartupInfo.Size := 68;
    { STARTF_USESTDHANDLES | STARTF_USESHOWWINDOW. No pipe/buffer deadlock. }
    StartupInfo.Flags := $00000101;
    StartupInfo.ShowWindow := SW_HIDE;
    StartupInfo.InputHandle := InputHandle;
    StartupInfo.OutputHandle := OutputHandle;
    StartupInfo.ErrorHandle := OutputHandle;
    Started := CreateProcess(RelayPath, CommandLine, 0, 0, True, $08000400,
      EnvironmentBlock, ExpandConstant('{tmp}'), StartupInfo, ProcessInfo);
    if not Started then begin
      WinError := NativeGetLastError();
      LogManualNativeFailure('start', 'CreateProcess_failed', WinError);
      Result := ManualExitFailure('start', 'helper_start_failed'); exit;
    end;
    ManualExitHandle := ProcessInfo.ProcessHandle;
    ManualExitPid := ProcessInfo.ProcessId;
    ManualExitStarted := True;
    Log('installer-manual-exit phase=start helperPid=' + IntToStr(ManualExitPid));
  finally
    if Started then
      if not CloseHandle(ProcessInfo.ThreadHandle) then begin
        WinError := NativeGetLastError();
        LogManualNativeFailure('start', 'thread_close_failed', WinError);
        Result := ManualExitFailure('start', 'handle_cleanup_failed');
      end;
    if InputHandle <> 0 then
      if not CloseHandle(InputHandle) then begin
        WinError := NativeGetLastError();
        LogManualNativeFailure('start', 'stdin_close_failed', WinError);
        Result := ManualExitFailure('start', 'handle_cleanup_failed');
      end;
    if OutputHandle <> 0 then
      if not CloseHandle(OutputHandle) then begin
        WinError := NativeGetLastError();
        LogManualNativeFailure('start', 'stderr_close_failed', WinError);
        Result := ManualExitFailure('start', 'handle_cleanup_failed');
      end;
  end;
end;

function FinishManualExit(ExpectedCode: LongWord): String;
var
  WaitResult, WinError, Code: LongWord;
  Released: Boolean;
begin
  Result := '';
  if not ManualExitStarted or ManualExitReleased then exit;
  { Also signal finish on an error: never kill the helper to release held locks. }
  if not SignalManualExit('finish') then begin
    Result := ManualExitFailure('finish', 'signal_failed'); exit;
  end;
  WaitResult := WaitForSingleObject(ManualExitHandle, 10000);
  if WaitResult = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    LogManualNativeFailure('finish', 'WAIT_FAILED', WinError);
  end;
  if WaitResult <> 0 then begin
    Log('ERROR: installer-manual-exit phase=finish waitResult=' + IntToStr(Int64(WaitResult)));
    Result := ManualExitFailure('finish', 'exit_not_confirmed'); exit;
  end;
  if not LogManualExitCode('finish', Code) then begin
    Result := ManualExitFailure('finish', 'exit_code_unavailable'); exit;
  end;
  LogManualDiagnostics();
  if Code <> ExpectedCode then begin
    Result := ManualExitFailure('finish', 'unexpected_exit_code'); exit;
  end;
  if (ExpectedCode = 0) and FileExists(ManualExitDirectory + '\error.txt') then begin
    Result := ManualExitFailure('finish', 'helper_error'); exit;
  end;
  if not ReadManualMarker('released', Released) or not Released then begin
    Result := ManualExitFailure('finish', 'release_not_confirmed'); exit;
  end;
  ManualExitReleased := True;
  Log('installer-manual-exit phase=finish reason=released');
end;

function BeginManualExit(): String;
var
  Waited: Integer;
  Prepared, Running, Requested: Boolean;
begin
  Result := '';
  if ManualExitStarted then begin
    Result := ManualExitFailure('start', 'session_already_started'); exit;
  end;
  try
    Result := StartManualExit();
  except
    Log('ERROR: installer-manual-exit phase=start exception=' + GetExceptionMessage());
    Result := ManualExitFailure('start', 'setup_exception');
  end;
  if Result <> '' then exit;
  Waited := 0;
  Requested := False;
  while True do begin
    if not ManualHelperAlive('prepare') then begin
      Result := ManualExitFailure('prepare', 'helper_not_alive'); exit;
    end;
    if FileExists(ManualExitDirectory + '\error.txt') then begin
      Result := ManualExitFailure('prepare', 'helper_error'); exit;
    end;
    if not ReadManualMarker('prepared', Prepared) then begin
      Result := ManualExitFailure('prepare', 'invalid_prepared'); exit;
    end;
    if Prepared then begin
      ManualExitPrepared := True;
      EnsureManualExit();
      Log('installer-manual-exit phase=prepare reason=prepared'); exit;
    end;
    if not Requested then begin
      if not ReadManualMarker('running', Running) then begin
        Result := ManualExitFailure('prepare', 'invalid_running'); exit;
      end;
      if Running then begin
        if not WizardSilent then
          if MsgBox('弹幕 API 正在运行。是否关闭应用并安装？' + #13#10 + #13#10 +
            '安装辅助程序会请求安全停止服务及受管内网穿透并退出，不会强杀应用。' + #13#10 +
            '0.5.13 或更早版本可能不支持自动退出；无法确认安全退出时将停止安装。' + #13#10 +
            '选择「否」将取消安装，不请求应用退出。', mbConfirmation, MB_YESNO) <> IDYES then begin
            ManualExitCancelExpected := True;
            Result := FinishManualExit(2);
            if Result = '' then Result := '安装已取消：未请求关闭弹幕 API。';
            exit;
          end;
        Log('installer-manual-exit phase=request reason=approved silent=' + IntToStr(Ord(WizardSilent)));
        if not SignalManualExit('request') then begin
          Result := ManualExitFailure('request', 'signal_failed'); exit;
        end;
        Requested := True;
        Waited := 0;
      end;
    end;
    if Waited >= 130000 then begin
      Result := ManualExitFailure('prepare', 'timeout'); exit;
    end;
    Sleep(100);
    Waited := Waited + 100;
  end;
end;

function ManualExitAllowsPostInstallRun(): Boolean;
begin
  { Only the original-user update helper may launch after an interactive update. }
  if InteractiveUpdateMode then begin Result := False; exit; end;
  if ManualExitStarted and (not ManualExitPrepared or not ManualExitReleased) then
    RaiseException(ManualExitFailure('run', 'release_not_confirmed'));
  Result := True;
end;

{ ===== 手工安装的停止策略（简化版：问一次 → 立即强制停止 → 确认可写后继续） =====
  旧的手工退出控制器（原用户令牌/profile/会话/双锁证明、130 秒等待、证明不了即中止）不再进入手工
  安装路径：没有目标实例在运行时根本不启动任何保护进程；有实例时由用户确认后直接结束它。
  应用内更新（UPDATEPARENT）分支不受影响，仍是原有的 external 握手。 }

function TargetAppExecutable(): String;
begin
  Result := ExpandConstant('{app}\DanmuApi.App.exe');
end;

{ 目标映像文件是否正在被使用：对映像文件申请独占打开，被映射的映像会以共享冲突(32)或拒绝访问(5)失败。
  文件不存在（首次安装）直接返回 False。 }
function TargetInstanceRunning(): Boolean;
var
  Handle, WinError: LongWord;
begin
  Result := False;
  if not FileExists(TargetAppExecutable()) then exit;
  Handle := CreateFile(TargetAppExecutable(), $40000000, 0, 0, 3, $80, 0);
  if Handle = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    Log('installer-stop-target probe_error=' + IntToStr(WinError));
    Result := (WinError = 32) or (WinError = 5);
    exit;
  end;
  if not CloseHandle(Handle) then
    Log('installer-stop-target probe_close_failed=' + IntToStr(NativeGetLastError()));
end;

function StopTargetViaScript(): String;
var
  ScriptPath, Parameters: String;
  ExitCode: Integer;
begin
  Result := '';
  ExtractTemporaryFile('Stop-TargetInstance.ps1');
  ScriptPath := ExpandConstant('{tmp}\Stop-TargetInstance.ps1');
  Parameters := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ScriptPath +
    '" -Target "' + TargetAppExecutable() + '"';
  if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Parameters, '',
      SW_HIDE, ewWaitUntilTerminated, ExitCode) then begin
    Log('installer-stop-target reason=script_start_failed');
    Result := '无法启动停止脚本，安装已停止。日志：' + ExpandConstant('{log}');
    exit;
  end;
  Log('installer-stop-target script_exit=' + IntToStr(ExitCode));
  if ExitCode <> 0 then
    Result := '结束弹幕 API 进程失败（退出码 ' + IntToStr(ExitCode) + '），安装已停止。' + #13#10 +
      '请从任务管理器结束 DanmuApi.App.exe 后重新运行安装器。日志：' + ExpandConstant('{log}');
end;

function StopRunningTarget(): String;
var
  Waited: LongWord;
begin
  Result := '';
  if not TargetInstanceRunning() then begin
    Log('installer-stop-target reason=no_running_instance');
    exit;
  end;
  Log('installer-stop-target reason=running_instance_detected silent=' + IntToStr(Ord(WizardSilent)));
  if not WizardSilent then
    if MsgBox('弹幕 API 正在运行，安装前必须先停止它。' + #13#10 + #13#10 +
        '安装器会强制结束正在运行的弹幕 API 进程（包括它托管的弹幕服务与内网穿透），然后继续安装。' + #13#10 +
        '如果有正在进行的下载或其他操作，请选择「否」先自行处理。' + #13#10 + #13#10 +
        '是否停止应用并继续安装？', mbConfirmation, MB_YESNO) <> IDYES then begin
      Result := '安装已取消：弹幕 API 仍在运行。你也可以从托盘退出应用后重新运行安装器。';
      exit;
    end;
  Result := StopTargetViaScript();
  if Result <> '' then exit;
  { 结束进程后确认映像文件已可独占打开；给系统一点回收时间，最多 20 秒。 }
  Waited := 0;
  while TargetInstanceRunning() do begin
    if Waited >= 20000 then begin
      Log('installer-stop-target reason=still_running_after_stop');
      Result := '弹幕 API 进程仍在运行，安装已停止。' + #13#10 +
        '请从任务管理器结束 DanmuApi.App.exe 后重新运行安装器。日志：' + ExpandConstant('{log}');
      exit;
    end;
    Sleep(250);
    Waited := Waited + 250;
  end;
  Log('installer-stop-target reason=stopped');
end;

function CheckInteractiveUpdateTargetStopped(): String;
var
  Handle, Attributes, WinError: LongWord;
begin
  Result := '';
  if CompareText(RemoveBackslashUnlessRoot(ExpandConstant('{app}')), InteractiveUpdateDirectory) <> 0 then begin
    Result := InteractiveUpdateFailure('prepare', 'install_directory_changed'); exit;
  end;
  Result := ValidateInteractiveDirectories(InteractiveUpdateDirectory);
  if Result <> '' then exit;
  Attributes := GetInteractiveFileAttributes(TargetAppExecutable());
  if Attributes = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    Log('ERROR: installer-interactive-update phase=prepare reason=target_attributes_failed win32=' + IntToStr(WinError));
    Result := InteractiveUpdateFailure('prepare', 'target_unavailable'); exit;
  end;
  if ((Attributes and $10) <> 0) or ((Attributes and $400) <> 0) then begin
    Result := InteractiveUpdateFailure('prepare', 'not_ordinary_target'); exit;
  end;
  { The helper already waited for the original app to exit. A new instance or any
    unclassified probe failure must stop this update; never force-stop it as manual install does. }
  Handle := CreateFile(TargetAppExecutable(), $40000000, 0, 0, 3, $80, 0);
  if Handle = $FFFFFFFF then begin
    WinError := NativeGetLastError();
    Log('ERROR: installer-interactive-update phase=prepare reason=target_probe_failed win32=' + IntToStr(WinError));
    Result := '弹幕 API 已重新运行或目标文件被占用，已停止更新。请完全退出应用后重试。' + #13#10 +
      '错误码 ' + IntToStr(WinError) + '。安装日志：' + ExpandConstant('{log}');
    exit;
  end;
  if not CloseHandle(Handle) then begin
    WinError := NativeGetLastError();
    Log('ERROR: installer-interactive-update phase=prepare reason=target_close_failed win32=' + IntToStr(WinError));
    Result := InteractiveUpdateFailure('prepare', 'target_close_failed');
  end;
end;

function PrepareInteractiveUpdate(): String;
begin
  Result := CheckInteractiveUpdateTargetStopped();
  if Result <> '' then exit;
  WriteInteractiveUpdateStatus('prepared');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  LockPath, ReadyPath: String;
  Handle, ParentHandle: LongWord;
  ParentPid: Integer;
  ExitCode: Integer;
begin
  Result := '';
  ParentPid := StrToIntDef(ExpandConstant('{param:UPDATEPARENT|0}'), 0);
  if ParentPid > 0 then begin
    { The complete v0.5.13 in-app UPDATEPARENT handshake stays in its original order.
      It never launches the manual helper or a new update lease. }
    ReadyPath := ExpandConstant('{param:UPDATEREADY|}');
    if (Pos(Lowercase(AddBackslash(ExpandConstant('{localappdata}\DanmuApi\app-updates'))), Lowercase(ReadyPath)) <> 1) or
       (Pos('..', ReadyPath) > 0) or (ExtractFileName(ReadyPath) <> 'installer.ready') then begin
      Result := '更新握手路径无效'; exit;
    end;
    ParentHandle := OpenProcess($00100000, False, ParentPid);
    if ParentHandle = 0 then begin Result := '无法验证待退出进程'; exit; end;
    try
      if not SaveStringToFile(ReadyPath, 'ready', False) then begin Result := '无法写入更新握手'; exit; end;
      if WaitForSingleObject(ParentHandle, 120000) <> 0 then begin Result := '旧程序未退出，已取消更新'; exit; end;
      if FileExists(ExtractFilePath(ReadyPath) + 'cancel') then begin Result := '主程序取消了更新'; exit; end;
    finally CloseHandle(ParentHandle); end;
    LockPath := ExpandConstant('{userappdata}\DanmuApi\instance.lock');
    if FileExists(LockPath) then begin
      Handle := CreateFile(LockPath, $C0000000, 0, 0, 3, $80, 0);
      if Handle = $FFFFFFFF then begin
        Result := '弹幕 API 仍在运行，请从托盘完全退出后重新安装。';
        exit;
      end;
      CloseHandle(Handle);
    end;
    LockPath := ExpandConstant('{userappdata}\DanmuApi\app.lock');
    if FileExists(LockPath) then begin
      Handle := CreateFile(LockPath, $C0000000, 0, 0, 3, $80, 0);
      if Handle = $FFFFFFFF then begin
        Result := '旧 Kotlin 程序仍在运行，请退出旧程序并停止服务。';
        exit;
      end;
      CloseHandle(Handle);
    end;
  end else if InteractiveUpdateMode then begin
    Result := PrepareInteractiveUpdate();
    if Result <> '' then exit;
  end else begin
    { 手工安装：没有运行实例就直接安装；有实例时问一次，同意后强制停止再继续。
      旧的 BeginManualExit 控制器不再进入这条路径（代码与测试保留，未再调用）。 }
    Result := StopRunningTarget();
    if Result <> '' then exit;
  end;
  { Autostart repair belongs to the application's startup token, never Setup's
    potentially different administrator profile. }
  if LegacyPresent then begin
    if not Exec(ExpandConstant('{sys}\msiexec.exe'), '/x ' + LegacyCode + ' /qn /norestart /L*v "' + ExpandConstant('{tmp}\danmu-legacy-uninstall.log') + '"', '', SW_HIDE, ewWaitUntilTerminated, ExitCode) then begin
      Result := '无法启动旧版卸载器，未继续安装。';
      exit;
    end;
    if ExitCode = 3010 then begin
      NeedsRestart := True;
      Result := '旧版卸载要求重启。请重启 Windows 后重新运行安装器；用户数据已保留。';
      exit;
    end;
    if ExitCode <> 0 then begin
      Result := '旧版卸载失败，退出码 ' + IntToStr(ExitCode) + '。日志位于 ' + ExpandConstant('{tmp}\danmu-legacy-uninstall.log');
      exit;
    end;
    LegacyPresent := False;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Failure: String;
begin
  if (CurStep = ssInstall) and InteractiveUpdateMode then begin
    Failure := CheckInteractiveUpdateTargetStopped();
    if Failure <> '' then RaiseException(Failure);
    { ssInstall runs before the first installed file is written. Failure to publish
      installing aborts explicitly, so ready/prepared never survives a started copy. }
    WriteInteractiveUpdateStatus('installing');
  end;
  if CurStep = ssInstall then EnsureManualExit();
  if CurStep = ssPostInstall then begin
    if ManualExitStarted then begin
      EnsureManualExit();
      Failure := FinishManualExit(0);
      if Failure <> '' then RaiseException(Failure);
    end;
    if InteractiveUpdateMode then WriteInteractiveUpdateStatus('installed');
  end;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
begin
  EnsureManualExit();
end;

procedure DeinitializeSetup();
var
  WaitResult, WinError, Code: LongWord;
  Released: Boolean;
begin
  if ManualExitStarted and not ManualExitReleased then begin
    { Finish first, then wait on the exact CreateProcess process handle. Never
      terminate the lock-holding helper, including installer failure/cancellation. }
    if not SignalManualExit('finish') then
      Log('ERROR: installer-manual-exit phase=cleanup reason=finish_signal_failed');
    WaitResult := WaitForSingleObject(ManualExitHandle, 130000);
    if WaitResult = $FFFFFFFF then begin
      WinError := NativeGetLastError();
      LogManualNativeFailure('cleanup', 'WAIT_FAILED', WinError);
    end;
    if WaitResult = 0 then begin
      if LogManualExitCode('cleanup', Code) then begin
        if not ReadManualMarker('released', Released) or not Released then
          Log('ERROR: installer-manual-exit phase=cleanup reason=release_not_confirmed');
        if (Code <> 0) and not (ManualExitCancelExpected and (Code = 2)) then
          Log('ERROR: installer-manual-exit phase=cleanup reason=helper_failed');
      end;
    end else begin
      Log('ERROR: installer-manual-exit phase=cleanup reason=exit_not_confirmed waitResult=' + IntToStr(Int64(WaitResult)));
      LogManualExitCode('cleanup_status_only', Code);
    end;
    LogManualDiagnostics();
  end;
  if ManualExitHandle <> 0 then begin
    if not CloseHandle(ManualExitHandle) then begin
      WinError := NativeGetLastError();
      LogManualNativeFailure('cleanup', 'process_close_failed', WinError);
    end;
    ManualExitHandle := 0;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Command: String;
begin
  if CurUninstallStep = usPostUninstall then begin
    if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'DanmuApi', Command) and
       (Pos(Lowercase(ExpandConstant('{app}\DanmuApi.App.exe')), Lowercase(Command)) > 0) then
      RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'DanmuApi');
    if RegQueryStringValue(HKCU, 'Software\Classes\danmuapi\shell\open\command', '', Command) and
       (Pos(Lowercase(ExpandConstant('{app}\DanmuApi.App.exe')), Lowercase(Command)) > 0) then begin
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\danmuapi');
      RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\AppUserModelId\DanmuApi.Windows');
      DeleteFile(ExpandConstant('{userprograms}\弹幕API.lnk'));
    end;
  end;
end;
