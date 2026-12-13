; Inno Setup 6 script for DiD. Build with installer\build.ps1, which publishes DiD into bin\publish
; and passes AppVersion and WinFspMsi to the compiler.
;
; Setup requires iTunes (offers to install it with winget, or gives the links), installs WinFsp if it is
; missing (bundled MSI), installs DiD into Program Files, adds a Start menu shortcut and optionally starts
; DiD at sign-in. It registers DiD for uninstall (Apps > Installed apps, Control Panel), publisher
; "Dragyn Development (dragyn.org)".

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef WinFspMsi
  #error Pass /DWinFspMsi=<file name of the WinFsp MSI in installer\deps>
#endif
#ifndef CertThumbprint
  #error Pass /DCertThumbprint=<thumbprint of installer\Dragyn-Development.cer>
#endif

[Setup]
AppId={{6F3B2A91-4C7D-4E58-9A1B-D2C3E4F50617}
; Earlier versions were called DiD. The exe, folder, Run value and registry key keep that name so an upgrade replaces them.
AppName=iDryve
AppVersion={#AppVersion}
AppVerName=iDryve {#AppVersion}
; The Publisher column of Apps > Installed apps and Control Panel. It matches the name in the signing certificate (installer\make-cert.ps1), which is what the admin prompt shows.
AppPublisher=Dragyn Development (dragyn.org)
AppPublisherURL=https://dragyn.org
DefaultDirName={autopf}\DiD
DisableProgramGroupPage=yes
; WinFsp installs a kernel driver, so Setup needs admin rights anyway.
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir=..\dist
OutputBaseFilename=iDryve-Setup-{#AppVersion}
SetupIconFile=..\Assets\DiD.ico
UninstallDisplayIcon={app}\DiD.exe
UninstallDisplayName=iDryve
; build.ps1 defines "did" as installer\sign.ps1, so Setup and its uninstaller are signed.
SignTool=did
SignedUninstaller=yes
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
; PrepareToInstall stops a running DiD itself.
CloseApplications=no
UsedUserAreasWarning=no

[Tasks]
Name: autostart; Description: "Start iDryve when I sign in to Windows"

[Files]
Source: "..\bin\publish\*"; Excludes: "*.pdb"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "deps\{#WinFspMsi}"; Flags: dontcopy
; The public half of the certificate Setup is signed with, offered for trust when this PC lacks it.
Source: "Dragyn-Development.cer"; Flags: dontcopy

[Icons]
Name: "{autoprograms}\iDryve"; Filename: "{app}\DiD.exe"

[InstallDelete]
; Earlier versions named the Start menu shortcut DiD.
Type: files; Name: "{autoprograms}\DiD.lnk"

[Registry]
; The same value the Settings box "Start iDryve when I sign in to Windows" reads and writes (TrayApp.StartupCommand).
; No --drive: the letter comes from Settings.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "DiD"; ValueData: """{app}\DiD.exe"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
; Must run as the signed-in user, not elevated: a drive mounted by an elevated process is invisible to Explorer.
Filename: "{app}\DiD.exe"; Description: "Start iDryve now"; Flags: nowait postinstall skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM DiD.exe"; Flags: runhidden; RunOnceId: "StopDiD"

[Messages]
FinishedLabel=iDryve is installed.%n%nPlug the iPhone or iPad in and unlock it. The first time on this PC, open iTunes and tap Trust on the device. The camera roll then appears as drive P:, and the files apps share on the next free letter. Both letters can be changed in iDryve's Settings (right-click its tray icon).

[Code]
const
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  { iTunes in the Microsoft Store, and Apple's page for its Windows apps (which points to the Store for iTunes). }
  ITunesStorePage = 'https://apps.microsoft.com/detail/9pb2mz1zmb1s';
  ITunesApplePage = 'https://support.apple.com/en-us/118290';
  { Shown wherever Setup says that DiD requires iTunes. }
  SlowWarning = 'Without iTunes, iDryve''s performance will be really slow.';

  { Where Windows keeps the certificates the whole PC trusts as roots (certlm.msc > Trusted Root). }
  CertKey = 'SOFTWARE\Microsoft\SystemCertificates\ROOT\Certificates\{#CertThumbprint}';
  { Set only when Setup added the trust, so the uninstaller removes only what Setup added. }
  CertFlagKey = 'SOFTWARE\DragynX Development\DiD';

var
  WinFspRestart: Boolean;
  TrustCert: Boolean;

function WinFspInstalled: Boolean;
var
  Dir: String;
begin
  { WinFsp is a 32-bit-registered MSI: HKLM\SOFTWARE\WOW6432Node\WinFsp\InstallDir. }
  Result := RegQueryStringValue(HKLM32, 'SOFTWARE\WinFsp', 'InstallDir', Dir) and
    FileExists(AddBackslash(Dir) + 'bin\winfsp-x64.dll');
end;

{ DiD reads the iPhone or iPad through this service, which iTunes installs. }
function AppleServiceInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM, 'SYSTEM\CurrentControlSet\Services\Apple Mobile Device Service');
end;

function CertTrusted: Boolean;
begin
  Result := RegKeyExists(HKLM64, CertKey);
end;

{ Adds the certificate to the PC's trusted roots (Setup runs as administrator). }
procedure AddCertTrust;
var
  Cer, Old: String;
  Code: Integer;
begin
  ExtractTemporaryFile('Dragyn-Development.cer');
  Cer := ExpandConstant('{tmp}\Dragyn-Development.cer');
  if Exec(ExpandConstant('{sys}\certutil.exe'), '-f -addstore Root "' + Cer + '"', '', SW_HIDE,
       ewWaitUntilTerminated, Code) and (Code = 0) and CertTrusted then
  begin
    { A certificate an earlier Setup trusted (earlier versions used one named "DragynX Development") is removed now, because the
      record below can hold only one, and uninstalling removes only the one it names. }
    if RegQueryStringValue(HKLM64, CertFlagKey, 'CertTrustedBySetup', Old) and
       (CompareText(Old, '{#CertThumbprint}') <> 0) then
    begin
      Exec(ExpandConstant('{sys}\certutil.exe'), '-delstore Root ' + Old, '', SW_HIDE, ewWaitUntilTerminated, Code);
      Log('Removed the trust in the earlier certificate ' + Old + ' (certutil exit code ' + IntToStr(Code) + ')');
    end;
    RegWriteStringValue(HKLM64, CertFlagKey, 'CertTrustedBySetup', '{#CertThumbprint}');
    Log('Trusted the Dragyn Development certificate {#CertThumbprint}');
  end
  else
    SuppressibleMsgBox('Setup could not add the certificate (certutil exit code ' + IntToStr(Code) + '). ' +
      'iDryve is installed anyway; Windows keeps showing "Unknown publisher" for its Setup.', mbError, MB_OK, IDOK);
end;

{ The apple.com installer (also what winget's Apple.iTunes runs) registers here. }
function DesktopITunesInstalled: Boolean;
var
  Dir: String;
begin
  Result := RegQueryStringValue(HKLM64, 'SOFTWARE\Apple Computer, Inc.\iTunes', 'InstallDir', Dir) and
    FileExists(AddBackslash(Dir) + 'iTunes.exe');
end;

{ The Microsoft Store iTunes is a per-user app package, so ask as the user who started Setup. }
function StoreITunesInstalled: Boolean;
var
  Code: Integer;
begin
  Result := ExecAsOriginalUser(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -Command "if (Get-AppxPackage -Name AppleInc.iTunes) { exit 0 } else { exit 3 }"',
    '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function ITunesInstalled: Boolean;
begin
  Result := DesktopITunesInstalled or StoreITunesInstalled;
  Log('iTunes installed: ' + IntToStr(Ord(Result)));
end;

{ Runs as the user who started Setup: winget is a per-user app alias, and iTunes' own installer asks Windows for
  admin rights itself. A window shows winget's progress. Apple's terms are not accepted on the user's behalf: winget
  shows any package agreement in that window and asks there. --source winget is the apple.com installer, and it
  avoids a second prompt for the Microsoft Store source's own terms. }
procedure InstallITunes;
var
  Code: Integer;
begin
  if ExecAsOriginalUser(ExpandConstant('{sys}\cmd.exe'),
      '/c winget install --exact --id Apple.iTunes --source winget',
      '', SW_SHOW, ewWaitUntilTerminated, Code) then
    Log('winget install Apple.iTunes exited with code ' + IntToStr(Code))
  else
    Log('Could not start winget: ' + SysErrorMessage(Code));
end;

{ iTunes is required. Setup offers to install it, and otherwise gives the links and stops. }
function InitializeSetup: Boolean;
var
  Problem: String;
  Code: Integer;
  Installed: Boolean;
begin
  Result := True;
  Installed := ITunesInstalled;
  if not Installed then
  begin
    Problem := 'iTunes is not installed on this PC.';
    if SuppressibleMsgBox('iDryve requires iTunes. ' + SlowWarning + #13#10#13#10 + Problem +
        ' Setup can install it now with winget (Windows Package Manager), which downloads iTunes from Apple. ' +
        'It takes a few minutes. The window that opens may ask you to accept Apple''s terms, and Windows may ask ' +
        'for permission.' + #13#10#13#10 + 'Install iTunes now?',
        mbConfirmation, MB_YESNO, IDNO) = IDYES then
    begin
      InstallITunes;
      Installed := ITunesInstalled;
      Problem := 'iTunes did not install.';
    end;
    if not Installed then
    begin
      if SuppressibleMsgBox(Problem + ' iDryve requires iTunes. ' + SlowWarning + #13#10#13#10 +
          'Install iTunes from the Microsoft Store or from Apple''s download page, then run iDryve Setup again:' + #13#10 +
          ITunesStorePage + #13#10 + ITunesApplePage + #13#10#13#10 + 'Open iTunes in the Microsoft Store now?',
          mbError, MB_YESNO, IDNO) = IDYES then
        ShellExecAsOriginalUser('open', ITunesStorePage, '', '', SW_SHOWNORMAL, ewNoWait, Code);
      Result := False;
      Exit;
    end;
  end;

  if not AppleServiceInstalled then
    Result := SuppressibleMsgBox(
      'iTunes is installed, but Apple Mobile Device Service is missing. It comes with iTunes, and iDryve reads the ' +
      'iPhone or iPad through it. Repair or reinstall iTunes, then start iDryve.' + #13#10#13#10 + 'Install iDryve anyway?',
      mbConfirmation, MB_YESNO, IDYES) = IDYES;

  { Setup offers its certificate. No is the default, also for silent installs:
    a trusted root is a security decision the person at the PC makes. }
  if Result and not CertTrusted then
    TrustCert := SuppressibleMsgBox(
      'iDryve''s Setup is signed by "Dragyn Development (dragyn.org)", but this PC does not trust that certificate, ' +
      'so Windows shows "Unknown publisher" for it.' + #13#10#13#10 +
      'Trust it on this PC? From the next time on, Windows then names Dragyn Development (dragyn.org) as the ' +
      'verified publisher of iDryve''s Setup and uninstaller.' + #13#10#13#10 +
      'Anything signed with this certificate will be trusted on this PC, so say Yes only on a PC you own. ' +
      'Uninstalling iDryve removes the trust again.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Msi, LogFile: String;
begin
  Result := '';

  { A running DiD holds DiD.exe open. Stopping it also unmounts its drive. }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM DiD.exe', '', SW_HIDE, ewWaitUntilTerminated, Code);

  if WinFspInstalled then
    Exit;

  ExtractTemporaryFile('{#WinFspMsi}');
  Msi := ExpandConstant('{tmp}\{#WinFspMsi}');
  LogFile := GetTempDir + 'iDryve-WinFsp-install.log';
  if not Exec(ExpandConstant('{sys}\msiexec.exe'),
      '/i "' + Msi + '" /passive /norestart /l*v "' + LogFile + '"',
      '', SW_SHOW, ewWaitUntilTerminated, Code) then
    Result := 'Could not start the WinFsp installer: ' + SysErrorMessage(Code)
  else if Code = 3010 then
    WinFspRestart := True
  else if Code <> 0 then
    Result := 'WinFsp did not install (msiexec exit code ' + IntToStr(Code) + '). Details: ' + LogFile;
end;

function NeedRestart: Boolean;
begin
  Result := WinFspRestart;
end;

{ Deletes everything a previous version put in the DiD folder, except the uninstaller and its log
  (unins000.exe, unins000.dat), so files the new version does not include do not linger.
  Only a folder named DiD that holds DiD.exe is touched, in case someone installed into a shared folder. }
procedure RemovePreviousVersion;
var
  Dir, Path: String;
  FindRec: TFindRec;
begin
  Dir := ExpandConstant('{app}');
  if (CompareText(ExtractFileName(RemoveBackslash(Dir)), 'DiD') <> 0) or not FileExists(Dir + '\DiD.exe') then
    Exit;
  Log('Removing the previous version from ' + Dir);
  if FindFirst(Dir + '\*', FindRec) then
  try
    repeat
      if (FindRec.Name <> '.') and (FindRec.Name <> '..') and
         (CompareText(Copy(FindRec.Name, 1, 5), 'unins') <> 0) then
      begin
        Path := Dir + '\' + FindRec.Name;
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          if not DelTree(Path, True, True, True) then
            Log('Could not remove folder ' + Path);
        end
        else if not DeleteFile(Path) then
          Log('Could not remove ' + Path);
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  { ssInstall comes after PrepareToInstall has stopped DiD and before the new files are copied. }
  if CurStep = ssInstall then
    RemovePreviousVersion;
  { The checkbox decides: unticked on an upgrade also removes autostart left by an earlier install or the tray menu. }
  if (CurStep = ssPostInstall) and not WizardIsTaskSelected('autostart') then
    RegDeleteValue(HKCU, RunKey, 'DiD');
  { After the files are in, so a cancelled Setup leaves no trust behind. }
  if (CurStep = ssPostInstall) and TrustCert then
    AddCertTrust;
end;

{ Turns "P:\;Q:\", as DiD's Settings records the drives it had Microsoft Defender exclude (DefenderExclusion.cs),
  into 'P:\','Q:\' for PowerShell. Anything that is not a drive root is left out. }
function ExclusionArgs(Paths: String): String;
var
  Item: String;
  P: Integer;
begin
  Result := '';
  Paths := Paths + ';';
  repeat
    P := Pos(';', Paths);
    Item := Copy(Paths, 1, P - 1);
    Delete(Paths, 1, P);
    if (Length(Item) = 3) and (Item[1] >= 'A') and (Item[1] <= 'Z') and (Item[2] = ':') and (Item[3] = '\') then
    begin
      if Result <> '' then
        Result := Result + ',';
      Result := Result + '''' + Item + '''';
    end;
  until Paths = '';
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Thumbprint, Paths, Args: String;
  Code: Integer;
begin
  if CurUninstallStep <> usPostUninstall then
    Exit;
  { Also removes "Start with Windows" when it was switched on from the tray menu rather than by Setup. }
  RegDeleteValue(HKCU, RunKey, 'DiD');
  { Removes the Microsoft Defender exclusions that DiD's Settings added: without DiD the letters belong to whatever
    drive takes them next. Exclusions added by hand in Windows Security are not in DiD's record and stay. }
  if RegQueryStringValue(HKLM64, CertFlagKey, 'DefenderExclusions', Paths) then
  begin
    Args := ExclusionArgs(Paths);
    if Args <> '' then
    begin
      Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
        '-NoProfile -NonInteractive -Command "Remove-MpPreference -ExclusionPath ' + Args + '"',
        '', SW_HIDE, ewWaitUntilTerminated, Code);
      Log('Removed the Microsoft Defender exclusions ' + Args + ' (exit code ' + IntToStr(Code) + ')');
    end;
    RegDeleteValue(HKLM64, CertFlagKey, 'DefenderExclusions');
    RegDeleteKeyIfEmpty(HKLM64, CertFlagKey);
    RegDeleteKeyIfEmpty(HKLM64, 'SOFTWARE\DragynX Development');
  end;
  { Removes the certificate trust only if Setup added it; trust added by hand (trust-cert.ps1) stays. }
  if RegQueryStringValue(HKLM64, CertFlagKey, 'CertTrustedBySetup', Thumbprint) then
  begin
    Exec(ExpandConstant('{sys}\certutil.exe'), '-delstore Root ' + Thumbprint, '', SW_HIDE, ewWaitUntilTerminated, Code);
    Log('Removed the trust in certificate ' + Thumbprint + ' (certutil exit code ' + IntToStr(Code) + ')');
    RegDeleteKeyIncludingSubkeys(HKLM64, CertFlagKey);
    RegDeleteKeyIfEmpty(HKLM64, 'SOFTWARE\DragynX Development');
  end;
end;
