# Deployment package

Updates an existing MailService.Api site on IIS. For a first installation, use the [installer](../installer/README.md).

## On the server

You need Windows Server 2019 or later, the ASP.NET Core 10 Hosting Bundle and administrator rights.

1. Copy the zip file to the server. Right-click it, choose **Properties** and **Unblock** if that option is shown. Then unzip it to a local folder.
2. Open **PowerShell as administrator** in that folder and run:

   ```powershell
   powershell -ExecutionPolicy Bypass -File .\Deploy-MailService.ps1
   ```

3. Enter the API key when asked, or press Enter to create a new one. It is stored as `MAIL_SENDER_API_KEY` in the environment variables of the application pool.
4. Set the same key in every application that sends mail. Until then they get `401`.

The script finds the site by itself. If several sites run the service, add `-SiteName "name in IIS"`.

## What the script does

- **Checks first.** The new version reads your current `.env`. If something is wrong, the script explains it and changes nothing.
- **Moves the configuration.** `.env`, queued mail and logs go to `C:\ProgramData\Taskscape\MailService`, which only administrators and the application pool can open. Choose another folder with `-DataDirectory`. The `.env` in the web site folder is copied, not deleted; the script tells you when you can delete it.
- **Keeps your settings.** Bindings, certificates, `appsettings.json` and `web.config` stay as they are. The application pool is set to `AlwaysRunning` without idle time-out, so that queued mail is always sent.
- **Tests the result.** It calls the health check, and the API with the key, without sending mail. If the new version does not work, it restores the previous program files and shows the error from the event log.

**Delete the key file of the first version only after the update has succeeded.** The previous version needs it if the script has to go back.

## Changing the API key

```powershell
powershell -ExecutionPolicy Bypass -File .\Deploy-MailService.ps1 -ChangeApiKey
```

This asks for a new key and restarts the service. Change the key in all applications at the same time.

## Going back by hand

Every update leaves a folder such as `MailService.Api-backup-20270104-093000` next to the site folder. To go back, stop the application pool, copy its contents over the site folder, delete `appsettings.Production.json` if the update created it, and start the pool.

## Creating the package

```powershell
.\deploy\build-package.ps1 -Version 1.1.0
```

The result is `deploy\output\MailService.Api-1.1.0.zip`.
