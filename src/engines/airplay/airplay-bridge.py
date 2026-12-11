"""Built-in AiroSharePlay AirPlay receiver worker (adapted from TwinDesk).

Speaks JSON lines on stdin/stdout to AiroSharePlay's AirPlayEngine, advertises
_airplay._tcp and _raop._tcp, receives AirPlay Screen Mirroring (H.264 +
AAC-ELD) and Music (ALAC), and serves the local WebSocket viewer hosted inside
AiroSharePlay's native AirPlayWindow.
"""
import argparse
import base64
import json
import os
import sys
import threading

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

from dacp import dacp_send
from receiver import AirPlayReceiver
from viewer_server import ViewerServer

_OUT_LOCK = threading.Lock()


def emit(event: str, **data) -> None:
    with _OUT_LOCK:
        print(json.dumps({"event": event, **data}, ensure_ascii=False), flush=True)


def log(msg: str) -> None:
    print(msg, file=sys.stderr, flush=True)


class AirPlayWorker:
    def __init__(
        self,
        address: str,
        name: str,
        data_dir: str,
        port: int = 7000,
        viewer_port: int = 47871,
        allow_music: bool = True,
        mirror_sound: bool = True,
        auto_open: bool = True,
    ):
        self.address = address
        self.name = name or "AiroSharePlay"
        self.data_dir = data_dir or os.path.dirname(os.path.abspath(__file__))
        self.port = int(port or 7000)
        self.viewer_port = int(viewer_port or 47871)
        self.allow_music = bool(allow_music)
        self.mirror_sound = bool(mirror_sound)
        self.auto_open = bool(auto_open)

        self.rx: AirPlayReceiver | None = None
        self.viewer = ViewerServer(
            static_dir=os.path.dirname(os.path.abspath(__file__)),
            want_port=self.viewer_port,
            on_control=self._on_viewer_control,
            log=log,
        )

    def start(self) -> None:
        vport = self.viewer.start()
        url = f"{self.viewer.url()}?standalone=1"
        log(f"airplay: viewer server listening on {url}")
        emit("airplay_ready", url=url, port=vport)

        self.rx = AirPlayReceiver(
            name=self.name,
            data_dir=self.data_dir,
            primary_ip=self.address,
            port=self.port,
            port_range=list(range(7000, 7011)),
            allow_music=self.allow_music,
            log=log,
        )
        self.rx.on("session", self._on_session)
        self.rx.on("config", self._on_config)
        self.rx.on("frame", self._on_frame)
        self.rx.on("audio", self._on_audio)
        self.rx.on("volume", self._on_volume)
        self.rx.on("meta", self._on_meta)
        self.rx.on("art", self._on_art)
        self.rx.on("flush", self._on_flush)
        self.rx.on("end", self._on_end)
        self.rx.start(advertise=True)
        if self.rx.error:
            log(f"airplay: failed to start receiver: {self.rx.error}")
            emit("airplay_error", message=str(self.rx.error))
        else:
            log(f"airplay: advertising '{self.rx.name}' on RTSP port {self.rx.port}")

    def _on_viewer_control(self, msg: dict) -> None:
        t = msg.get("t")
        if t == "stop":
            if self.rx is not None:
                self.rx.end()
            emit("airplay_end")
        elif t == "dacp" and self.rx is not None and self.rx.active and self.rx.active.dacp:
            cmd = str(msg.get("cmd", ""))
            threading.Thread(target=dacp_send, args=(self.rx.active.dacp, cmd), daemon=True).start()
        elif t == "resize":
            w = int(msg.get("w") or 0)
            h = int(msg.get("h") or 0)
            if w > 0 and h > 0:
                emit("airplay_resize", width=w, height=h)
        elif t == "fullscreen":
            emit("airplay_fullscreen", mode=str(msg.get("mode") or "toggle"))
        elif t == "diag":
            log(f"airplay viewer: {msg.get('msg', '')}")

    def _on_session(self, info: dict) -> None:
        mirroring = bool(info.get("mirroring"))
        dev_name = info.get("name") or "iPhone"
        self.viewer.send_json({
            "t": "mode",
            "mirroring": mirroring,
            "name": dev_name,
            "text": dev_name if not mirroring else "Waiting for the picture…",
            "sub": "" if mirroring else "AirPlay Audio",
        })
        self.viewer.send_json({"t": "mute", "on": mirroring and not self.mirror_sound})
        url = f"{self.viewer.url()}?standalone=1"
        if self.auto_open:
            emit("airplay_open", url=url, name=dev_name, mirroring=mirroring)
        else:
            emit("airplay_mode", url=url, name=dev_name, mirroring=mirroring)

    def _on_config(self, c: dict) -> None:
        self.viewer.send_json({
            "t": "config",
            "codec": c["codec"],
            "avcC": base64.b64encode(c["avcC"]).decode("ascii"),
        })

    def _on_frame(self, f: dict) -> None:
        self.viewer.send_video_frame(bool(f["key"]), f["data"])

    def _on_audio(self, a: dict) -> None:
        ct = a.get("ct", 0)
        if ct not in (2, 4, 8):
            return
        if self.rx and self.rx.active and self.rx.active.info:
            mirroring = bool(self.rx.active.info.get("mirroring"))
            if mirroring and not self.mirror_sound:
                return
        self.viewer.send_audio(ct, a.get("spf", 0), a.get("seq", 0), a["data"])

    def _on_volume(self, db: float) -> None:
        self.viewer.send_json({"t": "volume", "db": db})

    def _on_meta(self, m: dict) -> None:
        self.viewer.send_json({"t": "meta", **m})

    def _on_art(self, art: dict | None) -> None:
        if not art:
            self.viewer.send_json({"t": "art", "dataUrl": ""})
            return
        b64 = base64.b64encode(art["data"]).decode("ascii")
        self.viewer.send_json({"t": "art", "dataUrl": f"data:{art['type']};base64,{b64}"})

    def _on_flush(self, _unused) -> None:
        self.viewer.send_json({"t": "flush"})

    def _on_end(self, _unused) -> None:
        self.viewer.send_json({
            "t": "end",
            "text": "Waiting for AirPlay…",
            "sub": "On your iPhone, iPad, or Mac, open Screen Mirroring and choose this PC.",
        })
        emit("airplay_end")

    def stop(self) -> None:
        if self.rx is not None:
            self.rx.stop()
        self.viewer.stop()


