# Audit Log Server

A small, self-hosted service for **receiving, storing and browsing audit events** sent by an appliance or application over HTTPS. It runs on Windows Server with IIS and SQL Server, uses Windows (Kerberos) sign-in for people, and needs no internet access once installed.

It is made of two separate web applications that share one database:

| Application | Purpose | Access control |
| --- | --- | --- |
| **AuditUpload** | Receives event batches from the sending device | Anonymous in IIS, restricted to an **IP allowlist** in the app, plus firewall rules |
| **AuditViewer** | Search, sort, view and export events in a browser | **Windows authentication (Kerberos)**, restricted to one AD group |

```mermaid
flowchart LR
    D[Sending device] -- "HTTPS POST (Base64 DER)" --> U[AuditUpload site<br/>IP allowlist]
    P[Person in AD group] -- "HTTPS + Kerberos" --> V[AuditViewer site<br/>group check]
    U -- "usp_InsertEventBatch" --> DB[(AuditLogDB<br/>SQL Server)]
    V -- "usp_SearchEvents<br/>usp_ListEpochs" --> DB
    T[Weekly purge task] -- "usp_PurgeExpiredEvents" --> DB
```

## Features

- Accepts the payload as **Base64-encoded CMS SignedData (DER)** containing event records (see [docs/PAYLOAD-FORMAT.md](docs/PAYLOAD-FORMAT.md)).
- **Duplicate-safe**: the sender can repeat events; a Serial already stored is skipped.
- **Serial epochs** for failback: after the sending device is factory reset and its counter restarts, start a new epoch so new events are accepted and history is kept ([docs/FAILBACK.md](docs/FAILBACK.md)).
- Viewer page works **fully offline** (no external scripts, fonts or CDNs): search by Event ID, Serial, Type, Initiator, Description, Metadata, epoch and time range; sort any column; page through results; open a record for full detail; export CSV or JSON; light and dark themes; adjustable text size.
- **Least-privilege database access**: the web applications can only execute stored procedures; they have no direct table rights.
- **Retention**: events older than 5 years are purged by a weekly scheduled task (configurable).
- Nothing is shown to the browser until the user is authenticated and in the viewer group.

## Requirements (summary)

| Item | Requirement |
| --- | --- |
| Server OS | Windows Server 2019 or later, domain-joined |
| Web server | IIS 10 with Windows Authentication |
| Runtime | .NET 10 **Windows Hosting Bundle** (ASP.NET Core Module V2) |
| Database | SQL Server 2019 or later (Express is sufficient) |
| Identity | Active Directory: a viewer group and a service account (a gMSA is recommended) |
| TLS | A certificate for each site name, trusted by the clients |
| Build machine | .NET 10 SDK (can be a different machine from the server) |

Full list, including accounts, DNS and network: [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md).

## Quick start

1. Read [docs/REQUIREMENTS.md](docs/REQUIREMENTS.md) and prepare the accounts, group, DNS names and certificates.
2. Follow [docs/INSTALL.md](docs/INSTALL.md) from top to bottom. In outline:
   1. Install IIS features and the .NET 10 Hosting Bundle.
   2. Run `sql/01_CreateDatabase.sql`, `sql/02_PurgeAccess.sql`, `sql/03_SerialEpochs.sql`.
   3. `dotnet publish` both applications and copy them to the server.
   4. Edit each `appsettings.json` (viewer group, allowed sender IPs, folders).
   5. Create two application pools and two IIS sites; set authentication; register the Kerberos SPN.
   6. Register the purge scheduled task.
   7. Send a test payload with `tools/make_test_payload.py` and open the viewer.
3. Point the sending device at `https://<upload-host>/api/upload/raw`.

## Repository layout

```
src/AuditUpload/      Upload API (ASP.NET Core): IP allowlist, DER decoder and parser
src/AuditViewer/      Viewer API and the single-file viewer page (wwwroot/index.html)
sql/                  01 database, 02 purge account, 03 serial epochs
scripts/              Retention purge script and scheduled-task registration (PowerShell 5.1)
tools/                Test payload generator (Python 3, standard library only)
docs/                 Requirements, install, architecture, user guide, admin troubleshooting
```

## Configuration at a glance

| Setting | File | Meaning |
| --- | --- | --- |
| `UploadSettings:AllowedSourceIPs` | `AuditUpload/appsettings.json` | Comma-separated IPs allowed to upload; all others get HTTP 403 |
| `Authorization:AllowedGroup` | `AuditViewer/appsettings.json` | `DOMAIN\Group` allowed to use the viewer |
| `ConnectionStrings:AuditLogDB` | both | SQL Server connection (Windows integrated security) |
| `AuditServer:LogDirectory` | both | Folder for log files (default `%ProgramData%\AuditServer\Logs`) |
| `AuditServer:DataProtectionDirectory` | viewer | Folder for ASP.NET key ring (default `%ProgramData%\AuditServer\DataProtection`) |

Both applications refuse to start if the placeholder `CHANGE_ME` values are left in place.

## Security notes

- The upload endpoint has **no authentication**; the IP allowlist and firewall are its only controls. Keep it on a restricted network and do not expose it to the internet.
- The CMS signature on uploaded payloads is **not verified**; the payload is only unwrapped.
- Use CA-trusted certificates and disable TLS 1.0 and 1.1 on the server.
- Treat exports as audit data and store them accordingly.
- Please report vulnerabilities privately to the repository owner rather than in a public issue.

## Known limitations

- One serial source per database. If two devices with independent serial counters report to the same database, per-source epochs would be needed. Run one audit server per device, or ensure they share one serial sequence.
- Duplicate detection uses Serial only, within the current epoch.
- Viewer exports contain at most 1,000 records; narrow the search and export in parts.
- The SQL Server Express database size limit is 10 GB (2022 and earlier) or 50 GB (2025).
- Windows-only: IIS and Windows authentication are required.

## Documentation

- [Requirements](docs/REQUIREMENTS.md)
- [Installation guide](docs/INSTALL.md)
- [Architecture / low-level design](docs/ARCHITECTURE.md)
- [Payload format](docs/PAYLOAD-FORMAT.md)
- [Failback after a factory reset](docs/FAILBACK.md)
- [User guide](docs/USER-GUIDE.md)
- [Administrator troubleshooting](docs/ADMIN-TROUBLESHOOTING.md)

## Licence

[MIT](LICENSE).
