const
  ProcessQueryLimitedInformation = $1000;
  Synchronize = $100000;
  WaitObject0 = 0;
  EventModifyState = $0002;
  WmQueryEndSession = $0011;
  WmEndSession = $0016;
  EndSessionCloseApp = $0001;
  SmtoAbortIfHung = $0002;

var
  InstalledExe: String;
  RunningProcess: THandle;
  RunningProcessId: Cardinal;
  RunningWindows: array of HWND;

// Inno Setup 6 runs the installer in a 32-bit process, including in x64 install mode.
function EnumWindows(Callback, Param: LongWord): BOOL;
  external 'EnumWindows@user32.dll stdcall';
function GetWindowThreadProcessId(Wnd: HWND; var ProcessId: Cardinal): Cardinal;
  external 'GetWindowThreadProcessId@user32.dll stdcall';
function OpenProcess(Access: Cardinal; Inherit: BOOL; ProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageName(Process: THandle; Flags: Cardinal; Path: String; var Size: Cardinal): LongWord;
  external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Timeout: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';
function OpenEvent(Access: Cardinal; Inherit: BOOL; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Handle: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function SendMessageTimeout(Wnd: HWND; Msg, WParam, LParam, Flags, Timeout: Cardinal;
  var Reply: LongWord): LongWord;
  external 'SendMessageTimeoutW@user32.dll stdcall';

function CollectAppWindows(Wnd: HWND; Param: LongWord): BOOL;
var
  ProcessId, Size: Cardinal;
  Process: THandle;
  Path: String;
  Count: Integer;
begin
  Result := True;
  if GetWindowThreadProcessId(Wnd, ProcessId) = 0 then
    Exit;

  if RunningProcess = 0 then
  begin
    Process := OpenProcess(ProcessQueryLimitedInformation or Synchronize, False, ProcessId);
    if Process = 0 then
      Exit;

    Size := 32768;
    SetLength(Path, Size);
    if (QueryFullProcessImageName(Process, 0, Path, Size) <> 0) and
       (CompareText(Copy(Path, 1, Size), InstalledExe) = 0) then
    begin
      RunningProcess := Process;
      RunningProcessId := ProcessId;
    end
    else
      CloseHandle(Process);
  end;

  if (RunningProcess <> 0) and (RunningProcessId = ProcessId) then
  begin
    Count := GetArrayLength(RunningWindows);
    SetArrayLength(RunningWindows, Count + 1);
    RunningWindows[Count] := Wnd;
  end;
end;

function SendSessionMessage(Wnd: HWND; Msg, Ended: Cardinal; var Reply: LongWord): Boolean;
var
  ProcessId: Cardinal;
begin
  Result := (GetWindowThreadProcessId(Wnd, ProcessId) <> 0) and
    (ProcessId = RunningProcessId) and
    (SendMessageTimeout(Wnd, Msg, Ended, EndSessionCloseApp, SmtoAbortIfHung, 1000, Reply) <> 0);
end;

procedure RequestLegacyClose;
var
  Index, Accepted: Integer;
  Reply: LongWord;
begin
  // Older versions rely on Windows session messages, including when they are hidden in the tray.
  Accepted := 0;
  while Accepted < GetArrayLength(RunningWindows) do
  begin
    if not SendSessionMessage(RunningWindows[Accepted], WmQueryEndSession, 0, Reply) or (Reply = 0) then
      Break;
    Accepted := Accepted + 1;
  end;

  for Index := 0 to Accepted - 1 do
    SendSessionMessage(RunningWindows[Index], WmEndSession, Ord(Accepted = GetArrayLength(RunningWindows)), Reply);
end;

function CloseInstalledApp: Boolean;
var
  CloseEvent: THandle;
begin
  if WaitForSingleObject(RunningProcess, 0) = WaitObject0 then
  begin
    Result := True;
    Exit;
  end;

  CloseEvent := OpenEvent(EventModifyState, False, 'Local\ClipScribe.Windows.CloseForUpdate');
  if CloseEvent = 0 then
    RequestLegacyClose
  else
  begin
    SetEvent(CloseEvent);
    CloseHandle(CloseEvent);
  end;
  Result := WaitForSingleObject(RunningProcess, 10000) = WaitObject0;
end;

function ConfirmAppClose: Boolean;
var
  Index: Integer;
begin
  if not WizardSilent then
  begin
    Result := MsgBox(CustomMessage('CloseForUpdate'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES;
    Exit;
  end;

  Result := False;
  for Index := 1 to ParamCount do
    if CompareText(ParamStr(Index), '/CLOSEAPPLICATIONS') = 0 then
      Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  InstalledExe := ExpandConstant('{app}\{#AppExe}');
  if not FileExists(InstalledExe) then
    Exit;

  RunningProcess := 0;
  SetArrayLength(RunningWindows, 0);
  EnumWindows(CreateCallback(@CollectAppWindows), 0);
  if RunningProcess = 0 then
    Exit;

  try
    if not ConfirmAppClose then
      Result := CustomMessage('UpdateNeedsExit')
    else if not CloseInstalledApp then
      Result := CustomMessage('UpdateNeedsExit');
  finally
    CloseHandle(RunningProcess);
    RunningProcess := 0;
  end;
end;
