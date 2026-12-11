"""Pure-Python AirPlay screen-mirroring & audio receiver (RTSP + mirror H.264 + audio RTP).

Ported from TwinDesk shared/airplay/receiver.js and pairing.js (originally adapted from UxPlay).
"""
import hashlib
import json
import os
import re
import socket
import struct
import threading
import time
import uuid

import bplist
from advertise import Advertiser, txt_data
from aes import Aes128Ctr, Aes128CbcDecryptor, aes128_cbc_decrypt_nopad
from ed_x25519 import (
    ed25519_keygen,
    ed25519_sign,
    ed25519_verify,
    x25519,
    x25519_keygen,
)
from playfair import FairPlay

SOURCE_VERSION = "220.68"
MODEL = "AppleTV3,2"
FEATURES_LO = 0x527FFEE6
FEATURES_HI = 0x0
FEATURES = f"0x{FEATURES_LO:X},0x{FEATURES_HI:X}"
MAX_BODY = 1 << 20
DISPLAY_UUID = "e0ff8a27-6738-3d56-8a16-cc53aacee925"


def _sha512(*parts: bytes) -> bytes:
    h = hashlib.sha512()
    for p in parts:
        h.update(p)
    return h.digest()


def _u64(v) -> str:
    if isinstance(v, int):
        return str(v & 0xFFFFFFFFFFFFFFFF)
    return "0"


def _ntp_now() -> bytes:
    t = time.time()
    sec = int(t) + 2208988800
    frac = int((t % 1.0) * (1 << 32)) & 0xFFFFFFFF
    return struct.pack(">II", sec, frac)


def has_idr(buf: bytes) -> bool:
    i = 0
    n_total = len(buf)
    while i + 4 < n_total:
        nal_len = struct.unpack_from(">I", buf, i)[0]
        if not nal_len or i + 4 + nal_len > n_total:
            break
        if (buf[i + 4] & 0x1F) == 5:
            return True
        i += 4 + nal_len
    return False


def dmap_meta(buf: bytes) -> dict:
    out = {"title": "", "artist": "", "album": ""}

    def walk(b: bytes, depth: int):
        i = 0
        while i + 8 <= len(b):
            tag = b[i:i + 4].decode("latin1")
            n = struct.unpack_from(">I", b, i + 4)[0]
            v = b[i + 8:i + 8 + n]
            if tag == "mlit" and depth < 4:
                walk(v, depth + 1)
            elif tag == "minm":
                out["title"] = v.decode("utf-8", "replace")[:200]
            elif tag == "asar":
                out["artist"] = v.decode("utf-8", "replace")[:200]
            elif tag == "asal":
                out["album"] = v.decode("utf-8", "replace")[:200]
            i += 8 + n

    try:
        walk(buf, 0)
    except Exception:
        pass
    return out


def load_identity(file_path: str) -> dict:
    saved = None
    try:
        with open(file_path, "r", encoding="utf-8") as f:
            saved = json.load(f)
    except Exception:
        pass
    if (
        not isinstance(saved, dict)
        or not isinstance(saved.get("seed"), str)
        or len(saved.get("seed", "")) != 64
        or not re.match(r"^([0-9A-F]{2}:){5}[0-9A-F]{2}$", saved.get("id", ""))
    ):
        seed, pk = ed25519_keygen()
        mac = bytearray(os.urandom(6))
        mac[0] = (mac[0] & 0xFC) | 0x02
        dev_id = ":".join(f"{b:02X}" for b in mac)
        saved = {"seed": seed.hex(), "pk": pk.hex(), "id": dev_id, "pi": str(uuid.uuid4())}
        try:
            os.makedirs(os.path.dirname(file_path), exist_ok=True)
            with open(file_path, "w", encoding="utf-8") as f:
                json.dump(saved, f)
        except OSError:
            pass
    seed = bytes.fromhex(saved["seed"])
    pk = bytes.fromhex(saved["pk"]) if isinstance(saved.get("pk"), str) else ed25519_keygen()[1]
    return {"seed": seed, "pk": pk, "id": saved["id"], "pi": saved.get("pi") or str(uuid.uuid4())}


