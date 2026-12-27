<#
.SYNOPSIS
    Updates an existing MailService.Api site on IIS from this package.

.DESCRIPTION
    Run it from the unzipped package on the web server, in an elevated PowerShell window.

    1. Finds the site and checks its configuration with the new version. Nothing is changed if this fails.
    2. Asks for the API key if the application pool does not have one yet.
    3. Moves configuration and data to a protected folder outside the web site.
    4. Stops the application, backs up the program files and replaces them.
    5. Starts the application and tests it. If it does not work, the previous version is restored.

    IIS keeps its site, bindings and certificates. appsettings.json and web.config are not replaced.

.PARAMETER SiteName
    IIS site to update. Only needed when more than one site runs MailService.Api.

.PARAMETER DataDirectory
    Folder for .env, queued mail and logs.

.PARAMETER ChangeApiKey
    Asks for a new API key even if the application pool already has one.

.EXAMPLE
    .\Deploy-MailService.ps1

.EXAMPLE
    .\Deploy-MailService.ps1 -SiteName "mailservice.taskscape.com" -ChangeApiKey
#>
#Requires -Version 5.1
[CmdletBinding()]
param(
    [string]$SiteName = '',
    [string]$DataDirectory = (Join-Path $env:ProgramData 'Taskscape\MailService'),
    [switch]$ChangeApiKey
)

Set-StrictMode -Version 2.0
$ErrorActionPreference = 'Stop'

$KeyVariable = 'MAIL_SENDER_API_KEY'
$MainFile = 'MailService.Api.dll'
$SettingsFile = 'appsettings.Production.json'
$StopTimeoutSeconds = 90
$StartTimeoutSeconds = 60
# Installed only when missing, because administrators change them.
$LocalFiles = @('appsettings.json', 'web.config')

$packageDirectory = Join-Path $PSScriptRoot 'app'
$dotnet = Join-Path $env:ProgramFiles 'dotnet\dotnet.exe'

function Write-Step([string]$Text) {
    Write-Host ''
    Write-Host "== $Text" -ForegroundColor Cyan
}

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal $identity
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# ---- IIS --------------------------------------------------------------------
function New-IisManager {
    # Reads and writes the same configuration as IIS Manager. The key never appears on a command line this way.
    Add-Type -Path (Join-Path $env:windir 'System32\inetsrv\Microsoft.Web.Administration.dll')
    return New-Object Microsoft.Web.Administration.ServerManager
}

function Find-MailService($Manager, [string]$Name) {
    $found = @()
    foreach ($site in $Manager.Sites) {
        if ($Name -and $site.Name -ne $Name) { continue }
        foreach ($application in $site.Applications) {
            $root = $application.VirtualDirectories | Where-Object { $_.Path -eq '/' }
            if (-not $root) { continue }
            $path = [Environment]::ExpandEnvironmentVariables($root.PhysicalPath)
            if (Test-Path -LiteralPath (Join-Path $path $MainFile)) {
                $found += [pscustomobject]@{ Site = $site; Application = $application; Path = $path }
            }
        }
    }

    if ($found.Count -eq 0) {
        throw "No IIS site with $MainFile was found. For a first installation, use the installer."
    }
    if ($found.Count -gt 1) {
        $names = ($found | ForEach-Object { "$($_.Site.Name)$($_.Application.Path)" }) -join ', '
        throw "Several sites run MailService.Api: $names. Choose one with -SiteName."
    }
    return $found[0]
}

function Get-PoolVariable($Pool, [string]$Name) {
    foreach ($variable in $Pool.GetCollection('environmentVariables')) {
        if ($variable.GetAttributeValue('name') -eq $Name) { return $variable }
    }
    return $null
}

