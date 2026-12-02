# Installation guide

This guide installs the Audit Log Server on a single domain-joined Windows Server. Follow the steps in order. Check [REQUIREMENTS.md](REQUIREMENTS.md) first.

Commands are for **Windows PowerShell 5.1 run as Administrator** unless stated.

## 0. Choose your values

The examples use these placeholders. Decide your own values and substitute them everywhere.

| Placeholder | Example | Meaning |
| --- | --- | --- |
| `DOMAIN` | `EXAMPLE` | NetBIOS name of your AD domain |
| `AuditViewers` | `EXAMPLE\AuditViewers` | AD group allowed to use the viewer |
| `svc-audit$` | `EXAMPLE\svc-audit$` | Account both IIS application pools run as (gMSA shown, so the trailing `$`) |
| `svc-audit-purge$` | `EXAMPLE\svc-audit-purge$` | Account the weekly purge task runs as |
| `audit.example.com` | | Viewer host name |
| `audit-upload.example.com` | | Upload host name |
| `192.0.2.10` | | Fixed IP address of the sending device (use your real address) |
| `C:\AuditServer` | | Install root on the server |
| `AUDITSRV01` | | Name of the web server |

---

## 1. Active Directory (domain administrator)

### 1.1 Viewer group

```powershell
New-ADGroup -Name "AuditViewers" -GroupScope Global -GroupCategory Security `
    -Description "May use the Audit Log Viewer"
Add-ADGroupMember -Identity "AuditViewers" -Members "alice","bob"   # your users
```

### 1.2 Service accounts (gMSA)

A group Managed Service Account has no password to manage. Skip the first command if your domain already has a KDS root key.

```powershell
# Once per domain. In a production domain wait 10 hours before first use.
Add-KdsRootKey -EffectiveImmediately

New-ADServiceAccount -Name "svc-audit" -DNSHostName "svc-audit.example.local" `
    -PrincipalsAllowedToRetrieveManagedPassword 'AUDITSRV01$'

New-ADServiceAccount -Name "svc-audit-purge" -DNSHostName "svc-audit-purge.example.local" `
    -PrincipalsAllowedToRetrieveManagedPassword 'AUDITSRV01$'
```

On the **web server**:

```powershell
Install-WindowsFeature RSAT-AD-PowerShell
Install-ADServiceAccount svc-audit
Install-ADServiceAccount svc-audit-purge
Test-ADServiceAccount svc-audit          # must return True
Test-ADServiceAccount svc-audit-purge    # must return True
```

Give the purge account the *Log on as a batch job* right: **Local Security Policy > Local Policies > User Rights Assignment > Log on as a batch job** (or by Group Policy).

> Using ordinary service accounts instead of gMSAs works too. Wherever this guide says "gMSA", supply the account's password when prompted and omit the trailing `$`.

---

## 2. Install IIS and the .NET Hosting Bundle

```powershell
Install-WindowsFeature -Name Web-Server, Web-Windows-Auth, Web-Mgmt-Console, Web-WebSockets `
    -IncludeManagementTools
```

