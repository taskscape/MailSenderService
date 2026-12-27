# MailService.Api installer

For updating an existing server, the [deployment package](../deploy/README.md) is simpler: it asks for the API key and undoes the update if the new version does not start.

Builds a Windows installer with [Inno Setup](https://jrsoftware.org/isinfo.php) that deploys the service to IIS.

| File | Purpose |
|------|---------|
| `build-installer.ps1` | Publishes the project and compiles the installer. |
| `MailService.Api.iss` | Inno Setup script that copies the files and configures IIS. |
| `publish/`, `Output/` | Generated. |

## Build

You need the .NET 10 SDK and **Inno Setup 6.4 or later**. The script looks for `ISCC.exe` in `C:\Program Files` and `C:\Program Files (x86)`, in the folders `Inno Setup`, `Inno Setup 6` and `Inno Setup 7`.

```powershell
cd installer
.\build-installer.ps1 -Version 1.2.0
```

Optional parameters are `-Configuration`, `-Runtime win-x64` and `-IsccPath "C:\Tools\Inno Setup 6\ISCC.exe"`. The result is `installer\Output\MailService.Api-Setup.exe`. Release builds are created by pushing a tag such as `v1.2.0`.

The installer is not signed, so Windows shows a warning when it is downloaded.

## Install

The target server needs IIS with the management tools and the [ASP.NET Core Hosting Bundle](https://learn.microsoft.com/aspnet/core/host-and-deploy/iis/hosting-bundle) for .NET 10. The IIS feature **Application Initialization** is recommended, so that queued mail is sent right after a restart.

Run the installer as administrator and choose a mode:

1. **Install or update files and configure IIS** asks for:
   - the **site** and **application pool**, which are created if missing,
   - the **binding**, for example `https/*:443:mail.example.com`, and the thumbprint of a certificate in the computer's personal store. Without a thumbprint, assign the certificate in IIS Manager,
   - the **data directory** for configuration, queued mail and logs, by default `C:\ProgramData\Taskscape\MailService`,
   - the **`.env` file** with your provider settings. Without one, the site is configured but not started.

   The site also stays stopped until the application pool has the environment variable `MAIL_SENDER_API_KEY`. The installer tells you where to add it.
2. **Upgrade existing deployment files only** replaces the program files and changes nothing in IIS.

In both modes the installer stops the running application through `app_offline.htm`, waits until its files are released, and starts it again. `appsettings.json` and `web.config` are never replaced.

The first mode also:

- sets the pool to **No Managed Code**, `AlwaysRunning` and no idle time-out,
- gives access to the data directory only to administrators, `SYSTEM` and the pool identity,
- moves an existing `.env` from the application folder to the data directory,
- writes `appsettings.Production.json` with the data directory, unless that file exists.

Every failed step is listed at the end and written to the setup log.

## Unattended installation

```powershell
MailService.Api-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /LOG="C:\Temp\mailservice-setup.log"
```

An existing deployment is upgraded in files-only mode. A new one uses the values of the previous installation or the defaults. Add `/ALLOWHTTP=1` to accept unencrypted requests. Exit code `10` means that the files were installed, but the log contains problems to solve.
