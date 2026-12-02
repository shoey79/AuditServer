using AuditUpload.Services;
using Microsoft.AspNetCore.Mvc;
using System.Formats.Asn1;
using System.Net;
using System.Text;
using System.Text.Json;

namespace AuditUpload.Controllers;

// ─────────────────────────────────────────────────────────────────────────────
// IP Allowlist Middleware
// ─────────────────────────────────────────────────────────────────────────────

public static class IpAllowlistMiddleware
{
    public static void UseIpAllowlist(this WebApplication app)
    {
        var raw = app.Configuration["UploadSettings:AllowedSourceIPs"]
            ?? throw new InvalidOperationException(
                "UploadSettings:AllowedSourceIPs is not configured " +
                "in appsettings.json.");

        var allowed = raw
            .Split(',', StringSplitOptions.RemoveEmptyEntries |
                        StringSplitOptions.TrimEntries)
            .Select(s =>
            {
                if (!IPAddress.TryParse(s, out var ip))
                    throw new InvalidOperationException(
                        $"UploadSettings:AllowedSourceIPs contains " +
                        $"invalid IP address: '{s}'");
                return ip;
            })
            .ToHashSet(new IPAddressComparer());

        var log = app.Services
            .GetRequiredService<ILogger<WebApplication>>();

        log.LogInformation(
            "Upload IP allowlist active — permitted sources: {IPs}",
            string.Join(", ", allowed));

        app.Use(async (context, next) =>
        {
            var remote = context.Connection.RemoteIpAddress;

            if (remote is not null && remote.IsIPv4MappedToIPv6)
                remote = remote.MapToIPv4();

            if (remote is null || !allowed.Contains(remote))
            {
                log.LogWarning(
                    "Upload BLOCKED — source IP {IP} is not in the " +
                    "allowlist. Permitted: {Allowed}",
                    remote?.ToString() ?? "unknown",
                    string.Join(", ", allowed));

                context.Response.StatusCode =
                    StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(
                    new { error = "Forbidden." });
                return;
            }

            log.LogInformation("Upload permitted from {IP}", remote);
            await next(context);
        });
    }
}

file sealed class IPAddressComparer : IEqualityComparer<IPAddress>
{
    public bool Equals(IPAddress? x, IPAddress? y) =>
        x is not null && y is not null && x.Equals(y);

    public int GetHashCode(IPAddress obj) =>
        obj.GetAddressBytes()
           .Aggregate(0, (h, b) => HashCode.Combine(h, b));
}


// ─────────────────────────────────────────────────────────────────────────────
// ASN.1 DER Parser
//
// Decodes the vendor payload format:
//
//   HTTP body
//     └─ Base64 encoded (Content-Transfer-Encoding: base64)
//         └─ CMS SignedData DER (RFC 3852, PKCS#7)
//             └─ OCTET STRING — inner payload (location found dynamically)
//                 └─ SEQUENCE of event records
//                     └─ Each record SEQUENCE contains:
//                         INTEGER          eventSerial
//                         GeneralizedTime  eventTime
//                         UTF8String       eventType
//                         UTF8String       eventDescription
//                         UTF8String       eventInitiator
//                         SEQUENCE         eventMetadata (0 or more UTF8Strings)
//
// The OCTET STRING offset within the CMS structure is found dynamically
// by walking the ASN.1 tree — not hardcoded — so the parser continues
// to work if the signing certificate size changes between files.
//
// String fields (eventType, eventDescription, eventInitiator) are read
// defensively via ReadStringOrSequence() which handles UTF8String,
// PrintableString, IA5String, and SEQUENCE-wrapped strings.
// ─────────────────────────────────────────────────────────────────────────────

public static class DerAuditParser
{
    public sealed record AuditRecord(
        long    Serial,
        string  Time,
        string  Type,
        string  Description,
        string  Initiator,
        string? Metadata);

    // ── Public entry point ────────────────────────────────────────────────────

