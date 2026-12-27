<#
.SYNOPSIS
	Publishes MailService.Api and builds an InnoSetup installer.

.DESCRIPTION
	1. Runs `dotnet publish` on MailService.Api (Release) into a staging folder.
	2. Invokes the InnoSetup compiler (ISCC.exe) against MailService.Api.iss to
	   produce a self-contained installer that deploys the published files to a
	   user-selected IIS physical directory and configures a user-selected IIS
	   site/app pool to the required target state.

.PARAMETER Configuration
	Build configuration (default: Release).

.PARAMETER Runtime
	Optional RID for a self-contained/ framework-dependent publish (e.g. win-x64).
	Leave empty for a framework-dependent, portable publish.

.PARAMETER Version
	Version for the application and the installer, for example 1.2.0. The release
	workflow derives it from the Git tag.

.PARAMETER IsccPath
	Full path to ISCC.exe. If omitted, common install locations are probed.

.EXAMPLE
	.\build-installer.ps1
	.\build-installer.ps1 -Runtime win-x64
#>
[CmdletBinding()]
param(
	[string]$Configuration = "Release",
	[string]$Runtime = "",
	[ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')]
	[string]$Version = "0.0.0-local",
	[string]$IsccPath = ""
)

$ErrorActionPreference = "Stop"

# Resolve important paths relative to this script.
$scriptDir   = Split-Path -Parent $MyInvocation.MyCommand.Definition
$repoRoot    = Split-Path -Parent $scriptDir
$projectPath = Join-Path $repoRoot "MailService.Api\MailService.Api.csproj"
$publishDir  = Join-Path $scriptDir "publish"
$issFile     = Join-Path $scriptDir "MailService.Api.iss"
$outputDir   = Join-Path $scriptDir "Output"

Write-Host "Repository root : $repoRoot"
Write-Host "Project         : $projectPath"
Write-Host "Publish folder  : $publishDir"
Write-Host "Version         : $Version"

if (-not (Test-Path $projectPath)) {
	throw "Cannot find project at '$projectPath'."
}

# --- 1. Clean previous publish output -------------------------------------------------
if (Test-Path $publishDir) {
	Write-Host "Cleaning previous publish output..."
	Remove-Item -Path $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

# --- 2. Publish the application -------------------------------------------------------
Write-Host "Publishing application ($Configuration)..."
$publishArgs = @(
	"publish", $projectPath,
	"-c", $Configuration,
	"-o", $publishDir,
	"-p:Version=$Version"
)
if ($Runtime -ne "") {
	$publishArgs += @("-r", $Runtime, "--self-contained", "false")
}

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
	throw "dotnet publish failed with exit code $LASTEXITCODE."
}

# --- 3. Locate the InnoSetup compiler -------------------------------------------------
function Resolve-Iscc {
	param([string]$Explicit)

	if ($Explicit -ne "" -and (Test-Path $Explicit)) { return $Explicit }

	$candidates = @(
		"C:\Program Files\Inno Setup\ISCC.exe",
		"C:\Program Files\Inno Setup 6\ISCC.exe",
		"C:\Program Files\Inno Setup 7\ISCC.exe",
		"C:\Program Files (x86)\Inno Setup\ISCC.exe",
		"C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
		"C:\Program Files (x86)\Inno Setup 7\ISCC.exe"
	)
	foreach ($c in $candidates) {
		if ($c -and (Test-Path $c)) { return $c }
	}

	$cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
	if ($cmd) { return $cmd.Source }

	return $null
}

$iscc = Resolve-Iscc -Explicit $IsccPath
if (-not $iscc) {
	throw "ISCC.exe (InnoSetup compiler) was not found in the standard Program Files or Program Files (x86) Inno Setup locations. Install InnoSetup from https://jrsoftware.org/isdl.php or pass -IsccPath."
}
Write-Host "Using InnoSetup compiler: $iscc"

# --- 4. Compile the installer ---------------------------------------------------------
New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
Write-Host "Compiling installer..."
& $iscc "/DPublishDir=$publishDir" "/DOutputDir=$outputDir" "/DAppVersion=$Version" $issFile
if ($LASTEXITCODE -ne 0) {
	throw "InnoSetup compilation failed with exit code $LASTEXITCODE."
}

Write-Host ""
Write-Host "Done. Installer created in: $outputDir" -ForegroundColor Green
