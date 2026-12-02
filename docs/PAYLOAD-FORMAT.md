# Payload format

The upload endpoint accepts one batch of events per HTTP request.

```
POST /api/upload/raw          (raw body, any Content-Type)
POST /api/upload              (multipart/form-data, field name "file")
```

Both read the body as bytes and run it through the same decoder. The `Content-Type` header is ignored. The maximum size is 50 MB.

## Layers

```
HTTP body
 └─ Base64 text                         (or raw DER, see "Decoding")
     └─ CMS SignedData, DER             (ContentInfo, signedData)
         └─ encapsulated OCTET STRING
             └─ SEQUENCE
                 ├─ INTEGER ...          zero or more leading wrapper fields (ignored)
                 └─ SEQUENCE             the list of events
                     └─ SEQUENCE         one event
                         ├─ INTEGER            serial
                         ├─ GeneralizedTime    event time (UTC, no fractional seconds)
                         ├─ UTF8String         type
                         ├─ UTF8String         description
                         ├─ UTF8String         initiator            (optional)
                         └─ SEQUENCE of UTF8String   metadata       (optional)
```

The CMS signature is **not verified**. The structure is walked by tag, not by fixed offsets, so the signing certificate size does not matter.

## Event fields

| Field | ASN.1 | Stored as | Notes |
| --- | --- | --- | --- |
| Serial | INTEGER | `BIGINT` | The sender's counter. Used for duplicate detection within an epoch |
| Time | GeneralizedTime | `DATETIME2(0)`, UTC | Records with an unreadable time are dropped |
| Type | UTF8String | `NVARCHAR(100)` | Short category |
| Description | UTF8String | `NVARCHAR(500)` | |
| Initiator | UTF8String | `NVARCHAR(256)` | Optional. Missing values are stored as `UNKNOWN` |
| Metadata | SEQUENCE of UTF8String | `NVARCHAR(MAX)` | Optional free text, for example XML or JSON |

After the optional initiator the decoder checks the next tag: a UTF8String is the initiator, a SEQUENCE is the metadata. An event with no initiator but with metadata is therefore valid.

## Decoding

The body is tried in this order until one yields DER starting with the SEQUENCE tag (`0x30`):

1. Already raw DER.
2. Plain Base64 with whitespace removed.
3. MIME-style Base64 with headers and a blank line before the content.
4. Best effort: strip every non-Base64 character and decode.

The upload log records which strategy succeeded.

## Duplicates

A record whose Serial already exists **in the current epoch** is skipped silently, so a sender may repeat events in every upload. The response reports how many rows were actually inserted.

## Response

HTTP 200:

```json
{ "batchID": "6b1c...", "rowsInserted": 5, "status": "Success" }
```

| Status | Meaning |
| --- | --- |
| 200 | Processed. `rowsInserted` may be lower than the number sent (duplicates) or `0` |
| 400 | The payload could not be decoded or parsed; the message says why |
| 403 | The caller's address is not in `UploadSettings:AllowedSourceIPs` |
| 500 | Database error; see the server log |

## Generating a test payload

`tools/make_test_payload.py` builds a structurally valid, unsigned payload:

```
python tools/make_test_payload.py --count 5 --start 1 --out test_payload.b64 --selfcheck
curl.exe --data-binary "@test_payload.b64" https://audit-upload.example.com/api/upload/raw
```