class Pairing:
    def __init__(self, identity: dict):
        self.me = identity
        self.secret: bytes | None = None
        self.pending: dict | None = None

    def setup(self, _body: bytes) -> bytes:
        return self.me["pk"]

    def verify(self, body: bytes) -> bytes | None:
        if not isinstance(body, (bytes, bytearray)) or len(body) < 4:
            return None
        if body[0] == 1:
            if len(body) < 68:
                return None
            their_ecdh = bytes(body[4:36])
            their_ed = bytes(body[36:68])
            my_sk, our_ecdh = x25519_keygen()
            secret = x25519(my_sk, their_ecdh)
            key = _sha512(b"Pair-Verify-AES-Key", secret)[:16]
            iv = _sha512(b"Pair-Verify-AES-IV", secret)[:16]
            sig = ed25519_sign(self.me["seed"], self.me["pk"], our_ecdh + their_ecdh)
            ctr = Aes128Ctr(key, iv)
            enc = ctr.update(sig)
            self.pending = {
                "their_ecdh": their_ecdh,
                "their_ed": their_ed,
                "our_ecdh": our_ecdh,
                "secret": secret,
                "ctr": ctr,
            }
            return our_ecdh + enc
        p = self.pending
        if p is None or len(body) < 68:
            return None
        self.pending = None
        sig = p["ctr"].update(bytes(body[4:68]))
        if not ed25519_verify(p["their_ed"], p["their_ecdh"] + p["our_ecdh"], sig):
            return None
        self.secret = p["secret"]
        return b""


def _set_exclusive(sock: socket.socket) -> None:
    if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
    else:
        sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)


def _bind_port(sock: socket.socket, port_candidates: list[int] | None) -> int:
    if not port_candidates:
        sock.bind(("", 0))
        return sock.getsockname()[1]
    for p in port_candidates:
        try:
            sock.bind(("", p))
            return p
        except OSError:
            continue
    sock.bind(("", 0))
    return sock.getsockname()[1]


