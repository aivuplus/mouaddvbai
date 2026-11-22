; MouadDVB installer (based on NOVA DVB Studio). Built by the GitHub workflow with Inno Setup.
#define AppVersion GetEnv("MOUADDVB_VERSION")
#if AppVersion == ""
  #define AppVersion "1.3.0"
#endif

[Setup]
AppId={{3D9A4E61-7C2B-4F85-A1D3-6E0B9C27F514}
AppName=MouadDVB
AppVersion={#AppVersion}
AppPublisher=Mouad
AppPublisherURL=https://t.me/Kingsharing1
AppSupportURL=https://t.me/Kingsharing1
AppUpdatesURL=https://t.me/Kingsharing1
AppCopyright=© Mouad — All Rights Reserved
VersionInfoVersion={#AppVersion}
VersionInfoCompany=Mouad
VersionInfoCopyright=© Mouad — All Rights Reserved
VersionInfoProductName=MouadDVB
VersionInfoDescription=MouadDVB Setup
DefaultDirName={autopf}\MouadDVB
DefaultGroupName=MouadDVB
UninstallDisplayIcon={app}\MouadDVB.exe
SetupIconFile=..\src\NOVA.UI\Assets\mouaddvb.ico
OutputDir=..\artifacts
OutputBaseFilename=MouadDVB-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
WizardStyle=modern
; The in-app updater runs this setup silently while MouadDVB is open: close the running app so its files can be
; replaced, but do not let the Restart Manager relaunch it (the [Run] entry below relaunches it after a silent update).
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\MouadDVB"; Filename: "{app}\MouadDVB.exe"
Name: "{group}\Uninstall MouadDVB"; Filename: "{uninstallexe}"
Name: "{autodesktop}\MouadDVB"; Filename: "{app}\MouadDVB.exe"; Tasks: desktopicon

[Run]
; .NET Desktop Runtime (x64) for the WPF app, installed once if missing (the engine is self-contained and needs none).
; Downloaded on the Ready page (see [Code]).
Filename: "{tmp}\dotnet-desktop-x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing .NET 10 Desktop Runtime (x64)..."; Check: NeedsNetX64; Flags: waituntilterminated
; JavaScript add-ons that stream to the network or serve the phone remote need incoming connections on the local network.
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""MouadDVB"""; Flags: runhidden
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall add rule name=""MouadDVB"" dir=in action=allow program=""{app}\MouadDVB.exe"" profile=private enable=yes"; Flags: runhidden
Filename: "{app}\MouadDVB.exe"; Description: "Start MouadDVB"; Flags: nowait postinstall skipifsilent
; Silent (in-app) update: relaunch MouadDVB automatically once the new files are in place.
Filename: "{app}\MouadDVB.exe"; Flags: nowait skipifnotsilent

[UninstallRun]
Filename: "{sys}\netsh.exe"; Parameters: "advfirewall firewall delete rule name=""MouadDVB"""; Flags: runhidden; RunOnceId: "MouadDvbFirewall"

; User data lives in %LOCALAPPDATA%\MouadDVB (channels, settings, Plugins = MD-API DLLs, addons = JavaScript add-ons, Csa), so updates and uninstalling keep them.
; The 32-bit engine (MD-API plugins) is in {app}\engine.

[Code]
// The build is framework-dependent: it needs .NET 10 installed. If a runtime is missing, the installer downloads
// the official Microsoft package on the Ready page and installs it silently (see [Run]). Already-present runtimes
// are detected by their shared-framework folder and skipped, so no download happens when .NET is already there.
const
  DotNetMajor = '10';
  UrlDesktopX64 = 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe';

var
  DownloadPage: TDownloadWizardPage;

// True when a shared framework of the wanted major version exists under <dotnetDir>\shared\<framework>.
function SharedFrameworkPresent(DotNetDir, Framework: string): Boolean;
var
  FindRec: TFindRec;
  Base: string;
begin
  Result := False;
  Base := AddBackslash(DotNetDir) + 'shared\' + Framework;
  if FindFirst(AddBackslash(Base) + DotNetMajor + '.*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

// WPF app (x64): needs the Windows Desktop Runtime under 64-bit Program Files.
function NeedsNetX64: Boolean;
begin
  Result := not SharedFrameworkPresent(ExpandConstant('{commonpf64}\dotnet'), 'Microsoft.WindowsDesktop.App');
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), SetupMessage(msgPreparingDesc), nil);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpReady then
  begin
    DownloadPage.Clear;
    if NeedsNetX64 then DownloadPage.Add(UrlDesktopX64, 'dotnet-desktop-x64.exe', '');
    if NeedsNetX64 then
    begin
      DownloadPage.Show;
      try
        try
          DownloadPage.Download;
        except
          if DownloadPage.AbortedByUser then
            Log('.NET download cancelled by the user')
          else
            SuppressibleMsgBox('Could not download the .NET runtime automatically.' + #13#10 +
              'Install .NET 10 Desktop Runtime (x64) from dotnet.microsoft.com, then run MouadDVB.',
              mbError, MB_OK, IDOK);
          // Let setup continue: the app files still install; .NET can be added by hand if the download failed.
        end;
      finally
        DownloadPage.Hide;
      end;
    end;
  end;
end;