    /// <summary>
    /// Takes raw HTTP body bytes and decodes them through the full pipeline:
    ///   1. Detect and handle encoding (raw DER, Base64, MIME-wrapped Base64)
    ///   2. Extract inner payload from CMS SignedData wrapper
    ///   3. Parse event records from inner payload
    /// </summary>
    public static List<AuditRecord> Parse(byte[] bodyBytes, ILogger log)
    {
        log.LogInformation(
            "Received body: {Len} bytes, first 8 bytes: {Hex}",
            bodyBytes.Length,
            BitConverter.ToString(bodyBytes[..Math.Min(8, bodyBytes.Length)]));

        // Step 1 — obtain raw DER bytes
        var derBytes = DecodeToDer(bodyBytes, log);

        log.LogInformation(
            "DER obtained: {Len} bytes, first 4 bytes: {Hex}",
            derBytes.Length,
            BitConverter.ToString(derBytes[..Math.Min(4, derBytes.Length)]));

        // Step 2 — extract inner payload from CMS SignedData
        var innerPayload = ExtractCmsPayload(derBytes, log);

        log.LogInformation(
            "Inner payload extracted: {Len} bytes", innerPayload.Length);

        // Step 3 — parse event records
        var records = ParseEventRecords(innerPayload, log);

        log.LogInformation("Parsed {Count} event records", records.Count);

        return records;
    }

    // ── Step 1: Decode body to raw DER bytes ──────────────────────────────────

    /// <summary>
    /// Handles all observed encoding variants from the sending application:
    ///
    ///   A) Raw DER binary — first byte is 0x30 (SEQUENCE tag)
    ///   B) Plain Base64 — entire body is Base64 text, no headers
    ///   C) MIME-wrapped Base64 — body contains Content-Transfer-Encoding
    ///      headers followed by Base64 content separated by a blank line
    ///   D) Best-effort — strips all non-Base64 characters and attempts decode
    ///
    /// Tries each strategy in order and logs which one succeeded.
    /// </summary>
    private static byte[] DecodeToDer(byte[] bodyBytes, ILogger log)
    {
        // Strategy A — already raw DER (starts with 0x30 SEQUENCE tag)
        if (bodyBytes.Length > 0 && bodyBytes[0] == 0x30)
        {
            log.LogInformation("Body is raw DER binary — using directly");
            return bodyBytes;
        }

        // Convert to string for text-based strategies.
        // Use Latin-1 (ISO-8859-1) rather than UTF-8 so no bytes are lost
        // if there are non-ASCII characters present.
        var bodyText = Encoding.Latin1.GetString(bodyBytes);

        log.LogInformation(
            "Body is text-based — first 100 chars: {Preview}",
            bodyText[..Math.Min(100, bodyText.Length)]
                .Replace("\r", "\\r").Replace("\n", "\\n"));

        // Strategy B — plain Base64, strip all whitespace and decode
        var stripped = StripToBase64Chars(bodyText);
        if (stripped.Length > 0)
        {
            try
            {
                var padded  = EnsurePadding(stripped);
                var decoded = Convert.FromBase64String(padded);

                if (decoded.Length > 0 && decoded[0] == 0x30)
                {
                    log.LogInformation(
                        "Strategy B succeeded: plain Base64 → {Len} bytes DER",
                        decoded.Length);
                    return decoded;
                }

                log.LogInformation(
                    "Strategy B: decoded but first byte is 0x{Byte:X2} " +
                    "(not 0x30) — trying next strategy",
                    decoded[0]);
            }
            catch (Exception ex)
            {
                log.LogInformation(
                    "Strategy B failed: {Msg}", ex.Message);
            }
        }

        // Strategy C — MIME-wrapped Base64
        // Strip MIME headers (lines before the first blank line)
        // then decode the Base64 body content
        var mimeBody = ExtractMimeBase64Body(bodyText, log);
        if (mimeBody is not null)
        {
            try
            {
                var padded  = EnsurePadding(mimeBody);
                var decoded = Convert.FromBase64String(padded);

                if (decoded.Length > 0 && decoded[0] == 0x30)
                {
                    log.LogInformation(
                        "Strategy C succeeded: MIME Base64 → {Len} bytes DER",
                        decoded.Length);
                    return decoded;
                }

                log.LogInformation(
                    "Strategy C: decoded but first byte is 0x{Byte:X2} " +
                    "(not 0x30) — trying next strategy",
                    decoded[0]);
            }
            catch (Exception ex)
            {
                log.LogInformation(
                    "Strategy C failed: {Msg}", ex.Message);
            }
        }

        // Strategy D — best-effort, log illegal characters for diagnosis
        log.LogWarning(
            "All standard strategies failed — attempting best-effort decode");

        var illegalChars = bodyText
            .Where(c => !IsBase64Char(c))
            .Distinct()
            .Take(20)
            .Select(c => $"0x{(int)c:X2}('{(char.IsControl(c) ? '?' : c)}')")
            .ToList();

        log.LogWarning(
            "Non-Base64 characters found in body: {Chars}",
            string.Join(", ", illegalChars));

        var lastResort = new string(bodyText.Where(IsBase64Char).ToArray());
        if (lastResort.Length > 0)
        {
            try
            {
                var padded  = EnsurePadding(lastResort);
                var decoded = Convert.FromBase64String(padded);

                log.LogWarning(
                    "Best-effort decode produced {Len} bytes — " +
                    "first byte: 0x{Byte:X2}",
                    decoded.Length,
                    decoded.Length > 0 ? decoded[0] : 0);

                if (decoded.Length > 0 && decoded[0] == 0x30)
                    return decoded;
            }
            catch (Exception ex)
            {
                log.LogError(
                    "Best-effort decode also failed: {Msg}", ex.Message);
            }
        }

        throw new InvalidOperationException(
            "Unable to decode the request body to DER. " +
            "Check the upload log for details of the illegal characters found. " +
            $"Body length: {bodyBytes.Length} bytes, " +
            $"first byte: 0x{bodyBytes[0]:X2}");
    }