function Set-PoolVariable($Pool, [string]$Name, [string]$Value) {
    $variable = Get-PoolVariable $Pool $Name
    if ($variable) {
        $variable.SetAttributeValue('value', $Value)
        return
    }
    $variables = $Pool.GetCollection('environmentVariables')
    $variable = $variables.CreateElement('add')
    $variable.SetAttributeValue('name', $Name)
    $variable.SetAttributeValue('value', $Value)
    [void]$variables.Add($variable)
}

function Get-PoolAccount($Pool) {
    switch ([string]$Pool.ProcessModel.IdentityType) {
        'SpecificUser' { return $Pool.ProcessModel.UserName }
        'NetworkService' { return '*S-1-5-20' }
        'LocalService' { return '*S-1-5-19' }
        'LocalSystem' { return '*S-1-5-18' }
        default { return "IIS AppPool\$($Pool.Name)" }
    }
}

# ---- API key ----------------------------------------------------------------
function Read-ApiKey {
    while ($true) {
        $secure = Read-Host "API key for $KeyVariable (press Enter to create a new one)" -AsSecureString
        $key = (New-Object Net.NetworkCredential('', $secure)).Password.Trim()
        if ($key -eq '') {
            $bytes = New-Object byte[] 32
            $random = [Security.Cryptography.RandomNumberGenerator]::Create()
            try { $random.GetBytes($bytes) } finally { $random.Dispose() }
            $key = [BitConverter]::ToString($bytes).Replace('-', '').ToLowerInvariant()
            Write-Host "New key: $key" -ForegroundColor Yellow
            Write-Host 'Copy it now. Every application that sends mail needs this key.' -ForegroundColor Yellow
            return $key
        }
        if ($key.Length -ge 10 -and $key -cmatch '^[\x21-\x7E]+$') { return $key }
        Write-Host 'The key needs at least 10 characters, without spaces or accented letters.' -ForegroundColor Red
    }
}

# ---- Configuration and data -------------------------------------------------
function Get-ConfiguredDataDirectory([string]$SitePath) {
    $path = Join-Path $SitePath $SettingsFile
    if (-not (Test-Path -LiteralPath $path)) { return $null }
    $settings = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    if ($settings.PSObject.Properties['MailService'] -and $settings.MailService.PSObject.Properties['DataDirectory']) {
        return $settings.MailService.DataDirectory
    }
    throw "$path already exists but does not set MailService:DataDirectory. Add this setting and run the script again."
}

function Test-Configuration([string]$EnvDirectory) {
    $previous = $env:MailService__DataDirectory
    $env:MailService__DataDirectory = $EnvDirectory
    # A native program that writes to the error stream must not end the script; its exit code decides.
    $ErrorActionPreference = 'Continue'
    try {
        & $dotnet (Join-Path $packageDirectory $MainFile) check-configuration 2>&1 | ForEach-Object { Write-Host "   $_" }
        return $LASTEXITCODE -eq 0
    }
    finally {
        $env:MailService__DataDirectory = $previous
    }
}