def main() -> int:
    p = argparse.ArgumentParser()
    p.add_argument("--address", default="")
    p.add_argument("--prefix", type=int, default=24)
    p.add_argument("--name", default="AiroSharePlay")
    p.add_argument("--folder", default="")
    p.add_argument("--data", default="")
    p.add_argument("--port", type=int, default=7000)
    p.add_argument("--viewer-port", type=int, default=47871)
    p.add_argument("--no-music", action="store_true")
    p.add_argument("--no-mirror-sound", action="store_true")
    p.add_argument("--no-auto-open", action="store_true")
    p.add_argument("--selftest", action="store_true")
    args = p.parse_args()

    if args.selftest:
        print("airplay-bridge selftest: ok")
        return 0

    worker = AirPlayWorker(
        address=args.address,
        name=args.name,
        data_dir=args.data,
        port=args.port,
        viewer_port=args.viewer_port,
        allow_music=not args.no_music,
        mirror_sound=not args.no_mirror_sound,
        auto_open=not args.no_auto_open,
    )
    worker.start()

    try:
        for line in sys.stdin:
            try:
                cmd = json.loads(line)
            except ValueError:
                continue
            kind = cmd.get("do")
            if kind == "end" and worker.rx is not None:
                worker.rx.end()
            elif kind == "quit":
                break
    finally:
        worker.stop()
    return 0


if __name__ == "__main__":
    sys.exit(main())
