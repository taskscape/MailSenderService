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
  `C:\Program Files\Inno Setup`, `C:\Program Files\Inno Setup 6`, `C:\Program Files\Inno Setup 7`
  (or pass `-IsccPath`).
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

Run `MailService.Api-Setup.exe` **as administrator**. The wizard prompts for:

1. **IIS site name** — created if it does not exist, otherwise reconfigured.
2. **Application pool name** — created if missing and forced to **No Managed Code**
   (required for out-of-process ASP.NET Core hosting via ANCM).
3. **Physical path** — the deployment folder that receives the published files and
   becomes the site's physical path.
4. **Site binding** — e.g. `http/*:8080:` (protocol/ip:port:host).

On install the setup:

- Copies the published files (including `web.config`) to the chosen physical path.
- Ensures the application pool exists and uses No Managed Code / AlwaysRunning.
- Creates the site (with the binding) if it does not exist, or repoints the existing
  site's physical path.
- Assigns the site's root application to the chosen app pool.
- Starts the app pool and site.

> **Note:** Remember to place a valid `.env` file (`MAIL_API_KEY`, `SMTP_CONFIG_JSON`)
> next to `MailService.Api.dll` in the physical path, and ensure the app pool identity
> can read it. See the repository `README.md` for details.
