{ The two fixed Microsoft redistributables are checked before any application files change. }
const
  NetUrl = 'https://builds.dotnet.microsoft.com/dotnet/Runtime/10.0.16/dotnet-runtime-10.0.16-win-x64.exe';
  NetHash = '259DA996C3C0A53E785602978964F4DED48EDA3E108CEF27B3B0C0D8D74BEFA1';
  WinUrl = 'https://download.microsoft.com/download/5ac018bb-e41f-46bc-a070-1d2b1672caf6/WindowsAppRuntimeInstall-x64.exe';
  WinHash = '868F590FB7C3D714F00DE4131B2C2B7108147FE3F52E4C6CB00A343918305F4F';
  DotNetKey = 'SOFTWARE\dotnet\Setup\InstalledVersions\x64';
var
  DownloadPage: TDownloadWizardPage;

function HasDotNet(): Boolean;
var
  Versions: TArrayOfString;
  Root, Ver: String;
  I: Integer;
begin
  Result := False;
  if not RegQueryStringValue(HKLM32, DotNetKey, 'InstallLocation', Root) then
    Root := ExpandConstant('{commonpf64}\dotnet');
  if not RegGetValueNames(HKLM32, DotNetKey + '\sharedfx\Microsoft.NETCore.App', Versions) then exit;
  for I := 0 to GetArrayLength(Versions) - 1 do
  begin
    Ver := Versions[I];
    if (Copy(Ver, 1, 5) = '10.0.') and (StrToIntDef(Copy(Ver, 6, 10), -1) >= 0) and
      FileExists(AddBackslash(Root) + 'shared\Microsoft.NETCore.App\' + Ver + '\coreclr.dll') then
    begin
      Result := True;
      exit;
    end;
  end;
end;

function HasWinAppRuntime(): Boolean;
var
  Code: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoLogo -NoProfile -NonInteractive -Command "if (Get-AppxPackage -Name Microsoft.WindowsAppRuntime.2 | ' +
    'Where-Object { $_.Architecture -eq ''X64'' -and $_.PublisherId -eq ''8wekyb3d8bbwe'' -and ' +
    '[version]$_.Version -ge [version]''2.7.0.0'' -and $_.Status -eq ''Ok'' }) {exit 0} else {exit 1}"',
    '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

procedure InitializeWizard();
begin
  DownloadPage := CreateDownloadPage('安装所需组件', '从 Microsoft 下载并校验运行库，请稍候。', nil);
end;

procedure InstallRuntime(IsNet: Boolean);
var
  Path, Hash, Name: String;
  Started: Boolean;
  Code: Integer;
begin
  if IsNet then
  begin
    Name := '.NET 10 (x64)';
    Path := ExpandConstant('{tmp}\dotnet-runtime-x64.exe');
    Hash := NetHash;
  end else begin
    Name := 'Windows App Runtime 2.7 (x64)';
    Path := ExpandConstant('{tmp}\WindowsAppRuntimeInstall-x64.exe');
    Hash := WinHash;
  end;
  DownloadPage.SetText('正在安装 ' + Name, '');
  if CompareText(GetSHA256OfFile(Path), Hash) <> 0 then RaiseException(Name + ' 校验失败。');
  if IsNet then
    Started := ShellExec('runas', Path, '/install /passive /norestart', '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code)
  else
    Started := Exec(Path, '--quiet', '', SW_HIDE, ewWaitUntilTerminated, Code);
  if not Started or ((Code <> 0) and (Code <> 3010)) then
    RaiseException(Name + ' 安装失败，返回码 ' + IntToStr(Code) + '。');
  if (IsNet and not HasDotNet()) or ((not IsNet) and not HasWinAppRuntime()) then
    RaiseException('尚未检测到 ' + Name + '，请检查安装状态，必要时重启后重试。');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  NeedNet, NeedWin: Boolean;
  Memo: String;
begin
  Result := '';
  NeedNet := not HasDotNet();
  NeedWin := not HasWinAppRuntime();
  if not NeedNet and not NeedWin then exit;
  Memo := '需要从 Microsoft 下载并安装以下组件。'#13#10;
  DownloadPage.Clear();
  if NeedNet then
  begin
    Memo := Memo + #13#10'.NET 10 x64（约 31 MB，需要管理员授权）';
    DownloadPage.Add(NetUrl, 'dotnet-runtime-x64.exe', NetHash);
  end;
  if NeedWin then
  begin
    Memo := Memo + #13#10'Windows App Runtime 2.7 x64（约 125 MB）';
    DownloadPage.Add(WinUrl, 'WindowsAppRuntimeInstall-x64.exe', WinHash);
  end;
  if SuppressibleMsgBox(Memo + #13#10#13#10'是否继续？离线使用可改下载便携 ZIP。', mbConfirmation,
      MB_YESNO, IDYES) <> IDYES then
  begin
    Result := '已取消下载，应用文件未更改。';
    exit;
  end;
  DownloadPage.Show();
  try
    try
      DownloadPage.Download();
      if NeedNet then InstallRuntime(True);
      if NeedWin then InstallRuntime(False);
    except
      Result := GetExceptionMessage() + #13#10'应用文件未更改。请检查联网和安装权限后重试，或使用离线便携 ZIP。';
    end;
  finally
    DownloadPage.Hide();
  end;
end;