function Protect-DataDirectory([string]$Path, [string]$Account) {
    # Administrators and SYSTEM get full access, the application may change files, everyone else gets nothing.
    $output = & (Join-Path $env:windir 'System32\icacls.exe') $Path /inheritance:r /grant:r `
        '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' "${Account}:(OI)(CI)M"
    if ($LASTEXITCODE -ne 0) { throw "Setting the permissions of $Path failed: $output" }
}

function Write-SettingsFile([string]$SitePath, [string]$Path) {
    $json = @{ MailService = @{ DataDirectory = $Path } } | ConvertTo-Json
    [IO.File]::WriteAllText((Join-Path $SitePath $SettingsFile), $json, (New-Object Text.UTF8Encoding $false))
}

# ---- Program files ----------------------------------------------------------
function Stop-Application([string]$SitePath) {
    [IO.File]::WriteAllText((Join-Path $SitePath 'app_offline.htm'), 'MailService is being updated.')
    $deadline = (Get-Date).AddSeconds($StopTimeoutSeconds)
    while ($true) {
        try {
            [IO.File]::Open((Join-Path $SitePath $MainFile), 'Open', 'ReadWrite', 'None').Dispose()
            return
        }
        catch {
            if ((Get-Date) -gt $deadline) {
                throw "The application did not stop within $StopTimeoutSeconds seconds. Stop its application pool in IIS Manager and run the script again."
            }
            Start-Sleep -Seconds 1
        }
    }
}

function Start-Application([string]$SitePath) {
    Remove-Item -LiteralPath (Join-Path $SitePath 'app_offline.htm') -Force -ErrorAction SilentlyContinue
}

# Returns what is needed to undo the copy. The backup holds program files only, no secrets.
function Copy-ProgramFile([string]$SitePath, [string]$BackupPath, $Undo) {
    $prefixLength = $packageDirectory.Length + 1
    foreach ($file in Get-ChildItem -LiteralPath $packageDirectory -Recurse -File -Force) {
        $relative = $file.FullName.Substring($prefixLength)
        $target = Join-Path $SitePath $relative
        $exists = Test-Path -LiteralPath $target
        if ($exists -and $LocalFiles -contains $relative) { continue }

        if ($exists) {
            $copy = Join-Path $BackupPath $relative
            [void](New-Item -ItemType Directory -Path (Split-Path $copy) -Force)
            Copy-Item -LiteralPath $target -Destination $copy -Force
            [void]$Undo.Replaced.Add($relative)
        }
        else {
            [void](New-Item -ItemType Directory -Path (Split-Path $target) -Force)
            [void]$Undo.Added.Add($relative)
        }
        Copy-Item -LiteralPath $file.FullName -Destination $target -Force
    }
}

function Restore-ProgramFile([string]$SitePath, [string]$BackupPath, $Undo) {
    foreach ($relative in $Undo.Added) {
        Remove-Item -LiteralPath (Join-Path $SitePath $relative) -Force -ErrorAction SilentlyContinue
    }
    foreach ($relative in $Undo.Replaced) {
        Copy-Item -LiteralPath (Join-Path $BackupPath $relative) -Destination (Join-Path $SitePath $relative) -Force
    }
}

# ---- Testing the running service --------------------------------------------
function Get-LocalEndpoint($Site, $Application) {
    # HTTPS is preferred, because the API itself refuses plain HTTP.
    $binding = $Site.Bindings | Where-Object { $_.Protocol -in 'https', 'http' } | Sort-Object Protocol -Descending | Select-Object -First 1
    if (-not $binding) { throw "The site $($Site.Name) has no HTTP or HTTPS binding." }

    $parts = $binding.BindingInformation -split ':(?=[^:]*:[^:]*$)|:(?=[^:]*$)'
    $address = $parts[0]
    if ($address -eq '*' -or $address -eq '' -or $address -eq '0.0.0.0') { $address = '127.0.0.1' }
    $hostName = $parts[2]
    if (-not $hostName -or $hostName.StartsWith('*')) { $hostName = 'localhost' }
    return [pscustomobject]@{
        IsHttps = $binding.Protocol -eq 'https'
        BaseUrl = "$($binding.Protocol)://${hostName}:$($parts[1])$($Application.Path.TrimEnd('/'))"
        Resolve = "${hostName}:$($parts[1]):$address"
    }
}

function Invoke-LocalRequest($Endpoint, [string]$Path, [string[]]$Options) {
    # The request goes straight to this server, whatever DNS says. The certificate is not checked, because
    # the connection never leaves the machine. Options are passed on standard input, not on the command line.
    $config = @(
        "url = ""$($Endpoint.BaseUrl)$Path"""
        "resolve = ""$($Endpoint.Resolve)"""
        'insecure'
        'silent'
        'max-time = 30'
        'noproxy = "*"'
        'write-out = "\n%{http_code}"'
    ) + $Options
    $ErrorActionPreference = 'Continue'
    $lines = @($config | & curl.exe --config - 2>$null)
    if ($LASTEXITCODE -ne 0 -or $lines.Count -eq 0) { return [pscustomobject]@{ Status = 0; Body = "curl error $LASTEXITCODE" } }
    $body = if ($lines.Count -gt 1) { $lines[0..($lines.Count - 2)] -join "`n" } else { '' }
    return [pscustomobject]@{ Status = [int]$lines[-1]; Body = $body.Trim() }
}