    // ── MIME body extraction ──────────────────────────────────────────────────

    /// <summary>
    /// Extracts the Base64 content from a MIME-formatted body.
    /// Handles Content-Transfer-Encoding: base64 style messages where
    /// headers precede the Base64 content separated by a blank line.
    /// </summary>
    private static string? ExtractMimeBase64Body(string text, ILogger log)
    {
        var lines = text.Split(
            new[] { "\r\n", "\n" },
            StringSplitOptions.None);

        var bodyStart = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (string.IsNullOrWhiteSpace(lines[i]))
            {
                bodyStart = i + 1;
                break;
            }
        }

        if (bodyStart >= 0 && bodyStart < lines.Length)
        {
            log.LogInformation(
                "MIME headers found — body starts at line {Line}",
                bodyStart);

            var bodyLines = lines[bodyStart..]
                .Where(l => !string.IsNullOrWhiteSpace(l));

            var b64 = StripToBase64Chars(string.Join("", bodyLines));
            return b64.Length > 0 ? b64 : null;
        }

        return null;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static string StripToBase64Chars(string input) =>
        new(input.Where(IsBase64Char).ToArray());

    private static bool IsBase64Char(char c) =>
        (c >= 'A' && c <= 'Z') ||
        (c >= 'a' && c <= 'z') ||
        (c >= '0' && c <= '9') ||
        c == '+' || c == '/' || c == '=';

    private static string EnsurePadding(string b64)
    {
        var remainder = b64.Length % 4;
        return remainder switch
        {
            2 => b64 + "==",
            3 => b64 + "=",
            _ => b64
        };
    }

    // ── Step 2: Extract inner payload from CMS ────────────────────────────────

