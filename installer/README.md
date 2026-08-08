# MailService.Api Installer

This folder contains everything needed to publish **MailService.Api** and build a
Windows installer (via [Inno Setup](https://jrsoftware.org/isinfo.php)) that
deploys the app to IIS and configures the target site to a running state.

## Files

| File | Purpose |
|------|---------|
| `build-installer.ps1` | Publishes the project and compiles the Inno Setup installer. |
| `MailService.Api.iss` | Inno Setup script that copies published files and configures IIS. |
| `publish/` | (generated) `dotnet publish` output — staged installer payload. |
| `Output/` | (generated) contains the produced `MailService.Api-Setup.exe`. |

## Prerequisites

- **.NET 10 SDK** (to publish the project).
- **Inno Setup 6 or 7** (`ISCC.exe`) — download from <https://jrsoftware.org/isdl.php>.
  The build script probes these locations, in order:
  `C:\Program Files\Inno Setup`, `C:\Program Files\Inno Setup 6`,
  `C:\Program Files\Inno Setup 7`, plus their `C:\Program Files (x86)`
  equivalents (or pass `-IsccPath`).
- On the **target server**: IIS with the Web Management tools and the
  [ASP.NET Core Hosting Bundle](https://learn.microsoft.com/aspnet/core/host-and-deploy/iis/hosting-bundle)
  for .NET 10.

## Build the installer

From an elevated PowerShell prompt:

```powershell
cd installer
.\build-installer.ps1
```

Optional parameters:

```powershell
.\build-installer.ps1 -Configuration Release -Runtime win-x64 -IsccPath "C:\Tools\Inno Setup 6\ISCC.exe"
```

The finished installer is written to `installer\Output\MailService.Api-Setup.exe`.

## Run the installer (on the target server)

Run `MailService.Api-Setup.exe` **as administrator**. The destination folder is
both the installation directory and the IIS physical path. The wizard remembers
the directory plus the IIS site, application pool, and binding from the previous
successful installation.

Choose an installation mode after selecting the destination folder:

1. **Install or update files and configure IIS** — prompts for:
   - **IIS site name** — created if it does not exist, otherwise reconfigured.
   - **Application pool name** — created if missing and forced to **No Managed Code**
     (required for out-of-process ASP.NET Core hosting via ANCM).
   - **Site binding** — e.g. `http/*:8080:` (protocol/ip:port:host).
2. **Upgrade existing deployment files only** — copies the new published files to
   the selected existing deployment folder and performs no IIS configuration.
   Select this when the site's IIS configuration is already complete. Stop the
   app pool yourself first if IIS holds files open.

For the IIS-configuration mode, the installer:

- Copies the published files (including `web.config`) to the chosen physical path.
- Ensures the application pool exists and uses No Managed Code / AlwaysRunning.
- Creates the site (with the binding) if it does not exist, or repoints the existing
  site's physical path.
- Assigns the site's root application to the chosen app pool.
- Starts the app pool and site.

> **Note:** Place a valid `.env` file containing `MAIL_SENDER_CONFIG_JSON` next to
> `MailService.Api.dll` in the physical path, and ensure the app pool identity can
> read it. See the repository `README.md` for details.