function Wait-Healthy($Endpoint) {
    $deadline = (Get-Date).AddSeconds($StartTimeoutSeconds)
    while ($true) {
        $answer = Invoke-LocalRequest $Endpoint '/health/ready' @()
        if ($answer.Status -eq 200 -and $answer.Body -in 'Healthy', 'Degraded') { return }
        if ((Get-Date) -gt $deadline) {
            throw "The service did not become ready within $StartTimeoutSeconds seconds. Last answer: $($answer.Status) $($answer.Body)"
        }
        Start-Sleep -Seconds 2
    }
}

function Test-ApiKey($Endpoint, [string]$Key) {
    # An empty message is refused with 400 after the key was accepted, so nothing is sent.
    $escaped = $Key.Replace('\', '\\').Replace('"', '\"')
    $answer = Invoke-LocalRequest $Endpoint '/api/mail/send' @(
        "header = ""X-Api-Key: $escaped""", 'header = "Content-Type: application/json"', 'data = "{}"')
    if ($answer.Status -ne 400) { throw "The API did not accept the key as expected. Answer: $($answer.Status) $($answer.Body)" }
}

function Show-StartupError([datetime]$Since) {
    try {
        $events = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 2; StartTime = $Since } -MaxEvents 20 -ErrorAction Stop |
            Where-Object { $_.ProviderName -match '\.NET Runtime|AspNetCore' } | Select-Object -First 2
        foreach ($entry in $events) {
            Write-Host "Event log, $($entry.ProviderName):" -ForegroundColor Yellow
            Write-Host $entry.Message.Substring(0, [Math]::Min(1500, $entry.Message.Length))
        }
    }
    catch {
        Write-Host 'The Windows Event Log has no matching entries.'
    }
}

# ---- Main -------------------------------------------------------------------
if (-not (Test-Administrator)) { throw 'Run this script in a PowerShell window that was started as administrator.' }
if (-not (Test-Path -LiteralPath (Join-Path $packageDirectory $MainFile))) { throw "The folder 'app' is missing next to this script. Unzip the whole package." }
if (-not (Get-Command curl.exe -ErrorAction SilentlyContinue)) { throw 'curl.exe was not found. It is part of Windows Server 2019 and later.' }
if (-not (Test-Path -LiteralPath $dotnet) -or -not ((& $dotnet --list-runtimes) -match '^Microsoft\.AspNetCore\.App 10\.')) {
    throw 'The ASP.NET Core 10 Hosting Bundle is not installed.'
}

$manager = New-IisManager
$target = Find-MailService $manager $SiteName
$sitePath = $target.Path.TrimEnd('\')
$pool = $manager.ApplicationPools[$target.Application.ApplicationPoolName]
$endpoint = Get-LocalEndpoint $target.Site $target.Application
$version = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $packageDirectory $MainFile)).ProductVersion -replace '\+.*$', ''

Write-Host "Site:             $($target.Site.Name)"
Write-Host "Program files:    $sitePath"
Write-Host "Application pool: $($pool.Name)"
Write-Host "New version:      $version"