class Session:
    def __init__(self, rx: "AirPlayReceiver", sock: socket.socket):
        self.rx = rx
        self.sock = sock
        try:
            peer = sock.getpeername()[0]
        except OSError:
            peer = ""
        self.ip = peer.replace("::ffff:", "")
        self.id = os.urandom(6).hex()
        self.pairing = Pairing(rx.identity)
        self.fp = FairPlay()
        self.key: bytes | None = None
        self.iv: bytes | None = None
        self.info: dict | None = None
        self.dacp: dict | None = None
        self.closed = False
        self._send_lock = threading.Lock()

        self._mirror_srv: socket.socket | None = None
        self._mirror_conn: socket.socket | None = None
        self._audio_data: socket.socket | None = None
        self._audio_ctrl: socket.socket | None = None
        self._timing_sock: socket.socket | None = None
        self._timing_stop = threading.Event()
        self._stop = threading.Event()

        threading.Thread(target=self._read_loop, name=f"airplay-rtsp-{self.id}", daemon=True).start()

    def _read_loop(self) -> None:
        buf = bytearray()
        try:
            self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        except OSError:
            pass
        self.sock.settimeout(0.5)
        try:
            while not self._stop.is_set() and not self.closed:
                try:
                    chunk = self.sock.recv(65536)
                except socket.timeout:
                    continue
                except OSError:
                    break
                if not chunk:
                    break
                buf.extend(chunk)
                while True:
                    idx = buf.find(b"\r\n\r\n")
                    if idx < 0:
                        if len(buf) > 16384:
                            return
                        break
                    head_bytes = bytes(buf[:idx])
                    lines = head_bytes.decode("latin1").split("\r\n")
                    parts = lines[0].split(" ")
                    method = parts[0] if len(parts) > 0 else ""
                    uri = parts[1] if len(parts) > 1 else ""
                    proto = parts[2] if len(parts) > 2 else "RTSP/1.0"
                    headers = {}
                    for l in lines[1:]:
                        c = l.find(":")
                        if c > 0:
                            headers[l[:c].strip().lower()] = l[c + 1:].strip()
                    try:
                        length = int(headers.get("content-length", "0") or "0")
                    except ValueError:
                        return
                    if not (0 <= length <= MAX_BODY):
                        return
                    if len(buf) < idx + 4 + length:
                        break
                    body = bytes(buf[idx + 4:idx + 4 + length])
                    del buf[:idx + 4 + length]
                    if method != "POST" or "/feedback" not in uri:
                        self.rx._trace(f"{self.ip} {method} {uri} ({length} bytes)")
                    req = {"method": method, "uri": uri, "proto": proto, "headers": headers, "body": body}
                    try:
                        self._request(req)
                    except Exception as e:
                        self.rx._log(f"[airplay] {method} {uri}: {e}")
                        self._reply(req, 500)
        finally:
            self.close()

    def _reply(self, req: dict, status: int = 200, body: bytes | None = None, ctype: str = "", extra: dict | None = None) -> None:
        if self.closed:
            return
        text = {
            200: "OK",
            400: "Bad Request",
            404: "Not Found",
            453: "Not Enough Bandwidth",
            470: "Connection Authorization Required",
            500: "Internal Server Error",
        }.get(status, "Error")
        proto = req.get("proto") or "RTSP/1.0"
        proto_str = proto if proto.startswith("HTTP") else "RTSP/1.0"
        h = [f"{proto_str} {status} {text}", f"Server: AirTunes/{SOURCE_VERSION}"]
        cseq = (req.get("headers") or {}).get("cseq")
        if cseq:
            h.append(f"CSeq: {cseq}")
        if extra:
            for k, v in extra.items():
                h.append(f"{k}: {v}")
        b = body or b""
        if ctype:
            h.append(f"Content-Type: {ctype}")
        h.append(f"Content-Length: {len(b)}")
        pkt = ("\r\n".join(h) + "\r\n\r\n").encode("latin1") + b
        with self._send_lock:
            try:
                self.sock.sendall(pkt)
            except OSError:
                pass

    def _plist(self, req: dict, obj: dict) -> None:
        self._reply(req, 200, bplist.build(obj), "application/x-apple-binary-plist")

    def _request(self, req: dict) -> None:
        method = req["method"]
        uri = req["uri"]
        body = req["body"]
        headers = req["headers"]
        p = re.sub(r"^rtsp://[^/]*", "", uri).split("?")[0]

        if method == "GET" and p == "/info":
            return self._info(req)
        if method == "POST" and p == "/pair-setup":
            return self._reply(req, 200, self.pairing.setup(body), "application/octet-stream")
        if method == "POST" and p == "/pair-verify":
            r = self.pairing.verify(body)
            if r is None:
                self.rx._log(f"[airplay] pair-verify refused from {self.ip}")
                return self._reply(req, 470)
            return self._reply(req, 200, r, "application/octet-stream")
        if method == "POST" and p == "/fp-setup":
            r = self.fp.setup(body)
            if r is None:
                mode = body[14] if len(body) > 14 else -1
                self.rx._log(f"[airplay] fp-setup refused from {self.ip} ({len(body)} bytes, mode {mode})")
                return self._reply(req, 400)
            return self._reply(req, 200, r, "application/octet-stream")
        if method == "OPTIONS":
            return self._reply(
                req,
                200,
                None,
                "",
                {"Public": "SETUP, RECORD, PAUSE, FLUSH, TEARDOWN, OPTIONS, GET_PARAMETER, SET_PARAMETER, ANNOUNCE"},
            )
        if method == "SETUP":
            return self._setup(req)
        if method == "RECORD":
            return self._reply(req, 200, None, "", {"Audio-Latency": "11025", "Audio-Jack-Status": "connected; type=analog"})
        if method == "GET_PARAMETER":
            want = body.decode("utf-8", "replace")
            return self._reply(req, 200, b"volume: 0.000000\r\n" if "volume" in want else b"", "text/parameters")
        if headers.get("dacp-id") and headers.get("active-remote"):
            self.dacp = {"id": headers["dacp-id"], "remote": headers["active-remote"], "ip": self.ip}
        if method == "SET_PARAMETER":
            ctype = headers.get("content-type", "").lower()
            if ctype.startswith("image/"):
                self.rx._emit("art", {"data": body, "type": ctype} if body else None)
            elif "dmap" in ctype:
                self.rx._emit("meta", dmap_meta(body))
            else:
                text = body.decode("utf-8", "replace")
                m_vol = re.search(r"volume:\s*(-?[\d.]+)", text)
                if m_vol:
                    self.rx._emit("volume", float(m_vol.group(1)))
                m_pr = re.search(r"progress:\s*(\d+)/(\d+)/(\d+)", text)
                if m_pr:
                    a, b_val, c_val = int(m_pr.group(1)), int(m_pr.group(2)), int(m_pr.group(3))
                    pos = ((b_val - a) & 0xFFFFFFFF) / 44100.0
                    dur = ((c_val - a) & 0xFFFFFFFF) / 44100.0
                    self.rx._emit("progress", {"position": pos, "duration": dur})
            return self._reply(req, 200)
        if method == "FLUSH":
            self.rx._emit("flush", None)
            return self._reply(req, 200)
        if method == "ANNOUNCE":
            return self._reply(req, 200)
        if method == "TEARDOWN":
            return self._teardown(req)
        if method == "POST" and p in ("/feedback", "/command", "/audioMode"):
            return self._reply(req, 200)
        self.rx._log(f"[airplay] not handled: {method} {uri}")
        return self._reply(req, 404)

    def _info(self, req: dict) -> None:
        rx = self.rx
        ctype = req["headers"].get("content-type", "")
        if "x-apple-binary-plist" in ctype:
            q = None
            try:
                q = bplist.parse(req["body"]) if req["body"] else None
            except Exception:
                pass
            qual = q.get("qualifier") if isinstance(q, dict) else None
            want = qual[0] if isinstance(qual, list) and qual else ""
            if want == "txtAirPlay":
                return self._plist(req, {"txtAirPlay": txt_data(rx.airplay_txt())})
            if want == "txtRAOP":
                return self._plist(req, {"txtRAOP": txt_data(rx.raop_txt())})
            return self._plist(req, {})
        d = rx.display
        fmt = lambda tp: {"type": tp, "audioInputFormats": 0x3FFFFFC, "audioOutputFormats": 0x3FFFFFC}
        lat = lambda tp: {"type": tp, "audioType": "default", "inputLatencyMicros": 0, "outputLatencyMicros": 0}
        self._plist(
            req,
            {
                "deviceID": rx.identity["id"],
                "macAddress": rx.identity["id"],
                "features": FEATURES_HI * (2**32) + FEATURES_LO,
                "name": rx.name,
                "model": MODEL,
                "pi": rx.identity["pi"],
                "pk": rx.identity["pk"],
                "sourceVersion": SOURCE_VERSION,
                "statusFlags": 68,
                "vv": 2,
                "initialVolume": bplist.Real(0),
                "keepAliveLowPower": True,
                "keepAliveSendStatsAsBody": True,
                "audioFormats": [fmt(100), fmt(101)],
                "audioLatencies": [lat(100), lat(101)],
                "displays": [
                    {
                        "uuid": DISPLAY_UUID,
                        "widthPhysical": 0,
                        "heightPhysical": 0,
                        "width": d["width"],
                        "height": d["height"],
                        "widthPixels": d["width"],
                        "heightPixels": d["height"],
                        "rotation": False,
                        "refreshRate": bplist.Real(1.0 / d["fps"]),
                        "maxFPS": d["fps"],
                    }
                ],
            },
        )

    def _setup(self, req: dict) -> None:
        s = bplist.parse(req["body"])
        out: dict = {}
        if isinstance(s.get("ekey"), bytes) and isinstance(s.get("eiv"), bytes):
            mirroring = s.get("isScreenMirroringSession") is True
            if not mirroring and not self.rx.allow_music:
                self.rx._log(f"[airplay] music from {self.ip} refused (turned off)")
                return self._reply(req, 453)
            key = self.fp.decrypt(s["ekey"])
            if self.pairing.secret:
                key = _sha512(key, self.pairing.secret)[:16]
            dev_name = str(s.get("name") or "iPhone")[:80]
            dev_model = str(s.get("model") or "")[:40]
            self.rx._log(f"[airplay] {dev_name} ({dev_model or '?'}, {self.ip}) starts {'mirroring' if mirroring else 'audio'}{' (paired)' if self.pairing.secret else ''}")
            self.key = key
            self.iv = s["eiv"][:16]
            self.info = {
                "id": self.id,
                "name": dev_name,
                "model": dev_model,
                "ip": self.ip,
                "since": int(time.time() * 1000),
                "mirroring": mirroring,
            }
            self.rx._claim(self)
            out["eventPort"] = 0
            out["timingPort"] = self._start_timing(int(s.get("timingPort") or 0))
        if isinstance(s.get("streams"), list):
            if not self.key:
                return self._reply(req, 400)
            out["streams"] = []
            for st in s["streams"]:
                if st.get("type") == 110:
                    out["streams"].append({"type": 110, "dataPort": self._start_mirror(_u64(st.get("streamConnectionID")))})
                elif st.get("type") == 96:
                    ap = self._start_audio(int(st.get("ct") or 0), int(st.get("spf") or 0))
                    out["streams"].append({"type": 96, **ap})
        self._plist(req, out)

    def _start_timing(self, their_port: int) -> int:
        if self._timing_sock is not None:
            try:
                self._timing_sock.close()
            except OSError:
                pass
        self._timing_stop.clear()
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        port = _bind_port(s, self.rx.port_range)
        self._timing_sock = s

        def loop():
            while not self._timing_stop.is_set() and not self.closed:
                if their_port:
                    pkt = bytearray(32)
                    pkt[0] = 0x80
                    pkt[1] = 0xD2
                    pkt[2] = 0x00
                    pkt[3] = 0x07
                    pkt[24:32] = _ntp_now()
                    try:
                        s.sendto(pkt, (self.ip, their_port))
                    except OSError:
                        pass
                if self._timing_stop.wait(3.0):
                    break

        threading.Thread(target=loop, name=f"airplay-timing-{self.id}", daemon=True).start()
        return port

    def _start_mirror(self, stream_id: str) -> int:
        self._stop_mirror()
        skey = _sha512(f"AirPlayStreamKey{stream_id}".encode("ascii"), self.key)[:16]
        siv = _sha512(f"AirPlayStreamIV{stream_id}".encode("ascii"), self.key)[:16]
        ctr = Aes128Ctr(skey, siv)

        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        _set_exclusive(srv)
        candidates = [p for p in (self.rx.port_range or ()) if p != self.rx.port]
        port = _bind_port(srv, candidates or None)
        srv.listen(2)
        srv.settimeout(0.5)
        self._mirror_srv = srv
        self.rx._log(f"[airplay] mirror listener on TCP port {port}")

        def accept_loop():
            while not self.closed and self._mirror_srv is srv:
                try:
                    c, addr = srv.accept()
                except socket.timeout:
                    continue
                except OSError:
                    break
                if addr[0].replace("::ffff:", "") != self.ip:
                    c.close()
                    continue
                self.rx._log(f"[airplay] mirror stream connected from {addr[0]}:{addr[1]} on port {port}")
                if self._mirror_conn is not None:
                    try:
                        self._mirror_conn.close()
                    except OSError:
                        pass
                self._mirror_conn = c
                try:
                    c.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                    c.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1048576)
                except OSError:
                    pass
                threading.Thread(target=mirror_read, args=(c,), name=f"airplay-mirror-{self.id}", daemon=True).start()

        def mirror_read(c: socket.socket):
            buf = bytearray()
            pos = 0
            logged_first = False
            c.settimeout(0.5)
            try:
                while not self.closed and self._mirror_conn is c:
                    try:
                        d = c.recv(262144)
                    except socket.timeout:
                        continue
                    except OSError:
                        break
                    if not d:
                        break
                    buf.extend(d)
                    avail = len(buf)
                    while avail - pos >= 128:
                        size = struct.unpack_from("<I", buf, pos)[0]
                        if size > (32 << 20):
                            return
                        if avail - pos < 128 + size:
                            break
                        head = bytes(memoryview(buf)[pos:pos + 128])
                        payload = bytes(memoryview(buf)[pos + 128:pos + 128 + size])
                        pos += 128 + size
                        if not logged_first and head[4] == 0:
                            logged_first = True
                            self.rx._log(f"[airplay] first video packet ({size} bytes)")
                        self._packet(head, payload, ctr)
                    if pos >= 65536 or pos == avail:
                        del buf[:pos]
                        pos = 0
            finally:
                try:
                    c.close()
                except OSError:
                    pass

        threading.Thread(target=accept_loop, name=f"airplay-mirror-srv-{self.id}", daemon=True).start()
        return port

    def _packet(self, head: bytes, payload: bytes, ctr: Aes128Ctr) -> None:
        ptype = head[4]
        ts = struct.unpack_from("<Q", head, 8)[0]
        if ptype == 0:
            data = ctr.update(payload)
            self.rx._emit("frame", {"data": data, "key": has_idr(data), "ts": ts})
        elif ptype == 1:
            if len(payload) < 8 or payload[0] != 1:
                return
            codec = f"avc1.{payload[1]:02x}{payload[2]:02x}{payload[3]:02x}"
            w = round(struct.unpack_from("<f", head, 56)[0]) or round(struct.unpack_from("<f", head, 40)[0])
            h = round(struct.unpack_from("<f", head, 60)[0]) or round(struct.unpack_from("<f", head, 44)[0])
            self.rx._log(f"[airplay] video config {codec} {w}x{h}")
            self.rx._emit("config", {"avcC": payload, "codec": codec, "width": w, "height": h})

    def _start_audio(self, ct: int, spf: int) -> dict:
        self._stop_audio()
        data_s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        ctrl_s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        data_port = _bind_port(data_s, self.rx.port_range)
        ctrl_port = _bind_port(ctrl_s, self.rx.port_range)
        data_s.settimeout(0.5)
        ctrl_s.settimeout(0.5)
        self._audio_data = data_s
        self._audio_ctrl = ctrl_s

        cbc = Aes128CbcDecryptor(self.key, self.iv)

        def data_loop():
            while not self.closed and self._audio_data is data_s:
                try:
                    m, rinfo = data_s.recvfrom(8192)
                except socket.timeout:
                    continue
                except OSError:
                    break
                if rinfo[0].replace("::ffff:", "") != self.ip or len(m) <= 12 or (m[1] & 0x7F) != 0x60:
                    continue
                plain = cbc.decrypt(m[12:])
                seq, ts = struct.unpack_from(">HI", m, 2)
                self.rx._emit("audio", {"ct": ct, "spf": spf, "data": plain, "seq": seq, "ts": ts})

        def ctrl_loop():
            while not self.closed and self._audio_ctrl is ctrl_s:
                try:
                    ctrl_s.recvfrom(2048)
                except socket.timeout:
                    continue
                except OSError:
                    break

        threading.Thread(target=data_loop, name=f"airplay-aud-{self.id}", daemon=True).start()
        threading.Thread(target=ctrl_loop, name=f"airplay-audc-{self.id}", daemon=True).start()
        return {"dataPort": data_port, "controlPort": ctrl_port}

    def _teardown(self, req: dict) -> None:
        streams = None
        try:
            streams = bplist.parse(req["body"]).get("streams") if req["body"] else None
        except Exception:
            pass
        self._reply(req, 200)
        if isinstance(streams, list) and streams:
            for st in streams:
                if st.get("type") == 110:
                    self._stop_mirror()
                if st.get("type") == 96:
                    self._stop_audio()
            if self._mirror_srv is None and self._audio_data is None:
                self.rx._release(self)
            return
        self.close()

    def _stop_mirror(self) -> None:
        srv, conn = self._mirror_srv, self._mirror_conn
        self._mirror_srv, self._mirror_conn = None, None
        for s in (srv, conn):
            if s is not None:
                try:
                    s.close()
                except OSError:
                    pass

    def _stop_audio(self) -> None:
        d, c = self._audio_data, self._audio_ctrl
        self._audio_data, self._audio_ctrl = None, None
        for s in (d, c):
            if s is not None:
                try:
                    s.close()
                except OSError:
                    pass

    def close(self) -> None:
        if self.closed:
            return
        self.closed = True
        self._stop.set()
        self._timing_stop.set()
        self._stop_mirror()
        self._stop_audio()
        if self._timing_sock is not None:
            try:
                self._timing_sock.close()
            except OSError:
                pass
            self._timing_sock = None
        try:
            self.sock.shutdown(socket.SHUT_RDWR)
        except OSError:
            pass
        try:
            self.sock.close()
        except OSError:
            pass
        self.rx._release(self)
        self.rx._drop_conn(self)


