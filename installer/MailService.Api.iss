; InnoSetup installer for MailService.Api
; -------------------------------------------------------------------------
; Deploys the published ASP.NET Core app to a user-selected IIS physical
; directory and configures a user-selected IIS site + application pool to the
; required target state (No Managed Code pool, physical path bound to the site).
;
; This script is intended to be compiled by build-installer.ps1, which passes:
;   /DPublishDir=<path to dotnet publish output>
;   /DOutputDir=<folder for the produced installer>
;
; It can also be compiled standalone if those defines are provided manually.
; -------------------------------------------------------------------------

#ifndef PublishDir
  #define PublishDir "publish"
#endif

#ifndef OutputDir
  #define OutputDir "Output"
#endif

#define AppName "MailService.Api"
#define AppPublisher "Taskscape"
#define AppVersion "1.0.0"
#define AppExeName "MailService.Api.dll"

[Setup]
AppId={{7B2E4C9A-3F1D-4E6B-9C0A-2D5F8A1B6E77}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=MailService.Api-Setup
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
; Deploy the entire publish output to the user-selected IIS physical path.
Source: "{#PublishDir}\*"; DestDir: "{code:GetIisPhysicalPath}"; \
	Flags: recursesubdirs createallsubdirs ignoreversion

[Code]
var
  IisPage: TInputQueryWizardPage;

// ---- Custom wizard page: gather IIS target details --------------------------
procedure InitializeWizard;
begin
  IisPage := CreateInputQueryPage(wpSelectDir,
	'IIS Configuration',
	'Configure the target IIS site and deployment folder.',
	'Specify the IIS site to configure, the application pool to use, and the ' +
	'physical folder where the application files will be published on this server.');

  // 0: IIS site name
  IisPage.Add('IIS site name (existing or new):', False);
  // 1: Application pool name
  IisPage.Add('Application pool name (created if missing):', False);
  // 2: Physical path
  IisPage.Add('Physical path (deployment folder):', False);
  // 3: Binding, e.g. http/*:8080:
  IisPage.Add('Site binding (protocol/ip:port:host), e.g. http/*:8080::', False);

  // Sensible defaults.
  IisPage.Values[0] := 'MailService.Api';
  IisPage.Values[1] := 'MailService.Api';
  IisPage.Values[2] := ExpandConstant('{sd}\inetpub\MailService.Api');
  IisPage.Values[3] := 'http/*:8080:';
end;

function GetIisPhysicalPath(Param: string): string;
begin
  Result := IisPage.Values[2];
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = IisPage.ID then
  begin
	if Trim(IisPage.Values[0]) = '' then
	begin
	  MsgBox('Please enter an IIS site name.', mbError, MB_OK);
	  Result := False;
	  Exit;
	end;
	if Trim(IisPage.Values[1]) = '' then
	begin
	  MsgBox('Please enter an application pool name.', mbError, MB_OK);
	  Result := False;
	  Exit;
	end;
	if Trim(IisPage.Values[2]) = '' then
	begin
	  MsgBox('Please enter a physical path.', mbError, MB_OK);
	  Result := False;
	  Exit;
	end;
  end;
end;

// ---- IIS configuration helpers ---------------------------------------------
function AppCmdPath: string;
begin
  Result := ExpandConstant('{sys}\inetsrv\appcmd.exe');
end;

function RunAppCmd(const Args: string; IgnoreErrors: Boolean): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(AppCmdPath, Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // appcmd returns non-zero for "already exists" style situations, which we
  // tolerate when IgnoreErrors is set.
  if not IgnoreErrors then
	Result := Result and (ResultCode = 0);
end;

procedure ConfigureIis;
var
  SiteName, PoolName, PhysPath, Binding: string;
begin
  SiteName := Trim(IisPage.Values[0]);
  PoolName := Trim(IisPage.Values[1]);
  PhysPath := Trim(IisPage.Values[2]);
  Binding  := Trim(IisPage.Values[3]);

  if not FileExists(AppCmdPath) then
  begin
	MsgBox('appcmd.exe was not found. IIS (with management tools) does not appear ' +
		   'to be installed, so automatic IIS configuration was skipped.' + #13#10 +
		   'Files were copied to: ' + PhysPath, mbError, MB_OK);
	Exit;
  end;

  // 1. Ensure the application pool exists (ignore error if it already does).
  RunAppCmd('add apppool /name:"' + PoolName + '"', True);

  // 2. Force "No Managed Code" (ASP.NET Core runs out-of-process via ANCM).
  RunAppCmd('set apppool /apppool.name:"' + PoolName +
			'" /managedRuntimeVersion:""', True);
  RunAppCmd('set apppool /apppool.name:"' + PoolName +
			'" /startMode:"AlwaysRunning" /autoStart:"true"', True);

  // 3. Ensure the site exists; create it if missing, bound to the physical path.
  if not RunAppCmd('list site /site.name:"' + SiteName + '"', False) then
  begin
	RunAppCmd('add site /name:"' + SiteName + '" /bindings:"' + Binding +
			  '" /physicalPath:"' + PhysPath + '"', True);
  end
  else
  begin
	// Existing site: point its root application/vdir at the physical path.
	RunAppCmd('set vdir "/vdir.name:' + SiteName + '/" /physicalPath:"' +
			  PhysPath + '"', True);
  end;

  // 4. Bind the site's root application to the configured app pool.
  RunAppCmd('set app "' + SiteName + '/" /applicationPool:"' + PoolName + '"', True);

  // 5. Start the app pool and the site to reach the target running state.
  RunAppCmd('start apppool /apppool.name:"' + PoolName + '"', True);
  RunAppCmd('start site /site.name:"' + SiteName + '"', True);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
	ConfigureIis;
end;

[Run]
; Optional: open IIS Manager after installation.
Filename: "{sys}\inetsrv\InetMgr.exe"; Description: "Open IIS Manager"; \
	Flags: postinstall skipifsilent nowait skipifdoesntexist
