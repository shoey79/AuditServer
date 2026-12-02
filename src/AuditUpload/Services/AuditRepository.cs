using Dapper;
using Microsoft.Data.SqlClient;

namespace AuditUpload.Services;

// ── Models ────────────────────────────────────────────────────────────────────

public record AuditEvent(
    long        EventID,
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

public record UploadResult(
    Guid   BatchID,
    int    RowsInserted,
    string Status);

public record SearchQuery(
    long?   EventID      = null,
    long?   Serial       = null,
    string? Type         = null,
    string? Initiator    = null,
    string? Description  = null,
    string? DateTimeFrom = null,
    string? DateTimeTo   = null,
    int     PageNumber   = 1,
    int     PageSize     = 100);

// ── Interface ─────────────────────────────────────────────────────────────────

public interface IAuditRepository
{
    Task<UploadResult> InsertBatchAsync(
        string  json,
        string? uploadedBy,
        string? sourceIp,
        string? fileName);

    Task<IEnumerable<AuditEvent>> SearchAsync(SearchQuery query);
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

    public async Task<UploadResult> InsertBatchAsync(
        string json, string? uploadedBy, string? sourceIp, string? fileName)
    {
        await using var conn = Conn();
        await conn.OpenAsync();
        return await conn.QuerySingleAsync<UploadResult>(
            "[audit].[usp_InsertEventBatch]",
            new { JsonPayload = json, UploadedBy = uploadedBy,
                  SourceIP = sourceIp, FileName = fileName },
            commandType: System.Data.CommandType.StoredProcedure,
            commandTimeout: 120);
    }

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
                  DateTimeFrom = dtFrom, DateTimeTo = dtTo,
                  q.PageNumber, q.PageSize },
            commandType: System.Data.CommandType.StoredProcedure,
            commandTimeout: 30);
    }
}