class AirPlayReceiver:
    def __init__(self, *, name: str, data_dir: str, primary_ip: str = "", display: dict | None = None, port: int = 7000, port_range: list[int] | None = None, allow_music: bool = True, log=None):
        clean_name = re.sub(r"\.local$", "", str(name or socket.gethostname()), flags=re.I)[:60] or "AiroSharePlay"
        self.name = clean_name
        self.data_dir = data_dir
        self.primary_ip = primary_ip
        self.display = {"width": 1920, "height": 1080, "fps": 60, **(display or {})}
        self.want_port = port
        self.port_range = port_range
        self.allow_music = allow_music
        self._log = log or (lambda _s: None)
        self.identity: dict | None = None
        self.server: socket.socket | None = None
        self.adv: Advertiser | None = None
        self.port = 0
        self.error = ""
        self._conns: set[Session] = set()
        self._conn_lock = threading.Lock()
        self.active: Session | None = None
        self._traced = 0
        self._stop_ev = threading.Event()
        self._handlers: dict[str, list] = {}

    def on(self, event: str, fn) -> None:
        self._handlers.setdefault(event, []).append(fn)

    def _emit(self, event: str, payload) -> None:
        for fn in self._handlers.get(event, ()):
            try:
                fn(payload)
            except Exception as e:
                self._log(f"[airplay] handler {event} error: {e}")

    def _trace(self, line: str) -> None:
        self._traced += 1
        if self._traced <= 400:
            self._log(f"[airplay] {line}")

    def airplay_txt(self) -> dict:
        return {
            "deviceid": self.identity["id"],
            "features": FEATURES,
            "pw": "false",
            "flags": "0x4",
            "model": MODEL,
            "pk": self.identity["pk"].hex(),
            "pi": self.identity["pi"],
            "srcvers": SOURCE_VERSION,
            "vv": "2",
        }

    def raop_txt(self) -> dict:
        return {
            "ch": "2",
            "cn": "0,1,2,3",
            "da": "true",
            "et": "0,3,5",
            "vv": "2",
            "ft": FEATURES,
            "am": MODEL,
            "md": "0,1,2",
            "rhd": "5.6.0.0",
            "pw": "false",
            "sr": "44100",
            "ss": "16",
            "sv": "false",
            "tp": "UDP",
            "txtvers": "1",
            "sf": "0x4",
            "vs": SOURCE_VERSION,
            "vn": "65537",
            "pk": self.identity["pk"].hex(),
        }

    def start(self, advertise: bool = True) -> None:
        if self.server is not None:
            return
        self._stop_ev.clear()
        self.identity = load_identity(os.path.join(self.data_dir, "airplay-identity.json"))
        srv = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
        _set_exclusive(srv)
        candidates = [self.want_port] + ([p for p in self.port_range if p != self.want_port] if self.port_range else []) if self.want_port else None
        try:
            self.port = _bind_port(srv, candidates)
            srv.listen(8)
            srv.settimeout(0.5)
        except OSError as e:
            self.error = str(e)
            srv.close()
            self._emit("change", None)
            return
        self.server = srv
        self.error = ""
        if advertise:
            host = f"airoshareplay-ap-{self.identity['id'].replace(':', '')[-6:].lower()}"
            self.adv = Advertiser(
                name=self.name,
                host=host,
                port=self.port,
                airplay_txt=self.airplay_txt(),
                raop_txt=self.raop_txt(),
                raop_name=f"{self.identity['id'].replace(':', '')}@{self.name}",
                primary_ip=self.primary_ip,
                log=self._log,
            )
            self.adv.start()
        self._emit("change", None)
        threading.Thread(target=self._accept_loop, name="airplay-rtsp-srv", daemon=True).start()

    def _accept_loop(self) -> None:
        while not self._stop_ev.is_set() and self.server is not None:
            try:
                sock, _ = self.server.accept()
            except socket.timeout:
                continue
            except OSError:
                break
            sess = Session(self, sock)
            with self._conn_lock:
                self._conns.add(sess)

    def _drop_conn(self, s: Session) -> None:
        with self._conn_lock:
            self._conns.discard(s)

    def _claim(self, s: Session) -> None:
        if self.active is s:
            return
        if self.active is not None:
            self.active.close()
        self.active = s
        self._emit("session", s.info)
        self._emit("change", None)

    def _release(self, s: Session) -> None:
        if self.active is not s:
            return
        self.active = None
        self._emit("end", None)
        self._emit("change", None)

    def end(self) -> None:
        if self.active is not None:
            self.active.close()

    def stop(self) -> None:
        self._stop_ev.set()
        if self.adv is not None:
            self.adv.stop()
            self.adv = None
        with self._conn_lock:
            conns = list(self._conns)
        for c in conns:
            c.close()
        if self.server is not None:
            try:
                self.server.close()
            except OSError:
                pass
            self.server = None
        self.port = 0
        self._emit("change", None)

    def view(self) -> dict:
        return {
            "on": self.server is not None,
            "error": self.error,
            "port": self.port,
            "name": self.name,
            "session": self.active.info if self.active else None,
        }
