using Dapper;
using Microsoft.Data.SqlClient;

namespace AuditViewer.Services;

// ── Models ────────────────────────────────────────────────────────────────────

public record AuditEvent(
    long        EventID,
    int         EpochID,
    long        Serial,
    DateTime    EventTime,
    string      Type,
    string      Description,
    string      Initiator,
    string?     Metadata,
    DateTime    ReceivedAt,
    string?     SourceIP,
    Guid?       BatchID,
    int         TotalCount);

public record SearchQuery(
    long?   EventID      = null,
    long?   Serial       = null,
    string? Type         = null,
    string? Initiator    = null,
    string? Description  = null,
    string? Metadata     = null,
    int?    EpochID      = null,
    string? DateTimeFrom = null,
    string? DateTimeTo   = null,
    string  SortField    = "Serial",
    bool    SortDesc     = true,
    int     PageNumber   = 1,
    int     PageSize     = 100);

public record EpochInfo(
    int      EpochID,
    DateTime StartedAt,
    string?  StartedBy,
    string?  Reason,
    bool     IsCurrent);

// ── Interface ─────────────────────────────────────────────────────────────────

public interface IAuditRepository
{
    Task<IEnumerable<AuditEvent>> SearchAsync(SearchQuery query);
    Task<IEnumerable<EpochInfo>>  ListEpochsAsync();
}

// ── Implementation ────────────────────────────────────────────────────────────

public class AuditRepository : IAuditRepository
{
    private readonly string _cs;

    public AuditRepository(IConfiguration configuration)
    {
        _cs = configuration.GetConnectionString("AuditLogDB")
            ?? throw new InvalidOperationException(
                "Connection string 'AuditLogDB' not found in appsettings.json.");
    }

    private SqlConnection Conn() => new(_cs);

    public async Task<IEnumerable<AuditEvent>> SearchAsync(SearchQuery q)
    {
        await using var conn = Conn();
        await conn.OpenAsync();

        var styles = System.Globalization.DateTimeStyles.AssumeUniversal;

        DateTime? dtFrom = q.DateTimeFrom is not null
            ? DateTime.Parse(q.DateTimeFrom, null, styles) : null;
        DateTime? dtTo = q.DateTimeTo is not null
            ? DateTime.Parse(q.DateTimeTo,   null, styles) : null;

        return await conn.QueryAsync<AuditEvent>(
            "[audit].[usp_SearchEvents]",
            new { q.EventID, q.Serial, q.Type, q.Initiator, q.Description,
                  q.Metadata, q.EpochID,
                  DateTimeFrom = dtFrom, DateTimeTo = dtTo,
                  q.SortField,
                  SortDesc = q.SortDesc ? 1 : 0,
                  q.PageNumber, q.PageSize },
            commandType: System.Data.CommandType.StoredProcedure,
            commandTimeout: 30);
    }

    public async Task<IEnumerable<EpochInfo>> ListEpochsAsync()
    {
        await using var conn = Conn();
        await conn.OpenAsync();
        return await conn.QueryAsync<EpochInfo>(
            "[audit].[usp_ListEpochs]",
            commandType: System.Data.CommandType.StoredProcedure,
            commandTimeout: 30);
    }
}
