"""mDNS responder for _airplay._tcp and _raop._tcp on 224.0.0.251:5353.

Ported from TwinDesk shared/airplay/advertise.js (originally from UxPlay lib/dnssd.c).
"""
import socket
import struct
import threading
import time

GROUP = "224.0.0.251"
PORT = 5353
T_A = 1
T_PTR = 12
T_TXT = 16
T_SRV = 33
T_ANY = 255


def _local_ipv4s(primary_ip: str = "") -> list[str]:
    ips: list[str] = []
    if primary_ip and primary_ip != "127.0.0.1":
        ips.append(primary_ip)
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            ip = info[4][0]
            if not ip or ip.startswith("127.") or ip.startswith("169.254."):
                continue
            if ip not in ips:
                ips.append(ip)
    except OSError:
        pass
    return ips


def encode_name(name) -> bytes:
    parts = name if isinstance(name, (list, tuple)) else str(name).split(".")
    out = bytearray()
    for p in parts:
        if not p:
            continue
        b = str(p).encode("utf-8")[:63]
        out.append(len(b))
        out.extend(b)
    out.append(0)
    return bytes(out)


def txt_data(obj: dict) -> bytes:
    out = bytearray()
    for k, v in obj.items():
        b = f"{k}={v}".encode("utf-8")[:255]
        out.append(len(b))
        out.extend(b)
    return bytes(out)


def _rr(labels, rtype: int, ttl: int, data: bytes, flush: bool) -> bytes:
    cls = 0x8001 if flush else 0x0001
    return encode_name(labels) + struct.pack(">HHIH", rtype, cls, ttl, len(data)) + data


def read_questions(buf: bytes) -> list[dict]:
    if len(buf) < 12 or (struct.unpack_from(">H", buf, 2)[0] & 0x8000):
        return []
    qd = struct.unpack_from(">H", buf, 4)[0]
    out = []
    i = 12

    def read_name(at: int):
        labels = []
        nxt = -1
        for _ in range(64):
            if at >= len(buf):
                return None
            l = buf[at]
            if l == 0:
                if nxt < 0:
                    nxt = at + 1
                break
            if (l & 0xC0) == 0xC0:
                if at + 1 >= len(buf):
                    return None
                if nxt < 0:
                    nxt = at + 2
                at = ((l & 0x3F) << 8) | buf[at + 1]
                continue
            if at + 1 + l > len(buf):
                return None
            labels.append(buf[at + 1:at + 1 + l].decode("utf-8", "replace"))
            at += 1 + l
        return ".".join(labels).lower(), nxt

    for _ in range(qd):
        if i >= len(buf):
            break
        n = read_name(i)
        if not n or n[1] + 4 > len(buf):
            break
        qtype, qcls = struct.unpack_from(">HH", buf, n[1])
        out.append({"name": n[0], "type": qtype, "qu": bool(qcls & 0x8000)})
        i = n[1] + 4
    return out


