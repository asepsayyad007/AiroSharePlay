"""Local HTTP + RFC 6455 WebSocket server on 127.0.0.1 for the AirPlay browser viewer."""
import base64
import hashlib
import json
import os
import queue
import socket
import struct
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

_WS_MAGIC = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

_MIME = {
    ".html": "text/html; charset=utf-8",
    ".js": "application/javascript; charset=utf-8",
}


def _ws_frame(opcode: int, payload: bytes) -> bytes:
    n = len(payload)
    if n < 126:
        hdr = bytes([0x80 | opcode, n])
    elif n < 65536:
        hdr = struct.pack(">BBH", 0x80 | opcode, 126, n)
    else:
        hdr = struct.pack(">BBQ", 0x80 | opcode, 127, n)
    return hdr + payload


def _read_ws_frame(sock: socket.socket):
    hdr = _recv_exact(sock, 2)
    if not hdr:
        return None
    b0, b1 = hdr[0], hdr[1]
    opcode = b0 & 0x0F
    masked = bool(b1 & 0x80)
    length = b1 & 0x7F
    if length == 126:
        ext = _recv_exact(sock, 2)
        if not ext:
            return None
        length = struct.unpack(">H", ext)[0]
    elif length == 127:
        ext = _recv_exact(sock, 8)
        if not ext:
            return None
        length = struct.unpack(">Q", ext)[0]
    if length > 65536:
        return None
    mask = _recv_exact(sock, 4) if masked else b""
    if masked and not mask:
        return None
    data = _recv_exact(sock, length) if length else b""
    if data is None:
        return None
    if masked:
        data = bytes(data[i] ^ mask[i & 3] for i in range(length))
    return opcode, data


def _recv_exact(sock: socket.socket, n: int) -> bytes | None:
    out = bytearray()
    while len(out) < n:
        try:
            chunk = sock.recv(n - len(out))
        except OSError:
            return None
        if not chunk:
            return None
        out.extend(chunk)
    return bytes(out)


class _WsClient:
    def __init__(self, sock: socket.socket):
        self.sock = sock
        self.closed = False
        self._q: queue.SimpleQueue[bytes | None] = queue.SimpleQueue()
        self._tx = threading.Thread(target=self._write_loop, name="airplay-ws-tx", daemon=True)
        self._tx.start()

    def _write_loop(self) -> None:
        q_get = self._q.get
        q_get_nowait = self._q.get_nowait
        sock = self.sock
        try:
            while not self.closed:
                first = q_get()
                if first is None or self.closed:
                    break
                # Coalesce any immediately queued frames into one sendall call
                try:
                    second = q_get_nowait()
                except queue.Empty:
                    sock.sendall(first)
                    continue
                if second is None:
                    sock.sendall(first)
                    break
                chunks = [first, second]
                while len(chunks) < 32:
                    try:
                        nxt = q_get_nowait()
                    except queue.Empty:
                        break
                    if nxt is None:
                        sock.sendall(b"".join(chunks))
                        return
                    chunks.append(nxt)
                sock.sendall(b"".join(chunks))
        except OSError:
            pass
        finally:
            self.close()

    def send_raw(self, frame: bytes) -> bool:
        if self.closed:
            return False
        self._q.put(frame)
        return True

    def close(self) -> None:
        if self.closed:
            return
        self.closed = True
        try:
            self._q.put(None)
        except Exception:
            pass
        try:
            self.sock.close()
        except OSError:
            pass