    /// <summary>
    /// Walks the CMS SignedData ASN.1 structure dynamically to locate
    /// the OCTET STRING containing the inner event payload.
    /// Does not rely on a hardcoded offset.
    /// </summary>
    private static byte[] ExtractCmsPayload(byte[] cmsBytes, ILogger log)
    {
        try
        {
            var reader = new AsnReader(cmsBytes, AsnEncodingRules.DER);

            // Outer SEQUENCE — ContentInfo
            var contentInfo = reader.ReadSequence();

            // OID — pkcs7-signedData (skip)
            contentInfo.ReadObjectIdentifier();

            // [0] EXPLICIT — wraps SignedData
            var signedDataWrapper = contentInfo.ReadSequence(
                new Asn1Tag(TagClass.ContextSpecific, 0,
                    isConstructed: true));

            // SEQUENCE — SignedData
            var signedData = signedDataWrapper.ReadSequence();

            // INTEGER — version (skip)
            signedData.ReadInteger();

            // SET — digestAlgorithms (skip)
            signedData.ReadSetOf();

            // SEQUENCE — encapContentInfo
            var encapContentInfo = signedData.ReadSequence();

            // OID — content type (skip)
            encapContentInfo.ReadObjectIdentifier();

            // [0] EXPLICIT — wraps the content
            var contentWrapper = encapContentInfo.ReadSequence(
                new Asn1Tag(TagClass.ContextSpecific, 0,
                    isConstructed: true));

            // OCTET STRING — inner payload
            var payload = contentWrapper.ReadOctetString();

            log.LogInformation(
                "CMS inner payload located dynamically — {Len} bytes",
                payload.Length);

            return payload;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Failed to extract inner payload from CMS structure: " +
                ex.Message, ex);
        }
    }

    // ── Step 3: Parse event records ───────────────────────────────────────────

    private static List<AuditRecord> ParseEventRecords(
        byte[] payload, ILogger log)
    {
        var records = new List<AuditRecord>();
        var skipped = 0;

        try
        {
            var outerReader = new AsnReader(payload, AsnEncodingRules.DER);
            var outerSeq    = outerReader.ReadSequence();

            // Skip leading INTEGER fields (vendor outer wrapper fields)
            while (outerSeq.HasData)
            {
                var peekTag = outerSeq.PeekTag();

                if (peekTag.TagClass == TagClass.Universal &&
                    peekTag.TagValue == (int)UniversalTagNumber.Integer)
                {
                    outerSeq.ReadInteger();
                    continue;
                }

                if (peekTag.TagClass == TagClass.Universal &&
                    peekTag.TagValue == (int)UniversalTagNumber.Sequence)
                {
                    var recordsSeq = outerSeq.ReadSequence();

                    while (recordsSeq.HasData)
                    {
                        try
                        {
                            var record = ParseSingleRecord(recordsSeq, log);
                            if (record is not null)
                                records.Add(record);
                        }
                        catch (Exception ex)
                        {
                            log.LogWarning(
                                "Skipping malformed record: {Msg}",
                                ex.Message);
                            skipped++;
                        }
                    }
                    break;
                }

                outerSeq.ReadEncodedValue();
            }
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(
                "Failed to parse event records from inner payload: " +
                ex.Message, ex);
        }

        if (skipped > 0)
            log.LogWarning("Skipped {Count} malformed records", skipped);

        return records;
    }

    /// <summary>
    /// Parses a single event record SEQUENCE.
    /// Fields: eventSerial, eventTime, eventType, eventDescription,
    ///         eventInitiator, eventMetadata (optional).
    /// String fields are read via ReadStringOrSequence which handles
    /// UTF8String, PrintableString, IA5String and SEQUENCE-wrapped variants.
    /// </summary>
    private static AuditRecord? ParseSingleRecord(
        AsnReader parentReader, ILogger log)
    {
        var record = parentReader.ReadSequence();

        // eventSerial — INTEGER
        var serialBig = record.ReadInteger();
        var serial    = (long)serialBig;

        // eventTime — GeneralizedTime
        var eventTime     = record.ReadGeneralizedTime();
        var timeFormatted = eventTime.UtcDateTime
            .ToString("yyyy-MM-dd HH:mm:ss");

        // eventType — UTF8String (or variant)
        var eventType = ReadStringOrSequence(record, "eventType", log);

        // eventDescription — UTF8String (or variant)
        var eventDescription = ReadStringOrSequence(
            record, "eventDescription", log);

        // eventInitiator — UTF8String (optional)
        // Per vendor spec this field is omitted for non-user-initiated events
        // such as system alerts or external device events.
        // If the next tag is a SEQUENCE it means eventInitiator is absent
        // and we have reached the eventMetadata field — do not consume it here.
        string eventInitiator = string.Empty;

        if (record.HasData)
        {
            var nextTag = record.PeekTag();

            if (nextTag.TagClass == TagClass.Universal &&
                nextTag.TagValue  != (int)UniversalTagNumber.Sequence)
            {
                // A non-SEQUENCE tag means eventInitiator is present
                eventInitiator = ReadStringOrSequence(
                    record, "eventInitiator", log);
            }
            else if (nextTag.TagClass == TagClass.Universal &&
                     nextTag.TagValue == (int)UniversalTagNumber.Sequence)
            {
                // SEQUENCE tag here means eventInitiator was omitted —
                // leave the reader positioned at the SEQUENCE so the
                // eventMetadata block below reads it correctly
                log.LogInformation(
                    "Serial {Serial}: eventInitiator omitted " +
                    "(non-user-initiated event)", serial);
            }
        }

        // eventMetadata — SEQUENCE of 0..n UTF8Strings (optional)
        string? metadata = null;

        if (record.HasData)
        {
            var peekTag = record.PeekTag();

            if (peekTag.TagClass == TagClass.Universal &&
                peekTag.TagValue == (int)UniversalTagNumber.Sequence)
            {
                var metaSeq   = record.ReadSequence();
                var metaParts = new List<string>();

                while (metaSeq.HasData)
                {
                    try
                    {
                        var innerTag = metaSeq.PeekTag();
                        if (innerTag.TagClass == TagClass.Universal &&
                            (innerTag.TagValue ==
                                (int)UniversalTagNumber.UTF8String      ||
                             innerTag.TagValue ==
                                (int)UniversalTagNumber.PrintableString ||
                             innerTag.TagValue ==
                                (int)UniversalTagNumber.IA5String))
                        {
                            var item = metaSeq.ReadCharacterString(
                                (UniversalTagNumber)innerTag.TagValue);
                            if (!string.IsNullOrWhiteSpace(item))
                                metaParts.Add(item);
                        }
                        else
                        {
                            metaSeq.ReadEncodedValue();
                        }
                    }
                    catch
                    {
                        metaSeq.ReadEncodedValue();
                    }
                }

                metadata = metaParts.Count > 0
                    ? string.Join(" | ", metaParts)
                    : null;
            }
        }

        return new AuditRecord(
            serial,
            timeFormatted,
            eventType,
            eventDescription,
            eventInitiator,
            metadata);
    }

    /// <summary>
    /// Reads a string field that may be encoded as:
    ///   - UTF8String       (0x0C) — normal case
    ///   - PrintableString  (0x13) — alternative vendor encoding
    ///   - IA5String        (0x16) — alternative vendor encoding
    ///   - SEQUENCE         (0x30) — vendor wraps some fields in a sequence
    ///     containing one or more string items, concatenated with ' | '
    ///
    /// Logs a warning when a SEQUENCE is encountered so the field name
    /// and pattern are visible in the upload log for diagnosis.
    /// </summary>
    private static string ReadStringOrSequence(
        AsnReader reader, string fieldName, ILogger log)
    {
        if (!reader.HasData)
            return string.Empty;

        var peekTag = reader.PeekTag();

        // Normal case — UTF8String
        if (peekTag.TagClass == TagClass.Universal &&
            peekTag.TagValue == (int)UniversalTagNumber.UTF8String)
        {
            return reader.ReadCharacterString(UniversalTagNumber.UTF8String);
        }

        // Alternative string encodings
        if (peekTag.TagClass == TagClass.Universal &&
            (peekTag.TagValue == (int)UniversalTagNumber.PrintableString ||
             peekTag.TagValue == (int)UniversalTagNumber.IA5String))
        {
            log.LogInformation(
                "Field {Field}: found tag {Tag} instead of UTF8String — " +
                "reading as string",
                fieldName, peekTag.TagValue);

            return reader.ReadCharacterString(
                (UniversalTagNumber)peekTag.TagValue);
        }

        // SEQUENCE-wrapped string — read all string items inside
        if (peekTag.TagClass == TagClass.Universal &&
            peekTag.TagValue == (int)UniversalTagNumber.Sequence)
        {
            log.LogWarning(
                "Field {Field}: expected UTF8String but found SEQUENCE — " +
                "reading items inside sequence and concatenating",
                fieldName);

            var seq   = reader.ReadSequence();
            var parts = new List<string>();

            while (seq.HasData)
            {
                try
                {
                    var innerTag = seq.PeekTag();
                    if (innerTag.TagClass == TagClass.Universal &&
                        (innerTag.TagValue ==
                            (int)UniversalTagNumber.UTF8String      ||
                         innerTag.TagValue ==
                            (int)UniversalTagNumber.PrintableString ||
                         innerTag.TagValue ==
                            (int)UniversalTagNumber.IA5String))
                    {
                        var s = seq.ReadCharacterString(
                            (UniversalTagNumber)innerTag.TagValue);
                        if (!string.IsNullOrWhiteSpace(s))
                            parts.Add(s);
                    }
                    else
                    {
                        seq.ReadEncodedValue();
                    }
                }
                catch
                {
                    seq.ReadEncodedValue();
                }
            }

            return string.Join(" | ", parts);
        }

        // Unknown tag — log and skip
        log.LogWarning(
            "Field {Field}: unexpected tag class={Class} value={Value} — " +
            "skipping element",
            fieldName,
            peekTag.TagClass,
            peekTag.TagValue);

        reader.ReadEncodedValue();
        return string.Empty;
    }

    // ── JSON serialisation ────────────────────────────────────────────────────

    /// <summary>
    /// Serialises parsed records to the JSON array format expected
    /// by usp_InsertEventBatch.
    /// </summary>
    public static string ToJson(List<AuditRecord> records)
    {
        var items = records.Select(r => new
        {
            Serial      = r.Serial,
            Time        = r.Time,
            Type        = r.Type,
            Description = r.Description,
            Initiator   = r.Initiator,
            Metadata    = r.Metadata
        });

        return JsonSerializer.Serialize(items,
            new JsonSerializerOptions { WriteIndented = false });
    }
}