class Advertiser:
    def __init__(self, *, name: str, host: str, port: int, airplay_txt: dict, raop_txt: dict, raop_name: str, primary_ip: str = "", log=None):
        self.name = name
        self.host = host
        self.port = port
        self.airplay_txt = airplay_txt
        self.raop_txt = raop_txt
        self.raop_name = raop_name
        self.primary_ip = primary_ip
        self._log = log or (lambda _s: None)
        self.sock: socket.socket | None = None
        self._joined: set[str] = set()
        self._last_ips = ""
        self._stop = threading.Event()
        self._thread: threading.Thread | None = None
        self._poll_thread: threading.Thread | None = None

    def _services(self):
        return [
            {"inst": [self.name, "_airplay", "_tcp", "local"], "type": ["_airplay", "_tcp", "local"], "txt": self.airplay_txt},
            {"inst": [self.raop_name, "_raop", "_tcp", "local"], "type": ["_raop", "_tcp", "local"], "txt": self.raop_txt},
        ]

    def _records(self, ip: str, ttl: int = 4500) -> dict:
        host = [self.host, "local"]
        srv_data = struct.pack(">HHH", 0, 0, self.port) + encode_name(host)
        svcs = []
        for s in self._services():
            svcs.append({
                "key": ".".join(s["type"]).lower(),
                "inst": ".".join(s["inst"]).lower(),
                "ptr": _rr(s["type"], T_PTR, ttl, encode_name(s["inst"]), False),
                "srv": _rr(s["inst"], T_SRV, 120 if ttl > 0 else 0, srv_data, True),
                "txt": _rr(s["inst"], T_TXT, ttl, txt_data(s["txt"]), True),
                "meta": _rr(["_services", "_dns-sd", "_udp", "local"], T_PTR, ttl, encode_name(s["type"]), False),
            })
        a = _rr(host, T_A, 120 if ttl > 0 else 0, socket.inet_aton(ip), True)
        return {"svcs": svcs, "a": a, "host": ".".join(host).lower()}

    @staticmethod
    def _packet(answers: list[bytes], extra: list[bytes] | None = None, qid: int = 0) -> bytes:
        extra = extra or []
        hdr = struct.pack(">HHHHHH", qid, 0x8400, 0, len(answers), 0, len(extra))
        return hdr + b"".join(answers) + b"".join(extra)

    def start(self) -> None:
        if self.sock is not None:
            return
        self._stop.clear()
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
        s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
        if hasattr(socket, "SO_REUSEPORT"):
            try:
                s.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEPORT, 1)
            except OSError:
                pass
        s.bind(("", PORT))
        try:
            s.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_TTL, 255)
            s.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_LOOP, 1)
        except OSError:
            pass
        s.settimeout(0.5)
        self.sock = s
        self._join()
        self._announce()
        self._thread = threading.Thread(target=self._recv_loop, name="airplay-mdns", daemon=True)
        self._thread.start()
        self._poll_thread = threading.Thread(target=self._poll_loop, name="airplay-mdns-poll", daemon=True)
        self._poll_thread.start()

    def _recv_loop(self) -> None:
        while not self._stop.is_set() and self.sock is not None:
            try:
                buf, rinfo = self.sock.recvfrom(4096)
                self._query(buf, rinfo)
            except socket.timeout:
                continue
            except OSError:
                break

    def _poll_loop(self) -> None:
        while not self._stop.wait(5.0):
            if self.sock is None:
                break
            now = ",".join(_local_ipv4s(self.primary_ip))
            if now != self._last_ips:
                self._join()
                self._announce()

    def stop(self, goodbye: bool = True) -> None:
        self._stop.set()
        s = self.sock
        self.sock = None
        self._joined.clear()
        if s is None:
            return
        if goodbye:
            for ip in _local_ipv4s(self.primary_ip):
                try:
                    r = self._records(ip, ttl=0)
                    msg = self._packet([x for sv in r["svcs"] for x in (sv["ptr"], sv["srv"], sv["txt"])])
                    s.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, socket.inet_aton(ip))
                    s.sendto(msg, (GROUP, PORT))
                except OSError:
                    pass
        try:
            s.close()
        except OSError:
            pass

    def _join(self) -> None:
        if self.sock is None:
            return
        for ip in _local_ipv4s(self.primary_ip):
            if ip in self._joined:
                continue
            try:
                mreq = socket.inet_aton(GROUP) + socket.inet_aton(ip)
                self.sock.setsockopt(socket.IPPROTO_IP, socket.IP_ADD_MEMBERSHIP, mreq)
                self._joined.add(ip)
            except OSError:
                pass

    def _send(self, buf: bytes, iface_ip: str | None, to: tuple[str, int] | None = None) -> None:
        s = self.sock
        if s is None:
            return
        try:
            if iface_ip and (to is None or to[0] == GROUP):
                s.setsockopt(socket.IPPROTO_IP, socket.IP_MULTICAST_IF, socket.inet_aton(iface_ip))
            addr = to if to is not None else (GROUP, PORT)
            s.sendto(buf, addr)
        except OSError:
            pass

    def _announce(self) -> None:
        ifs = _local_ipv4s(self.primary_ip)
        self._last_ips = ",".join(ifs)

        def once():
            for ip in _local_ipv4s(self.primary_ip):
                r = self._records(ip)
                ans = [x for sv in r["svcs"] for x in (sv["ptr"], sv["srv"], sv["txt"])] + [r["a"]]
                self._send(self._packet(ans), ip)

        once()
        threading.Timer(1.0, lambda: None if self._stop.is_set() else once()).start()

    def _query(self, buf: bytes, rinfo: tuple[str, int]) -> None:
        try:
            qs = read_questions(buf)
        except Exception:
            return
        if not qs:
            return
        ifs = _local_ipv4s(self.primary_ip)
        if not ifs:
            return
        # Prefer the interface sharing the /24 prefix (or primary_ip)
        near = ifs[0]
        src_parts = rinfo[0].split(".")[:3]
        for ip in ifs:
            if ip.split(".")[:3] == src_parts:
                near = ip
                break
        r = self._records(near)
        answers: list[bytes] = []
        extra: list[bytes] = []
        qu = False
        for q in qs:
            qname = q["name"]
            qtype = q["type"]
            any_t = qtype == T_ANY
            hit = False
            for s in r["svcs"]:
                if qname == s["key"] and (qtype == T_PTR or any_t):
                    answers.append(s["ptr"])
                    for x in (s["srv"], s["txt"], r["a"]):
                        if x not in extra:
                            extra.append(x)
                    hit = True
                if qname == s["inst"]:
                    if qtype == T_SRV or any_t:
                        answers.append(s["srv"])
                        if r["a"] not in extra:
                            extra.append(r["a"])
                        hit = True
                    if qtype == T_TXT or any_t:
                        answers.append(s["txt"])
                        hit = True
                if qname == "_services._dns-sd._udp.local" and (qtype == T_PTR or any_t):
                    answers.append(s["meta"])
                    hit = True
            if qname == r["host"] and (qtype == T_A or any_t):
                answers.append(r["a"])
                hit = True
            if hit and q["qu"]:
                qu = True
        if not answers:
            return
        more = [x for x in extra if x not in answers]
        if rinfo[1] != PORT:
            qid = struct.unpack_from(">H", buf, 0)[0]
            self._send(self._packet(answers, more, qid), None, rinfo)
            return
        msg = self._packet(answers, more)
        if qu:
            self._send(msg, None, (rinfo[0], PORT))
        self._send(msg, near)