class ViewerServer:
    def __init__(self, static_dir: str, want_port: int = 47871, on_control=None, log=None):
        self.static_dir = static_dir
        self.want_port = want_port
        self.on_control = on_control or (lambda _m: None)
        self._log = log or (lambda _s: None)
        self.port = 0
        self._httpd: ThreadingHTTPServer | None = None
        self._clients: set[_WsClient] = set()
        self._clients_lock = threading.Lock()
        self._tx_lock = threading.Lock()
        self._last_mode: dict | None = None
        self._last_mute: dict | None = None
        self._last_config: dict | None = None
        self._gop_frames: list[bytes] = []

    def start(self) -> int:
        if self._httpd is not None:
            return self.port
        srv_ref = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, format, *args):
                pass

            def do_GET(self):
                path = self.path.split("?", 1)[0]
                if path == "/ws":
                    self._handle_ws()
                    return
                if path == "/":
                    path = "/viewer.html"
                name = path.lstrip("/")
                if name not in ("viewer.html", "viewer-renderer.js", "alac.js"):
                    self.send_response(404)
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                fpath = os.path.join(srv_ref.static_dir, name)
                try:
                    with open(fpath, "rb") as f:
                        data = f.read()
                except OSError:
                    self.send_response(404)
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                ext = os.path.splitext(name)[1]
                self.send_response(200)
                self.send_header("Content-Type", _MIME.get(ext, "application/octet-stream"))
                self.send_header("Content-Length", str(len(data)))
                self.send_header("Cache-Control", "no-store")
                self.end_headers()
                self.wfile.write(data)

            def do_POST(self):
                if self.path.split("?", 1)[0] == "/stop":
                    srv_ref.on_control({"t": "stop"})
                    self.send_response(204)
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                self.send_response(404)
                self.send_header("Content-Length", "0")
                self.end_headers()

            def _handle_ws(self):
                key = self.headers.get("Sec-WebSocket-Key")
                if not key:
                    self.send_response(400)
                    self.send_header("Content-Length", "0")
                    self.end_headers()
                    return
                accept = base64.b64encode(hashlib.sha1((key.strip() + _WS_MAGIC).encode("ascii")).digest()).decode("ascii")
                self.send_response(101, "Switching Protocols")
                self.send_header("Upgrade", "websocket")
                self.send_header("Connection", "Upgrade")
                self.send_header("Sec-WebSocket-Accept", accept)
                self.end_headers()

                sock = self.connection
                try:
                    sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
                    sock.setsockopt(socket.SOL_SOCKET, socket.SO_SNDBUF, 1048576)
                except OSError:
                    pass
                sock.settimeout(None)
                client = _WsClient(sock)
                srv_ref._add_client(client)
                try:
                    while not client.closed:
                        res = _read_ws_frame(sock)
                        if res is None:
                            break
                        op, data = res
                        if op == 0x8:
                            break
                        if op == 0x9:
                            client.send_raw(_ws_frame(0xA, data))
                        elif op == 0x1:
                            try:
                                msg = json.loads(data.decode("utf-8"))
                                srv_ref.on_control(msg)
                            except Exception:
                                pass
                finally:
                    srv_ref._remove_client(client)

        class _ReuseServer(ThreadingHTTPServer):
            allow_reuse_address = not hasattr(socket, "SO_EXCLUSIVEADDRUSE")
            daemon_threads = True

            def server_bind(self):
                if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                    self.socket.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                super().server_bind()

        try:
            httpd = _ReuseServer(("127.0.0.1", self.want_port), Handler)
        except OSError:
            httpd = _ReuseServer(("127.0.0.1", 0), Handler)
        self._httpd = httpd
        self.port = httpd.server_address[1]
        threading.Thread(target=httpd.serve_forever, name="airplay-viewer-http", daemon=True).start()
        return self.port

    def url(self) -> str:
        return f"http://127.0.0.1:{self.port}/viewer.html"

    def has_clients(self) -> bool:
        with self._clients_lock:
            return any(not c.closed for c in self._clients)

    def _add_client(self, client: _WsClient) -> None:
        self._log("airplay: viewer client connected")
        with self._tx_lock:
            init = [m for m in (self._last_mode, self._last_mute, self._last_config) if m is not None]
            gop = list(self._gop_frames) if self._last_config is not None else []
            for msg in init:
                if not client.send_raw(_ws_frame(0x1, json.dumps(msg, ensure_ascii=False).encode("utf-8"))):
                    return
            for frame in gop:
                if not client.send_raw(frame):
                    return
            with self._clients_lock:
                self._clients.add(client)

    def _remove_client(self, client: _WsClient) -> None:
        client.close()
        with self._clients_lock:
            self._clients.discard(client)

    def _broadcast_raw(self, frame: bytes) -> None:
        with self._clients_lock:
            clients = list(self._clients)
        dead = []
        for c in clients:
            if not c.send_raw(frame):
                dead.append(c)
        if dead:
            with self._clients_lock:
                for c in dead:
                    self._clients.discard(c)

    def send_json(self, obj: dict) -> None:
        t = obj.get("t")
        wire = _ws_frame(0x1, json.dumps(obj, ensure_ascii=False).encode("utf-8"))
        with self._tx_lock:
            if t == "mode":
                self._last_mode = obj
                self._last_config = None
                self._gop_frames.clear()
            elif t == "mute":
                self._last_mute = obj
            elif t == "config":
                self._last_config = obj
                self._gop_frames.clear()
            elif t == "end":
                self._last_mode = None
                self._last_config = None
                self._gop_frames.clear()
            self._broadcast_raw(wire)

    def send_video_frame(self, key: bool, data: bytes) -> None:
        n = 2 + len(data)
        if n < 126:
            hdr = bytes((0x82, n, 0x02, 1 if key else 0))
        elif n < 65536:
            hdr = struct.pack(">BBHBB", 0x82, 126, n, 0x02, 1 if key else 0)
        else:
            hdr = struct.pack(">BBQBB", 0x82, 127, n, 0x02, 1 if key else 0)
        frame = hdr + data
        with self._tx_lock:
            if key:
                self._gop_frames = [frame]
            elif self._gop_frames and len(self._gop_frames) < 120:
                self._gop_frames.append(frame)
            self._broadcast_raw(frame)

    def send_audio(self, ct: int, spf: int, seq: int, data: bytes) -> None:
        pkt = struct.pack(">BBHH", 0x03, ct & 0xFF, spf & 0xFFFF, seq & 0xFFFF) + data
        with self._tx_lock:
            self._broadcast_raw(_ws_frame(0x2, pkt))

    def stop(self) -> None:
        with self._clients_lock:
            clients = list(self._clients)
            self._clients.clear()
        for c in clients:
            c.close()
        if self._httpd is not None:
            try:
                self._httpd.shutdown()
                self._httpd.server_close()
            except Exception:
                pass
            self._httpd = None
