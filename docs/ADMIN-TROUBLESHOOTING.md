# Administrator troubleshooting

Paths assume the install root `C:\AuditServer` used in [INSTALL.md](INSTALL.md). Logs are in the folder set by `AuditServer:LogDirectory`: `upload-<date>.log` and `viewer-<date>.log`; the purge writes `purge_<date>.log`. Every upload also leaves a row in `audit.UploadBatches` with its sender, status and any error.

## First checks

1. Are both IIS sites started and both application pools running?
2. Is the SQL Server service running?
3. Open `https://<viewer-host>/api/viewer/whoami` as the affected user. It shows the account, whether it is authenticated and in the group, and the required group.
4. Read the newest log file and the newest `UploadBatches` rows.

## Viewer

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| Repeated sign-in prompts or HTTP 401 | Kernel-mode authentication is on while the pool runs as a domain account; SPN missing or duplicated; user reaching the site by IP or an alias with no SPN | Disable kernel-mode authentication on the site; register the SPN for the exact host name on the pool account; run `setspn -X` for duplicates |
| Browser asks for a password | Site not in the browser's Local intranet zone | Add it by Group Policy |
| Access Denied page | User not in the configured group | Add to the group; the user must sign out and in again to refresh the group token |
| App will not start; log says `Authorization:AllowedGroup is not configured` | Placeholder or empty value in `appsettings.json` | Set `Authorization:AllowedGroup` to `DOMAIN\Group` |
| HTTP 500.19 "configuration section is locked" | Authentication sections locked at server level | Set authentication in IIS Manager, or unlock the sections (see INSTALL.md section 8.2) |
| HTTP 500.19, 500.30, or "bad module" | `web.config` saved with a BOM; Hosting Bundle missing or installed before IIS | Re-save `web.config` as UTF-8 without BOM; repair the Hosting Bundle; `iisreset` |
| HTTP 500.30 on start | Application failed at start-up | Enable `stdoutLogEnabled` in `web.config` temporarily and read the log folder; check the application log in Event Viewer |
| Epoch filter or column missing, or searches return a server error | `03_SerialEpochs.sql` not run, or the browser holds an old page | Run `03_SerialEpochs.sql`; republish the viewer; Ctrl+F5 |
| Export has fewer rows than the counter | Exports are limited to 1,000 records | Narrow the search and export in parts |

## Upload

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| HTTP 403 from the sender | Source IP is not in `UploadSettings:AllowedSourceIPs`, or a proxy or NAT changes the address the app sees | Read the blocked address in the upload log; correct `appsettings.json`; recycle the pool |
| App will not start; log mentions an invalid IP address | Placeholder or malformed value in `UploadSettings:AllowedSourceIPs` | Use comma-separated valid IPs |
| HTTP 400 "Failed to parse" | The body is not the expected Base64 DER payload | Read the decode-strategy lines in the upload log; check what the sender posts ([PAYLOAD-FORMAT.md](PAYLOAD-FORMAT.md)) |
| HTTP 200 with `rowsInserted` 0 | Every Serial already exists in the current epoch (normal if the sender repeats events), or the records have unreadable times | Compare with `usp_ListEpochs` and the highest Serial; see the epoch row below |
| HTTP 500 "Insert failed" | SQL Server stopped; the web account lacks EXECUTE; no current epoch (error 50001) | Start SQL Server; re-run the grant lines of `01` and `03`; check `SerialEpochs` has a row with `IsCurrent = 1` |
| New events stop after the sender was factory reset | Its Serial restarted and matches existing serials in the current epoch | Start a new epoch ([FAILBACK.md](FAILBACK.md)) |
| Some records missing | The parser rejected them as malformed | Search the upload log for "Skipping malformed record" warnings |

## Database and housekeeping

| Symptom | Likely cause | Fix |
| --- | --- | --- |
| Old events not removed | The purge task did not run or failed | Check the task's history and the latest `purge_<date>.log`; confirm the account has run `02_PurgeAccess.sql` and the "Log on as a batch job" right |
| Purge log shows "permission denied" | Purge account lacks EXECUTE | Run `02_PurgeAccess.sql` for that account |
| Database nearly full | SQL Express size limit (10 GB; 50 GB on 2025) | Check the size and purge log; plan an upgrade |
| `usp_StartNewSerialEpoch` fails with error 50002 | The current epoch holds no events (already reset) | No action; wait for the device to send, then check `usp_ListEpochs` |
| Login for the web account fails | gMSA not installed or not allowed to log on to this server | `Test-ADServiceAccount svc-audit` must return True |

## Useful queries (run against `AuditLogDB`)

```sql
-- Latest uploads and their outcome
SELECT TOP 20 UploadedAt, SourceIP, [RowCount], Status, ErrorMessage
FROM audit.UploadBatches ORDER BY UploadedAt DESC;

-- Epochs and what each holds
EXEC [audit].[usp_ListEpochs];
SELECT EpochID, COUNT_BIG(*) AS Events, MIN(Serial) AS MinSerial, MAX(Serial) AS MaxSerial,
       MAX(EventTime) AS LastEvent
FROM audit.Events GROUP BY EpochID ORDER BY EpochID;

-- Rows that arrived in the last hour
SELECT COUNT_BIG(*) FROM audit.Events WHERE ReceivedAt > DATEADD(HOUR, -1, SYSUTCDATETIME());
```

## Useful checks

```powershell
Test-ADServiceAccount svc-audit                      # gMSA usable on this server
setspn -L EXAMPLE\svc-audit$                        # SPNs on the pool account
setspn -X                                           # duplicate SPNs in the domain
Get-NetFirewallRule -DisplayName "AuditServer*" | Select DisplayName, Enabled, Action
Get-ScheduledTask -TaskName "AuditLog Retention Purge" | Get-ScheduledTaskInfo
```