Write-Step 'Checking the configuration with the new version'
$configured = Get-ConfiguredDataDirectory $sitePath
if ($configured) { $DataDirectory = $configured }
$DataDirectory = $DataDirectory.TrimEnd('\')
$envDirectory = if (Test-Path -LiteralPath (Join-Path $DataDirectory '.env')) { $DataDirectory } else { $sitePath }
if (-not (Test-Configuration $envDirectory)) {
    throw "Correct .env in $envDirectory and run the script again. Nothing has been changed."
}

Write-Step 'API key'
$existing = Get-PoolVariable $pool $KeyVariable
if ($existing -and $existing.GetAttributeValue('value') -and -not $ChangeApiKey) {
    $apiKey = [string]$existing.GetAttributeValue('value')
    Write-Host "The application pool already has $KeyVariable. It is kept."
}
else {
    $apiKey = Read-ApiKey
}

Write-Step 'Preparing the data directory'
[void](New-Item -ItemType Directory -Path $DataDirectory -Force)
if (-not (Test-Path -LiteralPath (Join-Path $DataDirectory '.env'))) {
    Copy-Item -LiteralPath (Join-Path $sitePath '.env') -Destination (Join-Path $DataDirectory '.env')
}
Protect-DataDirectory $DataDirectory (Get-PoolAccount $pool)
Write-Host "Configuration, queued mail and logs are in $DataDirectory."

$undo = @{ Added = New-Object Collections.ArrayList; Replaced = New-Object Collections.ArrayList }
$backupPath = "$sitePath-backup-$(Get-Date -Format 'yyyyMMdd-HHmmss')"
$startedAt = Get-Date
$settingsWritten = $false
try {
    Write-Step 'Stopping the application'
    Stop-Application $sitePath

    Write-Step 'Replacing the program files'
    [void](New-Item -ItemType Directory -Path $backupPath -Force)
    Copy-ProgramFile $sitePath $backupPath $undo
    if (-not $configured) {
        $settingsWritten = $true
        Write-SettingsFile $sitePath $DataDirectory
    }
    Write-Host "$($undo.Replaced.Count) files replaced, $($undo.Added.Count) added. Backup: $backupPath"

    Write-Step 'Configuring the application pool'
    Set-PoolVariable $pool $KeyVariable $apiKey
    # Without these settings IIS stops an idle application, and queued mail waits for the next request.
    $pool.SetAttributeValue('startMode', 'AlwaysRunning')
    $pool.ProcessModel.IdleTimeout = [TimeSpan]::Zero
    $target.Application.SetAttributeValue('preloadEnabled', $true)
    $manager.CommitChanges()

    Write-Step 'Starting and testing the new version'
    Start-Application $sitePath
    Wait-Healthy $endpoint
    Write-Host 'The service is ready.'
    if ($endpoint.IsHttps) {
        Test-ApiKey $endpoint $apiKey
        Write-Host 'The API accepts the key.'
    }
    else {
        Write-Host 'The site has no HTTPS binding. The API rejects plain HTTP, see MailService:RequireHttps in the README.' -ForegroundColor Yellow
    }
}
catch {
    $failure = $_
    Write-Host ''
    Write-Host "The update failed: $($failure.Exception.Message)" -ForegroundColor Red
    Show-StartupError $startedAt
    if ($undo.Replaced.Count + $undo.Added.Count -gt 0) {
        Write-Step 'Restoring the previous version'
        Stop-Application $sitePath
        Restore-ProgramFile $sitePath $backupPath $undo
        if ($settingsWritten) {
            Remove-Item -LiteralPath (Join-Path $sitePath $SettingsFile) -Force -ErrorAction SilentlyContinue
        }
    }
    Start-Application $sitePath
    Write-Host 'The previous program files are active again. It still needs its old key file, if you have not deleted that yet.'
    throw $failure
}

Write-Step 'Done'
Write-Host "Version $version is running."
Write-Host 'Next steps:'
Write-Host " 1. Set the same key in every application that sends mail, and send a test message."
if ($envDirectory -eq $sitePath -and $sitePath -ne $DataDirectory) {
    Write-Host " 2. Delete .env and the old API key file from $sitePath. The active .env is now in $DataDirectory."
}
else {
    Write-Host " 2. Delete the old API key file from $sitePath, if it is still there."
}
Write-Host " 3. Delete the backup when everything works: $backupPath"
