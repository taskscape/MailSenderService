<#
.SYNOPSIS
    Publishes MailService.Api and creates the deployment package (zip).

.PARAMETER Version
    Version of the application, for example 1.1.0.

.EXAMPLE
    .\build-package.ps1 -Version 1.1.0
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    [ValidatePattern('^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$')]
    [string]$Version = '0.0.0-local'
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$project = Join-Path (Split-Path $PSScriptRoot) 'MailService.Api/MailService.Api.csproj'
$output = Join-Path $PSScriptRoot 'output'
$staging = Join-Path $output 'package'
$app = Join-Path $staging 'app'
$zip = Join-Path $output "MailService.Api-$Version.zip"

if (Test-Path $staging) { Remove-Item $staging -Recurse -Force }
[void](New-Item -ItemType Directory -Path $app -Force)

# Portable and without MailService.Api.exe, so the same package runs in 32-bit and 64-bit application pools.
dotnet publish $project -c Release -o $app "-p:Version=$Version" -p:UseAppHost=false
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }

# Not needed on a Windows server.
Remove-Item (Join-Path $app 'appsettings.Development.json') -Force
Get-ChildItem (Join-Path $app 'runtimes') -Directory | Where-Object { $_.Name -notlike 'win*' } | Remove-Item -Recurse -Force

# The package is copied between machines, so it must never contain secrets of the machine that built it.
$unexpected = @(Get-ChildItem $app -Recurse -File -Force | Where-Object { $_.Name -eq '.env' -or $_.Name -like 'outbox.db*' -or $_.Extension -eq '.log' })
if ($unexpected.Count -gt 0) { throw "The package would contain local files: $($unexpected.Name -join ', ')" }

Copy-Item (Join-Path $PSScriptRoot 'Deploy-MailService.ps1') $staging
Copy-Item (Join-Path $PSScriptRoot 'README.md') (Join-Path $staging 'README.md')
if (Test-Path $zip) { Remove-Item $zip -Force }
# Compress-Archive would leave out hidden files.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($staging, $zip)
Write-Host "Created $zip" -ForegroundColor Green
