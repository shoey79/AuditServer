# Requirements

Check everything on this page before you start [INSTALL.md](INSTALL.md).

## 1. Server

| Item | Requirement | Notes |
| --- | --- | --- |
| Operating system | Windows Server 2019 or later | Domain-joined. Windows only; IIS and Windows authentication are required |
| CPU / RAM | 2 vCPU, 4 GB RAM minimum | Plus what SQL Server needs if it runs on the same host |
| Disk | Space for the database and logs | Size for your event volume; SQL Server Express is limited to 10 GB per database (50 GB on 2025) |
| IIS | IIS 10 with the **Web Server** and **Windows Authentication** role services | Installed in the install guide |
| .NET runtime | **.NET 10 Windows Hosting Bundle** | Includes the ASP.NET Core Runtime and ASP.NET Core Module V2. Restart IIS after installing |
| Database | SQL Server 2019 or later | Express edition is sufficient. The guide assumes a local instance named `SQLEXPRESS` (`.\SQLEXPRESS`) |
| PowerShell | Windows PowerShell 5.1 | The supplied scripts target 5.1 |
| `sqlcmd` | Installed with SQL Server or the command-line utilities | Used to run the SQL scripts and the purge |

SQL Server may run on the same server or a different one. If it is remote, change the connection strings and grant the accounts access to that instance.

## 2. Build machine

The applications are built once and the output copied to the server, so the server needs no internet access or SDK.

| Item | Requirement |
| --- | --- |
| .NET SDK | **.NET 10 SDK** |
| Internet | Access to NuGet (`api.nuget.org`) to restore packages, on the build machine only |
| Source | This repository |

NuGet packages used: Dapper, Microsoft.Data.SqlClient, Microsoft.AspNetCore.Authentication.Negotiate, Serilog.AspNetCore, Serilog.Sinks.File. They are restored at build time and included in the published output.

## 3. Active Directory and accounts

| Object | Purpose | Notes |
| --- | --- | --- |
| Security group, for example `DOMAIN\AuditViewers` | People allowed to use the viewer | Domain Global group. Set in `Authorization:AllowedGroup` |
| Service account for the web applications | Identity of both IIS application pools and of the SQL login | A **group Managed Service Account (gMSA)** is recommended, for example `DOMAIN\svc-audit$`. A normal service account also works |
| Service account for the purge task | Runs the weekly retention purge | Separate from the web account is recommended, for example `DOMAIN\svc-audit-purge$`. Needs the "Log on as a batch job" right |

A gMSA needs a KDS root key in the domain and the server to be allowed to retrieve its password. See the install guide.

## 4. Network, DNS and certificates

| Item | Requirement |
| --- | --- |
| Two host names | One for upload (for example `audit-upload.example.com`) and one for the viewer (`audit.example.com`). Both can point at the same server; they need different names because both use port 443 |
| DNS | Records for both names, resolvable by the sending device and by viewer users |
| TLS certificates | One certificate per name (or a SAN/wildcard certificate) issued by a CA the clients trust, installed in *Local Computer > Personal* |
| Port 443 inbound | Upload name: from the sending device(s) only. Viewer name: from the user network only |
| Sender IPs | The fixed IP address(es) the sending device uses. They go in `UploadSettings:AllowedSourceIPs` and the firewall |
| Time | Server clock synchronised (Kerberos needs clocks within 5 minutes) |

If a load balancer, reverse proxy or NAT sits between the sender and the server, the address the application sees may not be the sender's real address. The allowlist must contain the address the **server** sees.

## 5. Clients

| Client | Requirement |
| --- | --- |
| Viewer users | A domain-joined PC or Remote Desktop session and a current browser (Edge, Chrome or Firefox). The viewer URL must be in the browser's **Local intranet** zone for silent sign-in |
| Sending device | Able to POST an HTTPS request to the upload URL and to trust the server certificate. See [PAYLOAD-FORMAT.md](PAYLOAD-FORMAT.md) |
| Test tool (optional) | Python 3.8 or later on any workstation, to run `tools/make_test_payload.py` |

## 6. Permissions you will need to install

- Local administrator on the server (IIS, folders, firewall, scheduled task).
- `sysadmin` on the SQL Server instance (to run the database scripts).
- Rights in Active Directory to create a group and a gMSA, and to register an SPN (Domain Admin, or delegated).
- Access to the CA or a certificate for the two names.