Install the **.NET 10 Windows Hosting Bundle** (download "ASP.NET Core Runtime 10.x - Windows Hosting Bundle" from <https://dotnet.microsoft.com/download/dotnet/10.0>). Run it as administrator, then:

```powershell
iisreset /restart
```

Check that IIS knows the module: IIS Manager > *Modules* (server level) lists `AspNetCoreModuleV2`.

> If you installed the Hosting Bundle **before** IIS, run its installer again and choose *Repair*.

---

## 3. Create folders and set permissions

```powershell
$root = "C:\AuditServer"
"Upload","Viewer","Logs","DataProtection","SQL","Scripts" |
    ForEach-Object { New-Item -ItemType Directory -Path (Join-Path $root $_) -Force | Out-Null }

# Web account: read the application files, write logs and the key ring
icacls "$root\Upload"         /grant 'EXAMPLE\svc-audit$:(OI)(CI)RX'
icacls "$root\Viewer"         /grant 'EXAMPLE\svc-audit$:(OI)(CI)RX'
icacls "$root\Logs"           /grant 'EXAMPLE\svc-audit$:(OI)(CI)M'
icacls "$root\DataProtection" /grant 'EXAMPLE\svc-audit$:(OI)(CI)M'

# Purge account: write its log file
icacls "$root\Logs"           /grant 'EXAMPLE\svc-audit-purge$:(OI)(CI)M'
```

Use single quotes around account names that end in `$`, or PowerShell treats `$` as a variable.

---

## 4. Create the database

Copy the `sql` folder to `C:\AuditServer\SQL`. Run the three scripts **in order** as a SQL Server sysadmin. Each takes the account name as a scripting variable, so no script contains a site-specific name.

```powershell
cd C:\AuditServer\SQL

sqlcmd -S .\SQLEXPRESS -E -b -v APP_ACCOUNT='EXAMPLE\svc-audit$'       -i 01_CreateDatabase.sql
sqlcmd -S .\SQLEXPRESS -E -b -v PURGE_ACCOUNT='EXAMPLE\svc-audit-purge$' -i 02_PurgeAccess.sql
sqlcmd -S .\SQLEXPRESS -E -b -v APP_ACCOUNT='EXAMPLE\svc-audit$'       -i 03_SerialEpochs.sql
```

Using SSMS instead: open each script, choose **Query > SQLCMD Mode**, add a first line such as `:setvar APP_ACCOUNT "EXAMPLE\svc-audit$"` (or `:setvar PURGE_ACCOUNT ...` for script 02), then execute.

What each script does:

| Script | Purpose |
| --- | --- |
| `01_CreateDatabase.sql` | Creates `AuditLogDB`, the `audit` schema, tables, indexes and procedures; creates the web account's SQL login and grants it EXECUTE on the procedures only |
| `02_PurgeAccess.sql` | Creates the purge account's login and grants it EXECUTE on `usp_PurgeExpiredEvents` only |
| `03_SerialEpochs.sql` | Adds serial epochs (needed for failback) and replaces the insert and search procedures with epoch-aware versions |

Always run `03` after `01`. Do **not** run `01` again on a database that already holds data: it would restore the older procedures. All three scripts are safe to re-run, with that exception.

Verify:

```powershell
sqlcmd -S .\SQLEXPRESS -d AuditLogDB -E -Q "EXEC [audit].[usp_ListEpochs];"
```

You should see one row: Epoch 1, marked current.

---

## 5. Build and publish the applications

Do this on the **build machine** (needs the .NET 10 SDK and internet access to NuGet).

```powershell
git clone https://github.com/<owner>/audit-log-server.git
cd audit-log-server

dotnet publish src\AuditUpload -c Release -o publish\AuditUpload
dotnet publish src\AuditViewer -c Release -o publish\AuditViewer
```

Check that each output folder contains the application DLL, `appsettings.json` and `web.config`, and that `publish\AuditViewer\wwwroot\index.html` exists. If a published `web.config` differs from the one in `src\<app>\`, copy the one from `src` over it.

If the build machine is offline, restore on a connected machine and copy the whole repository folder, including `obj`, across. The build output itself needs no internet.

Copy the output to the server:

```powershell
robocopy publish\AuditUpload \\AUDITSRV01\C$\AuditServer\Upload /E
robocopy publish\AuditViewer \\AUDITSRV01\C$\AuditServer\Viewer /E
```

(or use any file copy method). The server needs only the Hosting Bundle, not the SDK.

---

## 6. Configure the applications

### 6.1 Upload: `C:\AuditServer\Upload\appsettings.json`

```json
{
  "ConnectionStrings": {
    "AuditLogDB": "Server=.\\SQLEXPRESS;Database=AuditLogDB;Integrated Security=True;TrustServerCertificate=True;Application Name=AuditUpload"
  },
  "UploadSettings": {
    "AllowedSourceIPs": "192.0.2.10"
  },
  "AuditServer": {
    "LogDirectory": "C:\\AuditServer\\Logs"
  }
}
```

(Keep the other keys from the file; only the values above change.)

| Key | Meaning |
| --- | --- |
| `UploadSettings:AllowedSourceIPs` | Comma-separated IPv4/IPv6 addresses allowed to upload, for example `192.0.2.10,192.0.2.11`. Every other address gets HTTP 403. The application will not start with the `CHANGE_ME` placeholder |
| `AuditServer:LogDirectory` | Where `upload-<date>.log` is written. Empty means `%ProgramData%\AuditServer\Logs` |
| `ConnectionStrings:AuditLogDB` | Change the server name if SQL Server is not local or the instance is not `SQLEXPRESS` |

### 6.2 Viewer: `C:\AuditServer\Viewer\appsettings.json`

```json
{
  "ConnectionStrings": {
    "AuditLogDB": "Server=.\\SQLEXPRESS;Database=AuditLogDB;Integrated Security=True;TrustServerCertificate=True;Application Name=AuditViewer"
  },
  "Authorization": {
    "AllowedGroup": "EXAMPLE\\AuditViewers"
  },
  "AuditServer": {
    "LogDirectory": "C:\\AuditServer\\Logs",
    "DataProtectionDirectory": "C:\\AuditServer\\DataProtection"
  }
}
```

| Key | Meaning |
| --- | --- |
| `Authorization:AllowedGroup` | `DOMAIN\Group` whose members may use the viewer. Required; the application will not start with the `CHANGE_ME` placeholder |
| `AuditServer:LogDirectory` | Where `viewer-<date>.log` is written |
| `AuditServer:DataProtectionDirectory` | Where ASP.NET stores its key ring so it survives restarts |

In JSON, write each backslash twice.

### 6.3 `web.config`

Each application folder contains a `web.config` that selects the ASP.NET Core module, disables or enables the right authentication and sets request limits. Leave it as supplied.

If you ever edit it, save it as **UTF-8 without BOM** (Notepad on current Windows does this; PowerShell 5.1 `Out-File` does not). A byte-order mark makes IIS report an error such as HTTP 500.19.

To capture start-up errors, set `stdoutLogEnabled="true"` in `web.config`, create the `logs` folder inside the application folder, grant the web account Modify on it, and recycle the pool. Turn it off again afterwards.

---

## 7. Application pools

In **IIS Manager > Application Pools > Add Application Pool**, create two pools:

| Setting | `AuditUploadPool` | `AuditViewerPool` |
| --- | --- | --- |
| .NET CLR version | **No Managed Code** | **No Managed Code** |
| Managed pipeline | Integrated | Integrated |

For each pool open **Advanced Settings** and set:

| Setting | Value |
| --- | --- |
| Identity | Custom account `EXAMPLE\svc-audit$` (leave the password **blank** for a gMSA) |
| Idle Time-out (minutes) | `0` |
| Start Mode | `AlwaysRunning` |

---

## 8. IIS sites, certificates and authentication

### 8.1 Upload site

1. **Sites > Add Website**
   - Site name `AuditUpload`, application pool `AuditUploadPool`, physical path `C:\AuditServer\Upload`.
   - Binding: type `https`, port `443`, host name `audit-upload.example.com`, tick **Require Server Name Indication**, choose the certificate for that name.
2. Select the site > **Authentication**: Anonymous **Enabled**, Windows Authentication **Disabled**, everything else disabled.

The application restricts callers by IP. Do not add IIS authentication here.

### 8.2 Viewer site

1. **Sites > Add Website**
   - Site name `AuditViewer`, application pool `AuditViewerPool`, physical path `C:\AuditServer\Viewer`.
   - Binding: type `https`, port `443`, host name `audit.example.com`, tick **Require Server Name Indication**, choose the certificate for that name.
2. Select the site > **Authentication**: Anonymous **Disabled**, Windows Authentication **Enabled**.
3. Select **Windows Authentication > Providers** and make the list exactly **`Negotiate:Kerberos`** (remove `NTLM` and plain `Negotiate`). Use only Kerberos so credentials are never sent as a fall-back prompt.
4. Select **Windows Authentication > Advanced Settings** and **untick "Enable Kernel-mode authentication"**. Extended Protection: Off.

> **Kernel-mode authentication must be off.** When the pool runs as a domain service account rather than NetworkService, kernel-mode authentication makes every sign-in fail with HTTP 401 in an endless loop. This is the most common installation fault.

> If IIS reports **HTTP 500.19 "This configuration section cannot be used at this path ... locked"**, the authentication sections are locked at server level. Set the options in IIS Manager as above (it stores them centrally), or unlock them:
> ```powershell
> & "$env:windir\system32\inetsrv\appcmd.exe" unlock config -section:system.webServer/security/authentication/windowsAuthentication
> & "$env:windir\system32\inetsrv\appcmd.exe" unlock config -section:system.webServer/security/authentication/anonymousAuthentication
> ```

---

## 9. Register the Kerberos SPN (domain administrator)

Kerberos needs a service principal name for the viewer host name, registered on the account the viewer pool runs as. Run from a Command Prompt with domain rights:

```
setspn -S HTTP/audit.example.com EXAMPLE\svc-audit$
setspn -S HTTP/audit EXAMPLE\svc-audit$
```

Verify, and check there are no duplicates (duplicates silently break Kerberos):

```
setspn -L EXAMPLE\svc-audit$
setspn -X
```

Register the **short and the fully qualified** names users might type. Do not register an SPN for the upload name: that site uses no authentication.

For a gMSA the account must be allowed to register SPNs on itself (it is by default). Users must reach the viewer by a name that matches an SPN, not by IP address.

---

## 10. Windows Firewall

```powershell
# Upload: only the sending device(s)
New-NetFirewallRule -DisplayName "AuditServer Upload Inbound (192.0.2.10)" `
    -Direction Inbound -Protocol TCP -LocalPort 443 `
    -RemoteAddress "192.0.2.10" -Action Allow -Profile Any

# Viewer: users on the domain network
New-NetFirewallRule -DisplayName "AuditServer Viewer Inbound (Domain)" `
    -Direction Inbound -Protocol TCP -LocalPort 443 `
    -Action Allow -Profile Domain
```

Both sites share port 443, so the viewer rule also lets domain clients reach the upload name; the application's IP allowlist still rejects them with HTTP 403. If you need the network to block them as well, restrict the viewer rule with `-RemoteAddress` to your user subnets and apply any perimeter firewall rules there too.

Remove any default rule that allows port 443 from everywhere.

---

## 11. Harden TLS (recommended)

Disable TLS 1.0 and 1.1 on the server, then restart:

```powershell
foreach ($v in "TLS 1.0","TLS 1.1") {
    $p = "HKLM:\SYSTEM\CurrentControlSet\Control\SecurityProviders\SCHANNEL\Protocols\$v\Server"
    New-Item $p -Force | Out-Null
    New-ItemProperty $p -Name Enabled           -Value 0 -PropertyType DWORD -Force | Out-Null
    New-ItemProperty $p -Name DisabledByDefault -Value 1 -PropertyType DWORD -Force | Out-Null
}
Restart-Computer
```

Alternatively use a tool such as IIS Crypto with its "Best Practices" template. Make sure your sending device supports TLS 1.2 before you disable older versions.

---

## 12. Browser setting for silent sign-in

For users to sign in without a prompt, add the viewer URL to the **Local intranet** zone.

- **Group Policy (recommended):** *Computer or User Configuration > Administrative Templates > Windows Components > Internet Explorer > Internet Control Panel > Security Page > Site to Zone Assignment List*: Enabled, add `https://audit.example.com` with value `1`. Edge and Chrome honour this setting on Windows.
- **Single PC:** run `inetcpl.cpl` > *Security* > *Local intranet* > *Sites* > *Advanced*, add the URL; then *Custom level* > *User Authentication* > *Logon* > *Automatic logon only in Intranet zone*.

---

## 13. Retention purge (scheduled task)

SQL Server Express has no SQL Server Agent, so the purge runs as a Windows scheduled task. Copy `scripts\RunPurge.ps1` and `scripts\Register-PurgeTask.ps1` to `C:\AuditServer\Scripts`, then:

```powershell
cd C:\AuditServer\Scripts
.\Register-PurgeTask.ps1 -TaskAccount 'EXAMPLE\svc-audit-purge$' `
    -LogDirectory 'C:\AuditServer\Logs'
```

If SQL Server is not the local `.\SQLEXPRESS` instance add `-SqlInstance 'SERVER\INSTANCE'`.

The task runs every Sunday at 02:00 (`-At` changes the time) and deletes events older than 5 years in batches of 5,000. To change the retention period edit the `-RetentionYears` default in `RunPurge.ps1`.

Test it:

```powershell
Start-ScheduledTask -TaskName "AuditLog Retention Purge"
Get-Content "C:\AuditServer\Logs\purge_$(Get-Date -Format yyyyMMdd).log"
```

---

## 14. Configure the sending device

Point the device at:

```
POST https://audit-upload.example.com/api/upload/raw
```

- Body: the Base64 text of the DER payload described in [PAYLOAD-FORMAT.md](PAYLOAD-FORMAT.md).
- The `Content-Type` header is ignored.
- The device must trust the certificate and must be sending from an address listed in `AllowedSourceIPs`.
- A successful response is HTTP 200 with `batchID`, `rowsInserted` and `status`.

---

## 15. Verify the installation

### 15.1 Upload accepts a test payload from an allowed address

On a machine whose IP is in `AllowedSourceIPs` (temporarily add a test machine's IP if needed):

```powershell
python tools\make_test_payload.py --count 5 --start 1 --out test_payload.b64 --selfcheck
curl.exe -sS --data-binary "@test_payload.b64" https://audit-upload.example.com/api/upload/raw
```

Expected: `{"batchID":"...","rowsInserted":5,"status":"Success"}`. Send the same file again: `rowsInserted` is `0` because the serials already exist.

### 15.2 Upload rejects other addresses

From any other machine:

```powershell
curl.exe -sS -i --data-binary "x" https://audit-upload.example.com/api/upload/raw
```

Expected: `HTTP/1.1 403 Forbidden` and `{"error":"Forbidden."}`.

### 15.3 Viewer sign-in

From a domain PC, as a member of the viewer group, open `https://audit.example.com`. Expected: no password prompt, the page loads, your account name shows top right, and the five test events appear (the default range is the last 24 hours).

From PowerShell:

```powershell
Invoke-RestMethod https://audit.example.com/api/viewer/whoami -UseDefaultCredentials
```

Expected: `isAuthenticated` and `isAuthorised` both `True`, and `requiredGroup` showing your group.

### 15.4 Viewer refuses non-members

Sign in as a user **not** in the group. Expected: an "Access Denied" page and no data. Without credentials (or from a non-domain machine) the response is HTTP 401.

### 15.5 Check the logs and database

```powershell
Get-ChildItem C:\AuditServer\Logs
sqlcmd -S .\SQLEXPRESS -d AuditLogDB -E -Q "SELECT TOP 5 UploadedAt, SourceIP, [RowCount], Status FROM audit.UploadBatches ORDER BY UploadedAt DESC"
```

If something fails, see [ADMIN-TROUBLESHOOTING.md](ADMIN-TROUBLESHOOTING.md).

---

## 16. Backups and maintenance

- Back up `AuditLogDB` regularly, for example:
  ```powershell
  sqlcmd -S .\SQLEXPRESS -E -Q "BACKUP DATABASE [AuditLogDB] TO DISK='C:\Backups\AuditLogDB.bak' WITH INIT, COMPRESSION"
  ```
- Back up `appsettings.json` for both applications.
- Watch free disk space and, on SQL Express, the database size limit (10 GB; 50 GB on 2025).
- Logs roll daily and the last 90 files are kept.
- Renew the TLS certificates before they expire and rebind them in IIS.

## 17. Updating an existing installation

1. Back up the database and both `appsettings.json` files.
2. Pull the new version, then rebuild with the commands in section 5.
3. Stop the two sites (or place an `app_offline.htm` file in each application folder).
4. Copy the new output over the old application folders. **Do not overwrite `appsettings.json`**; compare it with the new one and add any new keys.
5. Run any **new** SQL scripts named in the release notes. Scripts `02` and `03` are safe to re-run; do not re-run `01` on a live database.
6. Start the sites (remove `app_offline.htm`) and recycle both pools.
7. Repeat the checks in section 15.

## 18. After the sending device is factory reset

Follow [FAILBACK.md](FAILBACK.md).

## 19. Uninstalling

```powershell
Unregister-ScheduledTask -TaskName "AuditLog Retention Purge" -Confirm:$false
Remove-WebSite AuditUpload; Remove-WebSite AuditViewer          # needs: Import-Module WebAdministration
Remove-WebAppPool AuditUploadPool; Remove-WebAppPool AuditViewerPool
# Optional, destroys all stored audit data:
# sqlcmd -S .\SQLEXPRESS -E -Q "DROP DATABASE [AuditLogDB]"
```

Remove the firewall rules, the SPNs (`setspn -D`), the group and the service accounts if they are no longer needed.
