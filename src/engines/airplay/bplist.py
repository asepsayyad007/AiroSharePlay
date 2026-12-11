"""Binary property list (bplist00) parser and builder, ported from TwinDesk bplist.js."""
from datetime import datetime, timezone
import struct

_EPOCH = 978307200  # 2001-01-01T00:00:00Z


class Real(float):
    """Forces a whole number to serialize as a bplist real (e.g. refreshRate)."""


def parse(buf: bytes):
    if not isinstance(buf, (bytes, bytearray, memoryview)) or len(buf) < 40 or buf[:8] != b"bplist00":
        raise ValueError("not a binary plist")
    t = len(buf) - 32
    off_size = buf[t + 6]
    ref_size = buf[t + 7]
    count = int.from_bytes(buf[t + 8:t + 16], "big")
    top = int.from_bytes(buf[t + 16:t + 24], "big")
    table = int.from_bytes(buf[t + 24:t + 32], "big")
    if not off_size or not ref_size or off_size > 8 or ref_size > 8 or count > 1_000_000 or table + count * off_size > t:
        raise ValueError("bad plist trailer")

    def uint(at: int, n: int) -> int:
        return int.from_bytes(buf[at:at + n], "big")

    def offset(i: int) -> int:
        return uint(table + i * off_size, off_size)

    depth = 0

    def length(at: int):
        n = buf[at] & 0x0f
        if n != 0x0f:
            return n, at + 1
        m = buf[at + 1]
        if (m & 0xf0) != 0x10:
            raise ValueError("bad plist length")
        sz = 1 << (m & 0x0f)
        return uint(at + 2, sz), at + 2 + sz

    def obj(i: int):
        nonlocal depth
        if i >= count:
            raise ValueError("bad plist ref")
        depth += 1
        if depth > 64:
            depth -= 1
            raise ValueError("plist too deep")
        try:
            return read(offset(i))
        finally:
            depth -= 1

    def read(at: int):
        if at >= t:
            raise ValueError("bad plist offset")
        m = buf[at]
        hi = m >> 4
        if hi == 0x0:
            if m == 0x08:
                return False
            if m == 0x09:
                return True
            return None
        if hi == 0x1:
            sz = 1 << (m & 0x0f)
            if sz == 8:
                return int.from_bytes(buf[at + 1:at + 9], "big", signed=True)
            if sz == 16:
                return int.from_bytes(buf[at + 1:at + 17], "big", signed=True)
            return uint(at + 1, sz)
        if hi == 0x2:
            if (m & 0x0f) == 2:
                return struct.unpack(">f", buf[at + 1:at + 5])[0]
            return struct.unpack(">d", buf[at + 1:at + 9])[0]
        if hi == 0x3:
            sec = struct.unpack(">d", buf[at + 1:at + 9])[0]
            return datetime.fromtimestamp(sec + _EPOCH, tz=timezone.utc)
        if hi == 0x4:
            n, s = length(at)
            return bytes(buf[s:s + n])
        if hi == 0x5:
            n, s = length(at)
            return bytes(buf[s:s + n]).decode("latin1")
        if hi == 0x6:
            n, s = length(at)
            return bytes(buf[s:s + n * 2]).decode("utf-16-be")
        if hi == 0x8:
            return uint(at + 1, (m & 0x0f) + 1)
        if hi == 0xa:
            n, s = length(at)
            return [obj(uint(s + k * ref_size, ref_size)) for k in range(n)]
        if hi == 0xd:
            n, s = length(at)
            out = {}
            for k in range(n):
                key = obj(uint(s + k * ref_size, ref_size))
                out[str(key)] = obj(uint(s + (n + k) * ref_size, ref_size))
            return out
        raise ValueError(f"plist type 0x{m:02x}")

    return obj(top)


def build(root) -> bytes:
    def size_for(n: int) -> int:
        if n < 256:
            return 1
        if n < 65536:
            return 2
        if n < 2**32:
            return 4
        return 8

    def int_obj(v: int) -> bytes:
        if v < 0 or v > 0xffffffff:
            return b"\x13" + v.to_bytes(8, "big", signed=True)
        if v < 256:
            return b"\x10" + v.to_bytes(1, "big")
        if v < 65536:
            return b"\x11" + v.to_bytes(2, "big")
        return b"\x12" + v.to_bytes(4, "big")

    def marker(typ: int, n: int) -> bytes:
        if n < 15:
            return bytes([(typ << 4) | n])
        return bytes([(typ << 4) | 0x0f]) + int_obj(n)

    nodes = []

    def add(v) -> int:
        i = len(nodes)
        nodes.append(None)
        if v is None:
            nodes[i] = (b"\x00", None)
        elif isinstance(v, bool):
            nodes[i] = (b"\x09" if v else b"\x08", None)
        elif isinstance(v, Real):
            nodes[i] = (b"\x23" + struct.pack(">d", float(v)), None)
        elif isinstance(v, int):
            nodes[i] = (int_obj(v), None)
        elif isinstance(v, float):
            if v.is_integer() and -2**63 <= v < 2**63:
                nodes[i] = (int_obj(int(v)), None)
            else:
                nodes[i] = (b"\x23" + struct.pack(">d", v), None)
        elif isinstance(v, str):
            try:
                raw = v.encode("ascii")
                nodes[i] = (marker(0x5, len(raw)) + raw, None)
            except UnicodeEncodeError:
                raw = v.encode("utf-16-be")
                nodes[i] = (marker(0x6, len(raw) // 2) + raw, None)
        elif isinstance(v, (bytes, bytearray, memoryview)):
            raw = bytes(v)
            nodes[i] = (marker(0x4, len(raw)) + raw, None)
        elif isinstance(v, datetime):
            sec = v.timestamp() - _EPOCH
            nodes[i] = (b"\x33" + struct.pack(">d", sec), None)
        elif isinstance(v, (list, tuple)):
            refs = [add(x) for x in v]
            nodes[i] = (None, (0xa, len(v), refs))
        elif isinstance(v, dict):
            keys = [k for k, val in v.items() if val is not None]
            kr = [add(str(k)) for k in keys]
            vr = [add(v[k]) for k in keys]
            nodes[i] = (None, (0xd, len(keys), kr + vr))
        else:
            raise TypeError(f"can't put {type(v).__name__} in a plist")
        return i

    add(root)
    ref_size = size_for(len(nodes))
    objs = []
    for raw, col in nodes:
        if raw is not None:
            objs.append(raw)
        else:
            typ, n, refs = col
            objs.append(marker(typ, n) + b"".join(r.to_bytes(ref_size, "big") for r in refs))

    out = bytearray(b"bplist00")
    offsets = []
    for o in objs:
        offsets.append(len(out))
        out.extend(o)
    table_off = len(out)
    off_size = size_for(table_off)
    for o in offsets:
        out.extend(o.to_bytes(off_size, "big"))
    trailer = bytearray(32)
    trailer[6] = off_size
    trailer[7] = ref_size
    trailer[8:16] = len(objs).to_bytes(8, "big")
    trailer[24:32] = table_off.to_bytes(8, "big")
    out.extend(trailer)
    return bytes(out)