// ─────────────────────────────────────────────────────────────────────────────
// Upload Controller
//
// POST /api/upload      — multipart form-data, field "file"
// POST /api/upload/raw  — raw body, any content type
//
// Both endpoints read raw bytes and pass them to DerAuditParser.Parse()
// which handles all encoding detection automatically.
// No [Consumes] restriction — content type header is not trusted.
// ─────────────────────────────────────────────────────────────────────────────

[ApiController]
[Route("api/upload")]
public class UploadController : ControllerBase
{
    private readonly IAuditRepository _repo;
    private readonly ILogger<UploadController> _log;
    private const int MaxBytes = 50 * 1024 * 1024;

    public UploadController(
        IAuditRepository repo,
        ILogger<UploadController> log)
    {
        _repo = repo;
        _log  = log;
    }

    /// <summary>
    /// Upload a DER file via multipart/form-data.
    /// Form field name must be "file".
    /// </summary>
    [HttpPost]
    [RequestSizeLimit(52_428_800)]
    public async Task<IActionResult> UploadFile(IFormFile file)
    {
        if (file is null || file.Length == 0)
            return BadRequest(new { error = "No file provided." });

        if (file.Length > MaxBytes)
            return BadRequest(new { error = "File exceeds 50 MB limit." });

        using var ms = new MemoryStream();
        await file.CopyToAsync(ms);
        return await Process(ms.ToArray(), file.FileName);
    }

