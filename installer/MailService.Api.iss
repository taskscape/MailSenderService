; InnoSetup installer for MailService.Api
; -------------------------------------------------------------------------
; Deploys the published ASP.NET Core app to an IIS physical directory and,
; unless "files only" is chosen, configures the IIS site, application pool,
; HTTPS binding and a protected data directory for configuration and logs.
;
; Compiled by build-installer.ps1, which passes:
;   /DPublishDir=<path to dotnet publish output>
;   /DOutputDir=<folder for the produced installer>
;   /DAppVersion=<version>
;
; Requires Inno Setup 6.4 or later (ExecAndCaptureOutput).
; -------------------------------------------------------------------------

#ifndef PublishDir
	#define PublishDir "publish"
#endif

#ifndef OutputDir
	#define OutputDir "Output"
#endif

#ifndef AppVersion
	#define AppVersion "0.0.0-local"
#endif

#define AppName "MailService.Api"
#define AppPublisher "Taskscape"
#define AppExeName "MailService.Api.dll"
#define AppGuid "7B2E4C9A-3F1D-4E6B-9C0A-2D5F8A1B6E77"

[Setup]
AppId={{{#AppGuid}}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
; The selected application directory is the IIS physical path as well.
DefaultDirName={code:GetDefaultDeploymentDirectory}
; Previous installers used {app} only for installer metadata, not deployment.
; Restore the explicitly persisted deployment directory instead.
UsePreviousAppDir=no
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir={#OutputDir}
OutputBaseFilename=MailService.Api-Setup
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
WizardStyle=modern
SetupLogging=yes
; app_offline.htm stops the application; IIS itself must keep running.
CloseApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "\appsettings.json,\web.config"; \
	Flags: recursesubdirs createallsubdirs ignoreversion
; Files that administrators edit are only installed once, so upgrades keep local changes.
Source: "{#PublishDir}\appsettings.json"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#PublishDir}\web.config"; DestDir: "{app}"; Flags: onlyifdoesntexist
Source: "{#PublishDir}\.env.example"; DestDir: "{code:GetDataDirectory}"; Flags: ignoreversion; Check: IsFullInstallation

[Code]
const
	ShutdownWaitSeconds = 90;
	ApiKeyVariable = 'MAIL_SENDER_API_KEY';
	OfflinePage = '<!DOCTYPE html><title>Maintenance</title><p>MailService is being updated.</p>';

var
	InstallationModePage: TInputOptionWizardPage;
	IisPage: TInputQueryWizardPage;
	DataPage: TInputDirWizardPage;
	EnvPage: TInputFileWizardPage;
	Problems: TStringList;
	OfflineFileCreated: Boolean;
	AllowHttp: Boolean;

function GetDefaultDeploymentDirectory(Param: string): string;
begin
	Result := GetPreviousData('DeploymentDirectory', ExpandConstant('{sd}\inetpub\{#AppName}'));
end;

function IsFilesOnlyUpgrade: Boolean;
begin
	Result := InstallationModePage.SelectedValueIndex = 1;
end;

function IsFullInstallation: Boolean;
begin
	Result := not IsFilesOnlyUpgrade;
end;

function GetDataDirectory(Param: string): string;
begin
	Result := RemoveBackslashUnlessRoot(DataPage.Values[0]);
end;

function IsExistingDeployment(const Directory: string): Boolean;
begin
	Result := FileExists(AddBackslash(Directory) + '{#AppExeName}');
end;

// ---- Reporting --------------------------------------------------------------
procedure AddProblem(const Text: string);
begin
	Log('PROBLEM: ' + Text);
	Problems.Add('- ' + Text);
end;

// Lets unattended installations detect an incomplete configuration.
function GetCustomSetupExitCode: Integer;
begin
	Result := 0;
	if (Problems <> nil) and (Problems.Count > 0) then
		Result := 10;
end;

// ---- Wizard pages -----------------------------------------------------------
function InitializeSetup: Boolean;
begin
	Problems := TStringList.Create;
	AllowHttp := ExpandConstant('{param:ALLOWHTTP|0}') = '1';
	Result := True;
end;

procedure InitializeWizard;
begin
	InstallationModePage := CreateInputOptionPage(
		wpSelectDir,
		'Installation mode',
		'Choose how to update the selected deployment folder.',
		'The selected application directory is also the IIS physical path. Choose ' +
		'a files-only upgrade to preserve the IIS site, application pool, and bindings.',
		True,
		False);
	InstallationModePage.Add('Install or update files and configure IIS.');
	InstallationModePage.Add('Upgrade existing deployment files only (do not change IIS).');
	// {app} is not initialized while custom pages are being created. The
	// existing-deployment check runs after the destination page has a value.
	InstallationModePage.SelectedValueIndex := 0;

	IisPage := CreateInputQueryPage(
		InstallationModePage.ID,
		'IIS configuration',
		'Configure the target IIS site.',
		'The application directory selected earlier is used as this IIS site''s physical path.');
	IisPage.Add('IIS site name (existing or new):', False);
	IisPage.Add('Application pool name (created if missing):', False);
	IisPage.Add('Site binding (protocol/ip:port:host), for example https/*:443:mail.example.com:', False);
	IisPage.Add('Certificate thumbprint for HTTPS (leave empty to assign it in IIS Manager):', False);
	IisPage.Values[0] := GetPreviousData('IisSiteName', '{#AppName}');
	IisPage.Values[1] := GetPreviousData('IisApplicationPoolName', '{#AppName}');
	IisPage.Values[2] := GetPreviousData('IisBinding', 'https/*:443:');
	IisPage.Values[3] := '';

	DataPage := CreateInputDirPage(
		IisPage.ID,
		'Data directory',
		'Choose where configuration, queued mail and logs are kept.',
		'This directory contains secrets. Only administrators and the application pool will have access. ' +
		'Choose a directory that is used for nothing else.',
		False,
		'');
	DataPage.Add('');
	DataPage.Values[0] := GetPreviousData('DataDirectory', ExpandConstant('{commonappdata}\Taskscape\MailService'));

	EnvPage := CreateInputFilePage(
		DataPage.ID,
		'Sender configuration',
		'Select the .env file with your e-mail provider settings.',
		'The file is copied to the data directory. Leave this empty to create the file later; ' +
		'the site is then configured but not started. An .env file that is already there is never replaced.');
	EnvPage.Add('Configuration file:', 'Configuration files|*.env;.env*|All files|*.*', '.env');
end;

procedure SetInstallationModeDefault;
begin
	// Existing deployments default to the non-invasive mode.
	if IsExistingDeployment(WizardDirValue) then
		InstallationModePage.SelectedValueIndex := 1
	else
		InstallationModePage.SelectedValueIndex := 0;
end;

procedure SplitBinding(const Binding: string; var Protocol, Information, IpAddress, Port, Host: string);
var
	Rest: string;
begin
	Protocol := Lowercase(Copy(Binding, 1, Pos('/', Binding) - 1));
	Information := Copy(Binding, Pos('/', Binding) + 1, Length(Binding));
	Rest := Information;
	IpAddress := Copy(Rest, 1, Pos(':', Rest) - 1);
	Rest := Copy(Rest, Pos(':', Rest) + 1, Length(Rest));
	Port := Copy(Rest, 1, Pos(':', Rest) - 1);
	Host := Copy(Rest, Pos(':', Rest) + 1, Length(Rest));
end;

function IsValidBinding(const Binding: string): Boolean;
var
	Protocol, Information, IpAddress, Port, Host: string;
begin
	SplitBinding(Binding, Protocol, Information, IpAddress, Port, Host);
	Result := ((Protocol = 'http') or (Protocol = 'https')) and (IpAddress <> '') and
		(StrToIntDef(Port, 0) >= 1) and (StrToIntDef(Port, 0) <= 65535) and (Pos(':', Host) = 0);
end;

function GetThumbprint: string;
var
	I: Integer;
	Value: string;
begin
	// Copying from the certificate dialog adds spaces and an invisible first character.
	Value := Lowercase(IisPage.Values[3]);
	Result := '';
	for I := 1 to Length(Value) do
		if Pos(Value[I], '0123456789abcdef') > 0 then
			Result := Result + Value[I];
end;

function ContainsUnsafeCharacter(const Value: string): Boolean;
begin
	Result := (Pos('"', Value) > 0) or (Pos('''', Value) > 0) or (Pos('%', Value) > 0);
end;

function ValidateIisPage: string;
begin
	Result := '';
	if Trim(IisPage.Values[0]) = '' then
		Result := 'Please enter an IIS site name.'
	else if Trim(IisPage.Values[1]) = '' then
		Result := 'Please enter an application pool name.'
	else if ContainsUnsafeCharacter(IisPage.Values[0] + IisPage.Values[1] + IisPage.Values[2]) then
		Result := 'Names and bindings must not contain quotes or percent signs.'
	else if not IsValidBinding(Trim(IisPage.Values[2])) then
		Result := 'Please enter a binding such as https/*:443: or https/*:443:mail.example.com.'
	else if (Trim(IisPage.Values[3]) <> '') and (Length(GetThumbprint) <> 40) then
		Result := 'A certificate thumbprint has 40 hexadecimal characters.';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
	Error: string;
begin
	Result := True;
	if CurPageID = wpSelectDir then
		SetInstallationModeDefault;

	if CurPageID = IisPage.ID then
	begin
		Error := ValidateIisPage;
		if Error <> '' then
		begin
			SuppressibleMsgBox(Error, mbError, MB_OK, IDOK);
			Result := False;
			Exit;
		end;

		if (Pos('http/', Lowercase(Trim(IisPage.Values[2]))) = 1) and not WizardSilent then
			case MsgBox('With an HTTP binding, API keys and messages travel unencrypted. ' +
				'The service rejects such requests unless you allow them.' + #13#10#13#10 +
				'Allow unencrypted requests on this server?', mbConfirmation, MB_YESNOCANCEL or MB_DEFBUTTON2) of
				IDYES: AllowHttp := True;
				IDNO: AllowHttp := False;
			else
				Result := False;
			end;
	end;

	if (CurPageID = EnvPage.ID) and (EnvPage.Values[0] <> '') and not FileExists(EnvPage.Values[0]) then
	begin
		SuppressibleMsgBox('The selected configuration file does not exist.', mbError, MB_OK, IDOK);
		Result := False;
	end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
	if CurPageID = InstallationModePage.ID then
		SetInstallationModeDefault;
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
	Result := IsFilesOnlyUpgrade and
		((PageID = IisPage.ID) or (PageID = DataPage.ID) or (PageID = EnvPage.ID));
end;

procedure RegisterPreviousData(PreviousDataKey: Integer);
begin
	SetPreviousData(PreviousDataKey, 'DeploymentDirectory', WizardDirValue);
	SetPreviousData(PreviousDataKey, 'IisSiteName', IisPage.Values[0]);
	SetPreviousData(PreviousDataKey, 'IisApplicationPoolName', IisPage.Values[1]);
	SetPreviousData(PreviousDataKey, 'IisBinding', IisPage.Values[2]);
	SetPreviousData(PreviousDataKey, 'DataDirectory', GetDataDirectory(''));
end;

// ---- Stopping the running application ---------------------------------------
function OfflineFilePath: string;
begin
	Result := AddBackslash(WizardDirValue) + 'app_offline.htm';
end;

procedure RemoveOfflineFile;
begin
	if OfflineFileCreated and DeleteFile(OfflineFilePath) then
		OfflineFileCreated := False;
end;

// The application keeps its files locked while it runs. IIS shuts it down when app_offline.htm
// appears, which works in both modes without changing the IIS configuration.
function PrepareToInstall(var NeedsRestart: Boolean): string;
var
	Waited: Integer;
	MainFile: string;
begin
	Result := '';
	MainFile := AddBackslash(WizardDirValue) + '{#AppExeName}';
	if not FileExists(MainFile) then
		Exit;

	if not FileExists(OfflineFilePath) then
		OfflineFileCreated := SaveStringToFile(OfflineFilePath, OfflinePage, False);

	// Appending nothing succeeds only when no other process holds the file.
	Waited := 0;
	while (Waited < ShutdownWaitSeconds) and not SaveStringToFile(MainFile, '', True) do
	begin
		Sleep(1000);
		Waited := Waited + 1;
	end;

	if Waited >= ShutdownWaitSeconds then
	begin
		RemoveOfflineFile;
		Result := 'The running application did not stop. Stop its application pool in IIS Manager and try again.';
	end;
end;

procedure DeinitializeSetup;
begin
	// Also covers a cancelled or failed installation.
	RemoveOfflineFile;
end;

// ---- Running commands -------------------------------------------------------
function JoinLines(const Lines: TArrayOfString): string;
var
	I: Integer;
begin
	Result := '';
	for I := 0 to GetArrayLength(Lines) - 1 do
		if Trim(Lines[I]) <> '' then
			Result := Trim(Result + ' ' + Trim(Lines[I]));
end;

function Run(const FileName, Args: string; var OutputText: string): Boolean;
var
	ResultCode: Integer;
	Output: TExecOutput;
begin
	OutputText := '';
	try
		Result := ExecAndCaptureOutput(FileName, Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode, Output) and (ResultCode = 0);
		OutputText := Trim(JoinLines(Output.StdOut) + ' ' + JoinLines(Output.StdErr));
	except
		Result := False;
		OutputText := GetExceptionMessage;
	end;
end;

function RunStep(const Description, FileName, Args: string): Boolean;
var
	OutputText: string;
begin
	Result := Run(FileName, Args, OutputText);
	if not Result then
		AddProblem(Description + ' failed: ' + OutputText);
end;

function AppCmdPath: string;
begin
	Result := ExpandConstant('{sys}\inetsrv\appcmd.exe');
end;

function AppCmd(const Description, Args: string): Boolean;
begin
	Result := RunStep(Description, AppCmdPath, Args);
end;

function AppCmdQuery(const Args: string): string;
begin
	// "list" returns an error code when nothing matches, which is a normal answer here.
	if not Run(AppCmdPath, Args, Result) then
		Result := '';
end;

// ---- Data directory ---------------------------------------------------------
procedure CopyIntoDataDirectory(const Source, Name: string);
var
	Target: string;
begin
	Target := AddBackslash(GetDataDirectory('')) + Name;
	if FileExists(Source) and not FileExists(Target) then
		if not CopyFile(Source, Target, True) then
			AddProblem('Copying ' + Source + ' to ' + Target + ' failed.');
end;

// Runs before files are installed, so the server's own files are taken over and not files from the package.
procedure PrepareDataDirectory;
begin
	if not ForceDirectories(GetDataDirectory('')) then
	begin
		AddProblem('The data directory ' + GetDataDirectory('') + ' could not be created.');
		Exit;
	end;

	CopyIntoDataDirectory(EnvPage.Values[0], '.env');
	CopyIntoDataDirectory(AddBackslash(WizardDirValue) + '.env', '.env');
end;

function GetPoolAccount(const PoolName: string): string;
var
	IdentityType: string;
begin
	IdentityType := AppCmdQuery('list apppool "' + PoolName + '" /text:processModel.identityType');
	if IdentityType = 'SpecificUser' then
		Result := AppCmdQuery('list apppool "' + PoolName + '" /text:processModel.userName')
	else if IdentityType = 'NetworkService' then
		Result := '*S-1-5-20'
	else if IdentityType = 'LocalService' then
		Result := '*S-1-5-19'
	else if IdentityType = 'LocalSystem' then
		Result := '*S-1-5-18'
	else
		Result := 'IIS AppPool\' + PoolName;
end;

procedure ProtectDataDirectory(const PoolName: string);
begin
	// Removes inherited access for ordinary users; *S-1-5-32-544 is Administrators and *S-1-5-18 is SYSTEM.
	RunStep('Protecting the data directory', ExpandConstant('{sys}\icacls.exe'),
		'"' + GetDataDirectory('') + '" /inheritance:r /grant:r "*S-1-5-32-544:(OI)(CI)F" "*S-1-5-18:(OI)(CI)F" "' +
		GetPoolAccount(PoolName) + ':(OI)(CI)M"');
end;

procedure WriteProductionSettings;
var
	SettingsFile, DataDirectory, RequireHttps: string;
	Lines: TArrayOfString;
	Existing: AnsiString;
begin
	SettingsFile := ExpandConstant('{app}\appsettings.Production.json');
	DataDirectory := GetDataDirectory('');
	StringChangeEx(DataDirectory, '\', '\\', True);

	if FileExists(SettingsFile) then
	begin
		if not LoadStringFromFile(SettingsFile, Existing) or (Pos(DataDirectory, UTF8Decode(Existing)) = 0) then
			AddProblem(SettingsFile + ' already exists and was not changed. Set MailService:DataDirectory in it to ' + GetDataDirectory('') + '.');
		Exit;
	end;

	RequireHttps := 'true';
	if AllowHttp then
		RequireHttps := 'false';

	SetArrayLength(Lines, 6);
	Lines[0] := '{';
	Lines[1] := '  "MailService": {';
	Lines[2] := '    "DataDirectory": "' + DataDirectory + '",';
	Lines[3] := '    "RequireHttps": ' + RequireHttps;
	Lines[4] := '  }';
	Lines[5] := '}';
	if not SaveStringsToUTF8FileWithoutBOM(SettingsFile, Lines, False) then
		AddProblem('Writing ' + SettingsFile + ' failed.');
end;

// Secrets must not stay behind in the web folder, which ordinary users can read.
procedure RemoveMigratedFile(const Name: string);
var
	OldFile: string;
begin
	OldFile := ExpandConstant('{app}\') + Name;
	if FileExists(OldFile) and FileExists(AddBackslash(GetDataDirectory('')) + Name) and
		(CompareText(ExpandConstant('{app}'), GetDataDirectory('')) <> 0) then
		if not DeleteFile(OldFile) then
			AddProblem('Delete ' + OldFile + ' yourself; it was moved to the data directory.');
end;

// ---- IIS --------------------------------------------------------------------
procedure ConfigureBinding(const SiteName, Binding: string);
var
	Protocol, Information, IpAddress, Port, Host, Selector, Target, Ignored: string;
begin
	SplitBinding(Binding, Protocol, Information, IpAddress, Port, Host);
	Selector := '[protocol=''' + Protocol + ''',bindingInformation=''' + Information + ''']';

	if Pos(Protocol + '/' + Information, AppCmdQuery('list site "' + SiteName + '" /text:bindings')) = 0 then
		AppCmd('Adding the binding ' + Binding, 'set site /site.name:"' + SiteName + '" /+bindings.' + Selector);

	if Protocol <> 'https' then
		Exit;

	if Host <> '' then
	begin
		// Several HTTPS sites can share an address when the client names the host (SNI).
		AppCmd('Enabling SNI', 'set site /site.name:"' + SiteName + '" /bindings.' + Selector + '.sslFlags:1');
		Target := 'hostnameport=' + Host + ':' + Port;
	end
	else if IpAddress = '*' then
		Target := 'ipport=0.0.0.0:' + Port
	else
		Target := 'ipport=' + IpAddress + ':' + Port;

	if GetThumbprint <> '' then
	begin
		if Run(ExpandConstant('{sys}\netsh.exe'), 'http show sslcert ' + Target, Ignored) then
		begin
			if Pos(GetThumbprint, Lowercase(Ignored)) = 0 then
				AddProblem('Another certificate is already assigned to ' + Target + ' and was not replaced. Change it in IIS Manager.');
		end
		else
			RunStep('Assigning the certificate', ExpandConstant('{sys}\netsh.exe'),
				'http add sslcert ' + Target + ' certhash=' + GetThumbprint + ' appid={{#AppGuid}} certstorename=MY');
	end
	else if not Run(ExpandConstant('{sys}\netsh.exe'), 'http show sslcert ' + Target, Ignored) then
		AddProblem('No certificate is assigned to ' + Target + '. Assign one in IIS Manager before clients connect.');
end;

procedure ConfigureIis;
var
	SiteName, PoolName, PhysicalPath, Binding: string;
	HasConfiguration, HasApiKey: Boolean;
begin
	SiteName := Trim(IisPage.Values[0]);
	PoolName := Trim(IisPage.Values[1]);
	PhysicalPath := ExpandConstant('{app}');
	Binding := Trim(IisPage.Values[2]);

	if not FileExists(AppCmdPath) then
	begin
		AddProblem('IIS with its management tools is not installed, so IIS was not configured. Files were copied to ' + PhysicalPath + '.');
		Exit;
	end;

	if AppCmdQuery('list apppool "' + PoolName + '"') = '' then
		if not AppCmd('Creating the application pool', 'add apppool /name:"' + PoolName + '"') then
			Exit;

	// ASP.NET Core does not use the CLR that IIS can load; "No Managed Code" is an empty version.
	// Without an idle timeout IIS would stop the application, and with it the retries of queued mail.
	AppCmd('Configuring the application pool',
		'set apppool /apppool.name:"' + PoolName + '" /managedRuntimeVersion:"" /startMode:AlwaysRunning /autoStart:true ' +
		'/processModel.idleTimeout:00:00:00');

	if AppCmdQuery('list site "' + SiteName + '"') = '' then
	begin
		if not AppCmd('Creating the site',
			'add site /name:"' + SiteName + '" /bindings:"' + Binding + '" /physicalPath:"' + PhysicalPath + '"') then
			Exit;
	end
	else
		AppCmd('Setting the site''s physical path',
			'set vdir "/vdir.name:' + SiteName + '/" /physicalPath:"' + PhysicalPath + '"');

	AppCmd('Assigning the application pool', 'set app "' + SiteName + '/" /applicationPool:"' + PoolName + '"');
	// Starts the application with the pool, so queued mail is sent even before the first request arrives.
	AppCmd('Enabling preload', 'set app "' + SiteName + '/" /preloadEnabled:true');
	ConfigureBinding(SiteName, Binding);
	ProtectDataDirectory(PoolName);
	WriteProductionSettings;

	HasConfiguration := FileExists(AddBackslash(GetDataDirectory('')) + '.env');
	HasApiKey := (GetEnv(ApiKeyVariable) <> '') or
		(Pos('name="' + ApiKeyVariable + '"', AppCmdQuery('list apppool "' + PoolName + '" /config:*')) > 0);
	if HasConfiguration and HasApiKey then
	begin
		if AppCmdQuery('list apppool "' + PoolName + '" /text:state') <> 'Started' then
			AppCmd('Starting the application pool', 'start apppool /apppool.name:"' + PoolName + '"');
		if AppCmdQuery('list site "' + SiteName + '" /text:state') <> 'Started' then
			AppCmd('Starting the site', 'start site /site.name:"' + SiteName + '"');
	end
	else
	begin
		// Without configuration the application can only fail, so it is not started.
		if AppCmdQuery('list site "' + SiteName + '" /text:state') = 'Started' then
			AppCmd('Stopping the site', 'stop site /site.name:"' + SiteName + '"');
		if not HasConfiguration then
			AddProblem('There is no configuration yet. Copy .env.example to .env in ' + GetDataDirectory('') + ' and enter your settings.');
		if not HasApiKey then
			AddProblem('There is no API key yet. In IIS Manager, open Configuration Editor, section ' +
				'system.applicationHost/applicationPools, and add ' + ApiKeyVariable + ' to the environmentVariables of the pool ' + PoolName + '.');
		AddProblem('The site is stopped until this is done. Start it in IIS Manager afterwards.');
	end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
	if IsFullInstallation then
	begin
		if CurStep = ssInstall then
			PrepareDataDirectory;

		if CurStep = ssPostInstall then
		begin
			ConfigureIis;
			if Problems.Count = 0 then
				RemoveMigratedFile('.env');
		end;
	end;

	if CurStep = ssPostInstall then
	begin
		RemoveOfflineFile;
		if Problems.Count > 0 then
			SuppressibleMsgBox('The files were installed, but these points need your attention:' + #13#10#13#10 +
				Trim(Problems.Text), mbError, MB_OK, IDOK);
	end;
end;

function ShouldOpenIisManager: Boolean;
begin
	Result := IsFullInstallation;
end;

[Run]
; Optional: open IIS Manager after installation.
Filename: "{sys}\inetsrv\InetMgr.exe"; Description: "Open IIS Manager"; \
	Flags: postinstall skipifsilent nowait skipifdoesntexist; Check: ShouldOpenIisManager
