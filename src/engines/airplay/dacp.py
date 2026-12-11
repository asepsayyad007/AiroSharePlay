"""DACP remote control for AirPlay music mode (Play/Pause, Next, Previous).

Ported from TwinDesk shared/airplay/dacp.js.
"""
import http.client
import socket
import struct
import threading
import time

_PORTS: dict[tuple[str, str], int] = {}
_LOCK = threading.Lock()


def _encode_name(labels: list[str]) -> bytes:
    out = bytearray()
    for l in labels:
        b = l.encode("utf-8")
        out.append(len(b))
        out.extend(b)
    out.append(0)
    return bytes(out)


def _skip_name(b: bytes, i: int) -> int:
    for _ in range(128):
        if i >= len(b):
            return -1
        n = b[i]
        if n == 0:
            return i + 1
        if (n & 0xC0) == 0xC0:
            return i + 2
        i += 1 + n
    return -1


def srv_port(b: bytes) -> int:
    if len(b) < 12:
        return 0
    qd = struct.unpack_from(">H", b, 4)[0]
    rr = sum(struct.unpack_from(">HHH", b, 6))
    i = 12
    for _ in range(qd):
        i = _skip_name(b, i)
        if i < 0:
            return 0
        i += 4
    for _ in range(rr):
        if i < 0 or i + 10 > len(b):
            break
        i = _skip_name(b, i)
        if i < 0 or i + 10 > len(b):
            return 0
        rtype, _, _, rlen = struct.unpack_from(">HHIH", b, i)
        if rtype == 33 and rlen >= 6 and i + 16 <= len(b):
            return struct.unpack_from(">H", b, i + 14)[0]
        i += 10 + rlen
    return 0


def find_port(ip: str, dacp_id: str) -> int:
    key = (ip, dacp_id)
    with _LOCK:
        if key in _PORTS:
            return _PORTS[key]
    q = (
        bytes([0, 0x2A, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0])
        + _encode_name([f"iTunes_Ctrl_{dacp_id}", "_dacp", "_tcp", "local"])
        + bytes([0, 33, 0x80, 1])
    )
    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.settimeout(0.35)
    try:
        s.bind(("", 0))
        end = time.monotonic() + 2.5
        last_ask = 0.0
        while time.monotonic() < end:
            now = time.monotonic()
            if now - last_ask >= 0.7:
                last_ask = now
                for dst in ("224.0.0.251", ip):
                    try:
                        s.sendto(q, (dst, 5353))
                    except OSError:
                        pass
            try:
                data, _ = s.recvfrom(4096)
                p = srv_port(data)
                if p:
                    with _LOCK:
                        _PORTS[key] = p
                    return p
            except socket.timeout:
                continue
            except OSError:
                break
    finally:
        try:
            s.close()
        except OSError:
            pass
    return 0


def dacp_send(who: dict | None, cmd: str) -> bool:
    if not who or not who.get("ip") or not who.get("id") or not who.get("remote"):
        return False
    if cmd not in ("playpause", "nextitem", "previtem", "play", "pause"):
        return False
    ip = who["ip"]
    dacp_id = who["id"]
    port = find_port(ip, dacp_id)
    if not port:
        return False
    conn = http.client.HTTPConnection(ip, port, timeout=3.0)
    try:
        conn.request("GET", f"/ctrl-int/1/{cmd}", headers={"Active-Remote": who["remote"]})
        resp = conn.getresponse()
        resp.read()
        if resp.status >= 400:
            with _LOCK:
                _PORTS.pop((ip, dacp_id), None)
        return resp.status < 400
    except OSError:
        with _LOCK:
            _PORTS.pop((ip, dacp_id), None)
        return False
    finally:
        conn.close()
