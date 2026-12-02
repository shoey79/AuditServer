#!/usr/bin/env python3
"""
Generate a test payload for the Audit Upload API.

Produces the same layout the upload API decodes:

    Base64 text
      -> CMS SignedData (DER)
          -> OCTET STRING
              -> SEQUENCE { INTEGER wrapper fields..., SEQUENCE of records }
                  record = SEQUENCE {
                      INTEGER          serial,
                      GeneralizedTime  time,
                      UTF8String       type,
                      UTF8String       description,
                      UTF8String       initiator      (optional),
                      SEQUENCE of UTF8String metadata (optional) }

The CMS wrapper is structurally valid but unsigned: the API does not verify
signatures, it only unwraps the content. Standard library only, Python 3.8+.

Usage:
    python make_test_payload.py                      # 5 records, serials 1-5
    python make_test_payload.py --count 20 --start 100 --out test.b64
    python make_test_payload.py --selfcheck          # decode and print what was built

Send it from a machine whose IP is in UploadSettings:AllowedSourceIPs:
    curl.exe --data-binary "@test.b64" https://YOUR-UPLOAD-HOST/api/upload/raw
"""
import argparse
import base64
import sys
from datetime import datetime, timedelta, timezone

# ---- minimal DER encoder ---------------------------------------------------

def _len(n: int) -> bytes:
    if n < 0x80:
        return bytes([n])
    b = n.to_bytes((n.bit_length() + 7) // 8, "big")
    return bytes([0x80 | len(b)]) + b

def tlv(tag: int, content: bytes) -> bytes:
    return bytes([tag]) + _len(len(content)) + content

def integer(n: int) -> bytes:
    length = max(1, (n.bit_length() + 8) // 8)  # leaves room for the sign bit
    return tlv(0x02, n.to_bytes(length, "big", signed=True))

def utf8(s: str) -> bytes:
    return tlv(0x0C, s.encode("utf-8"))

def gtime(dt: datetime) -> bytes:
    return tlv(0x18, dt.astimezone(timezone.utc).strftime("%Y%m%d%H%M%SZ").encode("ascii"))

def sequence(*parts: bytes) -> bytes:
    return tlv(0x30, b"".join(parts))

OID_SIGNED_DATA = bytes.fromhex("2a864886f70d010702")   # 1.2.840.113549.1.7.2
OID_DATA        = bytes.fromhex("2a864886f70d010701")   # 1.2.840.113549.1.7.1
OID_SHA256      = bytes.fromhex("608648016503040201")   # 2.16.840.1.101.3.4.2.1

# ---- payload builders ------------------------------------------------------

def record(serial, when, typ, desc, initiator=None, metadata=None) -> bytes:
    parts = [integer(serial), gtime(when), utf8(typ), utf8(desc)]
    if initiator is not None:
        parts.append(utf8(initiator))
    if metadata:
        parts.append(sequence(*[utf8(m) for m in metadata]))
    return sequence(*parts)

def sample_records(start: int, count: int):
    now = datetime.now(timezone.utc).replace(microsecond=0)
    kinds = [
        ("User Login",     "User signed in",             "EXAMPLE\\alice", ['{"client":"192.0.2.10"}']),
        ("User Logout",    "User signed out",            "EXAMPLE\\alice", None),
        ("Clock Changed",  "System time adjusted",       None,             ['{"offsetMs":12}']),
        ("Config Change",  "Setting updated",            "EXAMPLE\\bob",   ["<change><key>timeout</key></change>"]),
        ("Time Sync OK",   "Time synchronisation OK",    None,             None),
    ]
    out = []
    for i in range(count):
        typ, desc, who, meta = kinds[i % len(kinds)]
        when = now - timedelta(minutes=(count - i))
        out.append(record(start + i, when, typ, desc, who, meta))
    return out

def build_cms(records) -> bytes:
    inner = sequence(integer(1), sequence(*records))           # vendor wrapper + records
    encap = sequence(tlv(0x06, OID_DATA), tlv(0xA0, tlv(0x04, inner)))
    digests = tlv(0x31, sequence(tlv(0x06, OID_SHA256), tlv(0x05, b"")))
    signed = sequence(integer(1), digests, encap)
    return sequence(tlv(0x06, OID_SIGNED_DATA), tlv(0xA0, signed))

# ---- tiny reader used only for --selfcheck ---------------------------------

def _read(buf, pos):
    tag = buf[pos]; pos += 1
    n = buf[pos]; pos += 1
    if n & 0x80:
        k = n & 0x7F
        n = int.from_bytes(buf[pos:pos + k], "big"); pos += k
    return tag, buf[pos:pos + n], pos + n

def selfcheck(der: bytes):
    _, ci, _ = _read(der, 0)
    _, _, p = _read(ci, 0)                      # OID
    _, wrap, _ = _read(ci, p)                   # [0]
    _, sd, _ = _read(wrap, 0)                   # SignedData
    _, _, p = _read(sd, 0)                      # version
    _, _, p = _read(sd, p)                      # digestAlgorithms
    _, enc, _ = _read(sd, p)                    # encapContentInfo
    _, _, p = _read(enc, 0)                     # OID
    _, w2, _ = _read(enc, p)                    # [0]
    tag, payload, _ = _read(w2, 0)              # OCTET STRING
    assert tag == 0x04, "expected OCTET STRING"
    _, outer, _ = _read(payload, 0)
    p = 0
    while p < len(outer):
        t, body, p = _read(outer, p)
        if t == 0x30:
            break
    q, rows = 0, []
    while q < len(body):
        _, rec, q = _read(body, q)
        r = 0
        _, ser, r = _read(rec, r); _, tm, r = _read(rec, r)
        _, ty, r = _read(rec, r); _, de, r = _read(rec, r)
        who = meta = None
        if r < len(rec):
            t, v, r = _read(rec, r)
            if t == 0x0C: who = v.decode()
            else: meta = v
        if r < len(rec):
            t, v, r = _read(rec, r)
            meta = v
        rows.append((int.from_bytes(ser, "big", signed=True), tm.decode(), ty.decode(), de.decode(), who, meta is not None))
    return rows

def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--count", type=int, default=5, help="number of records (default 5)")
    ap.add_argument("--start", type=int, default=1, help="first Serial (default 1)")
    ap.add_argument("--out", default="test_payload.b64", help="output file (default test_payload.b64)")
    ap.add_argument("--selfcheck", action="store_true", help="decode the result and print each record")
    a = ap.parse_args()

    der = build_cms(sample_records(a.start, a.count))
    with open(a.out, "w", newline="") as f:
        f.write(base64.b64encode(der).decode("ascii"))
    print(f"Wrote {a.out}: {a.count} records, serials {a.start}-{a.start + a.count - 1}, {len(der)} bytes DER")
    if a.selfcheck:
        for row in selfcheck(der):
            print("  serial={0} time={1} type={2!r} desc={3!r} initiator={4!r} metadata={5}".format(*row))

if __name__ == "__main__":
    sys.exit(main())