    /// <summary>
    /// Upload raw body — accepts any content type including
    /// application/octet-stream as sent by the vendor system.
    /// The body is always treated as raw bytes regardless of
    /// the Content-Type header.
    /// </summary>
    [HttpPost("raw")]
    [RequestSizeLimit(52_428_800)]
    public async Task<IActionResult> UploadRaw()
    {
        using var ms = new MemoryStream();
        await Request.Body.CopyToAsync(ms);
        var bytes = ms.ToArray();

        if (bytes.Length == 0)
            return BadRequest(new { error = "Empty request body." });

        return await Process(bytes, fileName: null);
    }

    private async Task<IActionResult> Process(byte[] bytes, string? fileName)
    {
        var sourceIp = HttpContext.Connection.RemoteIpAddress?.ToString();

        List<DerAuditParser.AuditRecord> records;
        try
        {
            records = DerAuditParser.Parse(bytes, _log);
        }
        catch (Exception ex)
        {
            _log.LogError(ex,
                "DER parse failed for payload from {IP}: {Msg}",
                sourceIp, ex.Message);
            return BadRequest(new
            {
                error   = "Failed to parse the audit payload.",
                details = ex.Message
            });
        }

        if (records.Count == 0)
        {
            _log.LogWarning(
                "Payload from {IP} parsed successfully but contained " +
                "no event records", sourceIp);
            return Ok(new
            {
                batchID      = Guid.Empty,
                rowsInserted = 0,
                status       = "Success — no records found in payload"
            });
        }

        var json = DerAuditParser.ToJson(records);

        try
        {
            var result = await _repo.InsertBatchAsync(
                json,
                uploadedBy: $"system@{sourceIp}",
                sourceIp:   sourceIp,
                fileName:   fileName);

            _log.LogInformation(
                "Batch {BatchID} from {IP}: {Parsed} parsed, " +
                "{Inserted} inserted (duplicates skipped)",
                result.BatchID, sourceIp,
                records.Count, result.RowsInserted);

            return Ok(result);
        }
        catch (Exception ex)
        {
            _log.LogError(ex,
                "Database insert failed from {IP}", sourceIp);
            return StatusCode(500,
                new { error = "Insert failed. See server logs." });
        }
    }
}
