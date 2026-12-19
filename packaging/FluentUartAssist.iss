[Setup]
AppId={{AEB6AB69-8408-44FB-B16D-E5D1D00543C2}
AppName=FluentBench
AppVersion={#ReleaseVersion}
AppVerName=FluentBench {#ReleaseVersion}
VersionInfoVersion={#FileVersion}
AppPublisher=doublemarkpro
AppPublisherURL=https://github.com/doublemarkpro/FluentUartAssist
AppSupportURL=https://github.com/doublemarkpro/FluentUartAssist/issues
AppUpdatesURL=https://github.com/doublemarkpro/FluentUartAssist/releases
DefaultDirName={localappdata}\Programs\FluentUartAssist
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
AppMutex=Local\doublemarkpro.FluentUartAssist.Running
SetupMutex=Local\doublemarkpro.FluentUartAssist.Install
CloseApplications=no
RestartApplications=no
DisableProgramGroupPage=yes
DisableDirPage=auto
AllowNoIcons=yes
WizardStyle=modern
SetupIconFile={#SourceFolder}\Assets\Logo.ico
UninstallDisplayIcon={app}\FluentUartAssist.exe
OutputDir={#OutputFolder}
OutputBaseFilename=FluentUartAssist-{#ReleaseVersion}-win-x64-setup
Compression=lzma2/ultra64
SolidCompression=yes
#ifdef SignBuild
SignTool=release
SignedUninstaller=yes
#endif

[Tasks]
Name: desktopicon; Description: "创建桌面快捷方式"; Flags: unchecked

[Files]
; Keep shared projections in a stable stream so a changed app does not invalidate their compressed bytes.
Source: "{#SourceFolder}\Microsoft*.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceFolder}\*"; Excludes: "Microsoft*.dll"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs solidbreak

[Icons]
Name: "{userprograms}\FluentBench"; Filename: "{app}\FluentUartAssist.exe"; Check: not WizardNoIcons
Name: "{userdesktop}\FluentBench"; Filename: "{app}\FluentUartAssist.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\FluentUartAssist.exe"; Description: "启动 FluentBench"; Flags: postinstall nowait skipifsilent

[Messages]
SetupAppTitle=安装
SetupWindowTitle=安装 %1
UninstallAppTitle=卸载
UninstallAppFullTitle=卸载 %1
InformationTitle=提示
ConfirmTitle=确认
ErrorTitle=错误
SetupAlreadyRunning=安装程序已在运行。
SetupAppRunningError=%1 仍在运行。请退出其他实例后重试。
UninstallAppRunningError=请先退出 %1。
ExitSetupTitle=退出安装
ExitSetupMessage=安装尚未完成。确认现在退出吗？
ButtonBack=上一步(&B)
ButtonNext=下一步(&N)
ButtonInstall=安装(&I)
ButtonOK=确定
ButtonCancel=取消
ButtonYes=是(&Y)
ButtonNo=否(&N)
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&B)…
ButtonWizardBrowse=浏览(&R)…
ButtonNewFolder=新建文件夹
BrowseDialogTitle=选择文件夹
BrowseDialogLabel=选择目标文件夹，然后点“确定”。
NewFolderName=新建文件夹
WizardSelectDir=选择安装位置
SelectDirDesc=将 [name] 安装到哪里？
SelectDirLabel3=将为当前用户安装 [name]。
SelectDirBrowseLabel=点“下一步”继续，或点“浏览”更改安装目录。
DiskSpaceGBLabel=至少需要 [gb] GB 可用空间。
DiskSpaceMBLabel=至少需要 [mb] MB 可用空间。
DirExistsTitle=目录已存在
DirExists=文件夹 %1 已存在。是否继续安装到此目录？
WizardSelectTasks=快捷方式
SelectTasksDesc=选择要创建的快捷方式
SelectTasksLabel2=安装后可从开始菜单启动 [name]。
WizardReady=准备安装
ReadyLabel1=现在可以安装 [name]。
ReadyLabel2a=点“安装”继续，或点“上一步”修改设置。
ReadyLabel2b=点“安装”继续。
ReadyMemoDir=安装目录
ReadyMemoGroup=开始菜单
ReadyMemoTasks=附加任务
WizardPreparing=正在准备安装
WizardInstalling=正在安装
InstallingLabel=正在安装 [name]，请稍候。
FinishedHeadingLabel=[name] 安装完成
FinishedLabelNoIcons=已成功安装 [name]。
FinishedLabel=已安装 [name]，可从开始菜单启动。
ClickFinish=点“完成”退出安装程序。
StatusCreateDirs=正在创建目录…
StatusExtractFiles=正在解压应用文件…
StatusCreateIcons=正在创建快捷方式…
StatusCreateRegistryEntries=正在登记应用…
StatusSavingUninstall=正在保存卸载信息…
StatusRunProgram=即将完成…
StatusRollback=正在回退…
ConfirmUninstall=确认卸载 %1 吗？用户设置和指令库将保留。
WizardUninstalling=正在卸载
UninstallStatusLabel=正在移除 %1，请稍候。
StatusUninstalling=正在卸载 %1…
UninstalledAll=已卸载 %1。

[Code]
#include "Prerequisites.iss"

procedure RemoveOldRuntime(RelativePath, Digest: String);
var
  Path: String;
begin
  Path := ExpandConstant('{app}\') + RelativePath;
  try
    if FileExists(Path) and (CompareText(GetSHA256OfFile(Path), Digest) = 0) then
      if not DeleteFile(Path) then Log('Could not remove legacy runtime: ' + RelativePath);
  except
    Log(GetExceptionMessage());
  end;
end;

procedure RetireOldShortcut(Folder: String);
var
  Previous, Replacement, Target: String;
  Shell, Link: Variant;
begin
  Previous := ExpandConstant(Folder + '\FluentUartAssist.lnk');
  Replacement := ExpandConstant(Folder + '\FluentBench.lnk');
  Target := ExpandConstant('{app}\FluentUartAssist.exe');
  if not (FileExists(Previous) and FileExists(Replacement)) then exit;
  try
    Shell := CreateOleObject('WScript.Shell');
    Link := Shell.CreateShortcut(Previous);
    if (CompareText(Link.TargetPath, Target) <> 0) or (Link.Arguments <> '') then exit;
    Link := Shell.CreateShortcut(Replacement);
    if CompareText(Link.TargetPath, Target) = 0 then DeleteFile(Previous);
  except
    Log(GetExceptionMessage());
  end;
end;

procedure CurStepChanged(Step: TSetupStep);
var
  Cache, Source: String;
begin
  if Step <> ssPostInstall then exit;
  if not WizardNoIcons then RetireOldShortcut('{userprograms}');
  if WizardIsTaskSelected('desktopicon') then RetireOldShortcut('{userdesktop}');
  if FileExists(ExpandConstant('{app}\coreclr.dll')) then
  begin
#include AddBackslash(OutputFolder) + "Legacy.iss"
  end;
  { Keep a basis for the next signed update even when Setup was downloaded manually. }
  Cache := ExpandConstant('{localappdata}\FluentUartAssist\Updates\');
  Source := ExpandConstant('{srcexe}');
  if ForceDirectories(Cache) then
  begin
    Cache := Cache + 'FluentUartAssist-{#ReleaseVersion}-win-x64-setup.exe';
    if CompareText(Source, Cache) <> 0 then FileCopy(Source, Cache, True);
  end;
end;

function InitializeSetup(): Boolean;
var
  Attempts: Integer;
begin
  { An in-app upgrade starts Setup while the verified file is locked. Give all
    sessions time to flush their recordings and exit before the AppMutex check. }
  if ExpandConstant('{param:FUAUPDATE|0}') = '1' then
    Attempts := 300
  else
    Attempts := 15;
  while (Attempts > 0) and CheckForMutexes('Local\doublemarkpro.FluentUartAssist.Running') do
  begin
    Sleep(100);
    Attempts := Attempts - 1;
  end;
  Result := True;
end;
