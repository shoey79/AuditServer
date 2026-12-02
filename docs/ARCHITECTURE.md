# Architecture and low-level design

## 1. Overview

Two ASP.NET Core applications run side by side in IIS (in-process hosting, ASP.NET Core Module V2) on one server and share one SQL Server database. They are separate on purpose: the upload path is unauthenticated and IP-restricted; the viewer path is authenticated and group-restricted. A compromise of one does not give the other's access.

```mermaid
flowchart LR
    D[Sending device] -- "HTTPS POST" --> U["AuditUpload<br/>anonymous + IP allowlist"]
    B[Browser, AD group member] -- "HTTPS + Kerberos" --> V["AuditViewer<br/>Negotiate + group policy"]
    U -- "usp_InsertEventBatch" --> DB[("AuditLogDB")]
    V -- "usp_SearchEvents, usp_ListEpochs" --> DB
    S["Scheduled task (weekly)"] -- "usp_PurgeExpiredEvents" --> DB
    A["Administrator (SSMS)"] -- "usp_StartNewSerialEpoch" --> DB
```

| Component | Technology |
| --- | --- |
| Web apps | ASP.NET Core on .NET 10, IIS in-process |
| Data access | Dapper over Microsoft.Data.SqlClient, stored procedures only, Windows integrated security |
| Logging | Serilog, rolling daily files (90 kept) and console |
| Authentication | Negotiate (Kerberos) via IIS Windows Authentication, viewer only |
| Page | One self-contained HTML file, no external resources |
| Database | SQL Server 2019 or later, schema `audit` |

## 2. Upload application (`src/AuditUpload`)

**Pipeline, in order**

1. `UseHsts`, `UseHttpsRedirection`.
2. `UseForwardedHeaders` (`X-Forwarded-For`/`-Proto`, known networks cleared) so the real client address is available.
3. Request logging.
4. `UseIpAllowlist`: compares the caller to `UploadSettings:AllowedSourceIPs`; others receive HTTP 403.
5. MVC controllers.

The allowlist **must** run after forwarded headers. Otherwise it sees the IIS loopback address.

**Endpoints:** `POST /api/upload/raw` (raw body) and `POST /api/upload` (multipart). Both call the same routine:

1. `DerAuditParser.Parse` decodes and parses the body ([PAYLOAD-FORMAT.md](PAYLOAD-FORMAT.md)). Failure returns 400.
2. No records returns 200 with `rowsInserted = 0`.
3. The records are serialised to a JSON array and passed to `usp_InsertEventBatch` with the sender's address.
4. The response carries `batchID`, `rowsInserted`, `status`.

## 3. Viewer application (`src/AuditViewer`)

- Authentication scheme: Negotiate. Policy `AuditViewers` requires an authenticated user in the role named by `Authorization:AllowedGroup`; it is also the **fallback policy**, so every endpoint and static file needs it. Nothing, including the page, is served before sign-in.
- Middleware replaces 401 and 403 responses with a small self-contained HTML page and removes the `WWW-Authenticate` challenge so browsers do not show a credential prompt.
- Endpoints (`api/viewer`):

| Route | Returns |
| --- | --- |
| `GET whoami` | `user`, `isAuthenticated`, `authenticationType`, `isAuthorised`, `requiredGroup` |
| `GET epochs` | Serial epochs, newest first |
| `GET search` | `page`, `pageSize`, `totalCount`, `totalPages`, `data` |

`search` query parameters, all optional: `eventId`, `serial`, `type`, `initiator`, `description`, `metadata`, `epochId`, `dateTimeFrom`, `dateTimeTo`, `sortField` (default `Serial`), `sortDesc` (default `true`), `page`, `pageSize` (default 100; the procedure caps it at 1,000).

**Page (`wwwroot/index.html`):** checks `whoami` first and shows only an access message if the user is not authorised. Filters, sortable columns, row detail, paging, CSV and JSON export, light/dark theme, text-size control. Times are UTC. The default view is the last 24 hours; exact Event ID or Serial lookups ignore the time range.

## 4. Database

| Table | Purpose |
| --- | --- |
| `audit.Events` | One row per event: `EventID` (identity), `EpochID`, `Serial`, `EventTime`, `Type`, `Description`, `Initiator`, `Metadata`, `ReceivedAt`, `SourceIP`, `BatchID` |
| `audit.UploadBatches` | One row per upload attempt: id, time, sender, row count, status (Pending, Success, Failed), error |
| `audit.SerialEpochs` | One row per serial epoch: id, start time, started by, reason, `IsCurrent` |

Indexes on `Events`: `EventTime`, `Type`, `Initiator`, `Serial`, `ReceivedAt`, and `(EpochID, Serial)`.

| Procedure | Caller | Behaviour |
| --- | --- | --- |
| `usp_InsertEventBatch` | Upload app | Records the batch; in one transaction reads the current epoch (`HOLDLOCK`) and inserts events from the JSON with `OPENJSON`, skipping any Serial already present in that epoch; marks the batch Success or Failed |
| `usp_SearchEvents` | Viewer app | Filtered, sorted, paged search. Text filters use `LIKE '%x%'`; Event ID and Serial are exact and ignore the date range. The sort field is checked against a whitelist and applied with CASE expressions (no dynamic SQL). Paging uses `OFFSET/FETCH`; the total is returned with each row |
| `usp_ListEpochs` | Viewer app | Epoch list |
| `usp_StartNewSerialEpoch` | Administrator | Closes the current epoch and opens a new one ([FAILBACK.md](FAILBACK.md)) |
| `usp_PurgeExpiredEvents` | Scheduled task | Deletes events and batches older than the retention period in batches of 5,000 |

**Permissions.** The web account is granted EXECUTE on the insert, search and epoch-list procedures and **denied** direct SELECT/INSERT/UPDATE/DELETE on the tables. The procedures work through ownership chaining. The purge account is granted EXECUTE on the purge procedure only. `usp_StartNewSerialEpoch` is granted to nobody; run it as a sysadmin.

## 5. Serial epochs

Duplicate detection is `NOT EXISTS (same EpochID and Serial)`. There is always exactly one current epoch; uploads go into it. See [FAILBACK.md](FAILBACK.md).

## 6. Security design

| Control | Upload | Viewer |
| --- | --- | --- |
| Network | Firewall limits callers to the sender | Firewall limits to the user network |
| Authentication | None in IIS | Windows Negotiate, Kerberos only, kernel-mode off |
| Authorisation | Source-IP allowlist | AD group on every endpoint and file |
| Database | EXECUTE on the insert procedure | EXECUTE on search and epoch list |
| Transport | TLS, HSTS | TLS, HSTS |
| Input | 50 MB limit; typed parse; `OPENJSON` insert | Sort field whitelist; parameterised values; HTML escaped in the page |

Residual risks: the upload endpoint is anonymous at IIS level, so the allowlist is the only gate; payload signatures are not verified.

## 7. Logging and operations

- Logs: `upload-<date>.log`, `viewer-<date>.log`, `purge_<date>.log` in the configured log folder.
- Every upload leaves a row in `audit.UploadBatches`.
- Retention is a weekly scheduled task because SQL Server Express has no SQL Agent.

## 8. Limitations

- One serial source per database (epochs are global).
- Duplicate key is Serial only.
- A missing or unparseable Serial is stored as 0.
- Viewer exports hold at most 1,000 records.
- SQL Server Express limits a database to 10 GB (2022 and earlier) or 50 GB (2025).
- Event times are stored and shown in UTC.
