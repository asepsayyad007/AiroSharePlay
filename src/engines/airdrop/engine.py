# SPDX-License-Identifier: MIT
"""The AirDrop receiver and sender as one process for a program to drive: it
reads one JSON command a line and writes one JSON event a line, and its log
goes to the error stream. It receives for as long as the AWDL adapter is up,
and looks for receivers only while told to, because looking wakes every Apple
device in Bluetooth range.

Commands: {"do": "look", "on": true}, {"do": "send", "id": ..., "peer": ...,
"files": [...]}, {"do": "cancel", "id": ...}, {"do": "answer", "id": ...,
"accept": true}, {"do": "set", "name": ..., "folder": ..., "ask": ...},
{"do": "quit"}. The end of the input is a quit as well."""
import argparse
import contextlib
import errno
import http.client
import itertools
import json
import logging
import os
import secrets
import socket
import sys
import threading
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))

import identity
import mdns
import nekodrop_identity
import netif
import receiver
import sender
import transfer

PROTOCOL = 1
LINK_POLL_SECONDS = 1
# A receiver that has not been announced for this long has left.
PEER_SILENCE_SECONDS = 20
# How often a receiver that gave no name yet is asked again, and how often
# one given on the command line is checked.
PROBE_PAUSE_SECONDS = 2
# One that will not talk to this computer is asked again less often: only
# its owner opening it to everyone changes the answer.
UNWILLING_PAUSE_SECONDS = 10
PROGRESS_GAP_SECONDS = 0.1
ASK_POLL_SECONDS = 0.25
# A sender that neither leaves nor gets an answer is given up on after this.
ASK_LONGEST_SECONDS = 300
# An accepted sender that uploads nothing is given up on after this.
UPLOAD_DUE_SECONDS = 30
BIND_RETRY_SECONDS = 5
FOLLOW_SECONDS = 15  # nekodrop: wait for a receiver that announces itself again
BEACON_REPULSE_COOLDOWN_S = 15.0  # nekodrop: min gap between BLE re-pulses
POST_SEND_HOLD_S = 8.0  # nekodrop: grace period for the receiver after sending
BEACON_YIELD_AFTER_S = 3.0  # nekodrop: a receive this long pauses the beacon
BEACON_RESUME_AFTER_S = 5.0  # nekodrop: quiet time before it comes back
LOOPBACK = ('::1', 0)


SPARE_PORTS = (*range(8771, 8780), *range(18771, 18780), *range(28771, 28780))  # nekodrop: firewall allows these; avoids Hyper-V excluded blocks (#30)


def _bind_spare(settings, watcher):
    ports = [settings.port] + [p for p in SPARE_PORTS if p != settings.port]
    for port in ports:
        try:
            return receiver.Receiver(port, settings, watcher)
        except OSError as error:
            blocked = (error.errno in (errno.EADDRINUSE, errno.EACCES)
                       or getattr(error, 'winerror', None) in (10013, 10048))
            if not blocked or port == ports[-1]:
                raise
            logging.warning('port %d unavailable (%s), trying the next', port, error)


class Events:
    """Writes events for the driving program. `closed` is set when it has
    stopped reading."""

    def __init__(self, stream):
        self._stream = stream
        self._lock = threading.Lock()
        self.closed = threading.Event()

    def say(self, event, **fields):
        line = json.dumps({'event': event, **fields}, ensure_ascii=False)
        with self._lock:
            try:
                self._stream.write(line + '\n')
                self._stream.flush()
            except (OSError, ValueError):
                self.closed.set()


class Settings:
    """What the receiver reads on every request, so a change applies to the
    next one."""

    def __init__(self, args):
        self.name = args.name
        self.model = args.model
        self.dest = args.dest
        self.ask = args.ask
        self.port = args.port
        self.flags = args.flags
        self.max_receive_percent = args.max_receive_percent
        self.redact = False
        self.interface_index = 0
        self.preserve_timestamps = os.environ.get('NEKODROP_PRESERVE_TIMESTAMPS', '1') != '0'
        transfer.PRESERVE_TIMESTAMPS = self.preserve_timestamps

    def public(self):
        return {'name': self.name, 'folder': self.dest, 'ask': self.ask}


class Accepted:
    """One incoming transfer from its ask to its last file."""

    def __init__(self, key, total):
        self.key = key
        self.total = total
        self.address = None
        self.folder = None
        self.uploading = False
        self.said = 0.0
        self.cancelled = False
        self._abort = None


def announced_files(ask):
    files = []
    for entry in ask.get('Files') or []:
        size = entry.get('FileSize')
        files.append({
            'name': transfer.safe_name(str(entry.get('FileName') or ''), 'file'),
            'size': size if isinstance(size, int) and size >= 0 else None,
            'type': str(entry.get('FileType') or ''),
        })
    return files


class Incoming(receiver.Watcher):
    """Turns what the receiver sees into events, and holds a sender's ask
    until the driving program answers it."""

    def __init__(self, events, settings):
        self.events = events
        self.settings = settings
        self._lock = threading.Lock()
        self._waiting = {}
        self._active = {}
        self._receiving_since = None  # nekodrop: start of the current run of receives
        self._keys = (f'r{number}' for number in itertools.count(1))

    def _open(self, sender_name, model, files, links, waits, urls=None, contact=False, icon='',
              address=None):
        with self._lock:
            key = next(self._keys)
            if waits:
                # Before the request is said: its answer may come back at once.
                self._waiting[key] = {'made': threading.Event(), 'accept': False}
        sizes = [file['size'] for file in files]
        total = sum(sizes) if sizes and None not in sizes else None
        self.events.say('asked', id=key, sender=sender_name, model=model, files=files,
                        links=links, urls=urls or [], contact=contact, icon=icon, total=total, waits=waits,
                        peer=address, address=address)
        accepted = Accepted(key, total)
        accepted.address = address
        return accepted

    def asked(self, ask, address, left):
        urls = transfer.extract_web_links(ask)
        links = len(urls)
        contact = nekodrop_identity.is_contact(ask.get('SenderRecordData'))
        tid = ask.get('TransferID')
        if isinstance(tid, dict):
            tid = tid.get('id')
        icon = transfer.save_preview_icon(ask, tid or secrets.token_hex(4))
        waits = self.settings.ask
        accepted = self._open(ask.get('SenderComputerName'), ask.get('SenderModelName'),
                              announced_files(ask), links, waits, urls=urls, contact=contact, icon=icon,
                              address=address)
        how = self._decision(accepted.key, left) if waits else 'accepted'
        self.events.say('answered', id=accepted.key, how=how,
                        peer=accepted.address, address=accepted.address)
        if how != 'accepted':
            return None
        if not links:
            due = threading.Timer(UPLOAD_DUE_SECONDS, self._overdue, [accepted])
            due.daemon = True
            due.start()
        return accepted

    def _decision(self, key, left):
        with self._lock:
            slot = self._waiting[key]
        try:
            deadline = time.monotonic() + ASK_LONGEST_SECONDS
            while time.monotonic() < deadline:
                if slot['made'].wait(ASK_POLL_SECONDS):
                    return 'accepted' if slot['accept'] else 'declined'
                if left():
                    return 'left'
            return 'expired'
        finally:
            with self._lock:
                del self._waiting[key]

    def answer(self, key, accept):
        with self._lock:
            slot = self._waiting.get(key)
        if slot:
            slot['accept'] = accept
            slot['made'].set()
        return bool(slot)

    def _overdue(self, accepted):
        if not accepted.uploading:
            accepted.uploading = True
            self.events.say('lost', id=accepted.key, reason='nothing arrived',
                            peer=accepted.address, address=accepted.address)

    def upload_started(self, accepted, tid, total, address=None):
        if accepted is None:
            # Asking first means nothing comes in that was not asked about.
            if self.settings.ask:
                return None
            accepted = self._open(None, None, [], 0, False, address=address)
            self.events.say('answered', id=accepted.key, how='accepted',
                            peer=accepted.address, address=accepted.address)
        elif accepted.uploading:
            return None
        with self._lock:
            if accepted.cancelled:
                return None
            accepted.uploading = True
            if not self._active:
                self._receiving_since = time.monotonic()
            self._active[accepted.key] = accepted
        accepted.total = total or accepted.total
        accepted.folder = self.settings.dest
        if accepted.address is None:
            accepted.address = address
        self.events.say('incoming', id=accepted.key, done=0, total=accepted.total,
                        peer=accepted.address, address=accepted.address)
        return accepted

    def upload_progress(self, token, done):
        now = time.monotonic()
        if now - token.said < PROGRESS_GAP_SECONDS:
            return
        token.said = now
        # The archive is a little longer than the files in it.
        shown = min(done, token.total) if token.total else done
        self.events.say('incoming', id=token.key, done=shown, total=token.total,
                        peer=token.address, address=token.address)

    def receiving_for(self):
        """Seconds since files started coming in, or None when none are."""
        with self._lock:
            if not self._active or self._receiving_since is None:
                return None
            return time.monotonic() - self._receiving_since

    def bind_abort(self, token, fn):
        with self._lock:
            token._abort = fn
            cancelled = token.cancelled
        if cancelled and fn:
            try:
                fn()
            except OSError:
                pass

    def cancel(self, key):
        if self.answer(key, False):
            return True
        with self._lock:
            token = self._active.get(key)
            if token is None:
                return False
            token.cancelled = True
            fn = token._abort
        if fn:
            try:
                fn()
            except OSError:
                pass
        return True

    def stored(self, token, names):
        with self._lock:
            self._active.pop(token.key, None)
            token._abort = None
        times = {}
        if getattr(self.settings, 'preserve_timestamps', True):
            for item in names:
                mt = getattr(item, 'mtime', None)
                ct = getattr(item, 'ctime', None)
                at = getattr(item, 'atime', None)
                if mt is not None or ct is not None or at is not None:
                    rec = {}
                    if mt is not None:
                        rec['mtime'] = mt
                    if ct is not None:
                        rec['ctime'] = ct
                    if at is not None:
                        rec['atime'] = at
                    times[str(item)] = rec
        extra = {'times': times} if times else {}
        self.events.say('stored', id=token.key, folder=token.folder or self.settings.dest,
                        names=names, live=transfer.live_photos(names),
                        peer=token.address, address=token.address, **extra)

    def upload_failed(self, token, reason):
        with self._lock:
            self._active.pop(token.key, None)
            token._abort = None
        self.events.say('lost', id=token.key, reason=reason,
                        peer=token.address, address=token.address)


class Receiving:
    """The receiver and its announcement, for as long as the link is up."""

    def __init__(self, events, settings, watcher, context, loopback):
        self.events = events
        self.settings = settings
        self.watcher = watcher
        self.context = context
        self.loopback = loopback
        self.server = None
        self.thread = None
        self.announcer = None
        self.beacon = None  # nekodrop: advertised while receiving
        self._said = None

    def _say(self, on, reason=None):
        if (on, reason) != self._said:
            self._said = (on, reason)
            self.events.say('receiving', on=on, reason=reason, port=self.settings.port)

    def start(self, index, address):
        """Whether the receiver runs now. A port held by another program is
        reported and tried again by the caller."""
        if self.server:
            return True
        self.settings.interface_index = index
        try:
            server = _bind_spare(self.settings, self.watcher)
        except OSError as error:
            held = error.errno == errno.EADDRINUSE
            self._say(False, 'port_held' if held else str(error))
            return False
        self.settings.port = server.server_address[1]
        server.socket = self.context.wrap_socket(server.socket, server_side=True,
                                                 do_handshake_on_connect=False)
        self.server = server
        self.thread = threading.Thread(target=server.serve_forever, name='receiver',
                                       daemon=True)
        self.thread.start()
        if not self.loopback:
            service_id = os.environ.get('NEKODROP_SERVICE_ID') or secrets.token_hex(6)
            try:
                self.announcer = mdns.Announcer(
                    mdns.Service(receiver.SERVICE_TYPE, service_id, f'{service_id}.local',
                                 address, self.settings.port, f'flags={self.settings.flags}'),
                    index)
                self.announcer.start()
            except OSError as error:
                self.stop()
                self._say(False, str(error))
                return False
        logging.info('receiving as %s on port %d into %s', self.settings.name,
                     self.settings.port, self.settings.dest)
        if os.environ.get('NEKODROP_BLE_STANDBY') == '1':
            try:
                self.beacon = sender.Beacon(standby_pulse=0, role='standby')
                self.beacon.__enter__()
            except Exception as error:  # noqa: BLE001
                logging.warning('standby beacon failed: %s', error)
                self.beacon = None
        self._say(True)
        return True

    def stop(self, reason=None):
        if self.beacon:
            try:
                self.beacon.__exit__(None, None, None)
            except Exception:  # noqa: BLE001
                pass
            self.beacon = None
        if self.announcer:
            self.announcer.stop()
            self.announcer = None
        if self.server:
            self.server.shutdown()
            self.thread.join()
            self.server.reset_sessions()
            self.server.server_close()
            self.server = None
            self._say(False, reason)


class Peer:
    def __init__(self, address, port):
        self.address = address
        self.port = port
        self.name = None
        self.model = None
        self.probing = False
        self.next_probe = 0.0
        self.shy = False  # answers only devices it knows


class Looking:
    """Finds receivers while told to: wakes them over Bluetooth, hears them
    announce themselves and asks each for its name."""

    def __init__(self, events, context, fixed):
        self.events = events
        self.context = context
        self.fixed = fixed  # receivers given on the command line, for a test
        self.wanted = threading.Event()
        self._lock = threading.Lock()
        self._peers = {}
        self._thread = None
        self._scope = None
        self._stop = threading.Event()
        self._shy_said = 0
        self._gone_names = {}  # nekodrop: key -> name of receivers that went away
        self._beacon = None  # nekodrop: active BLE beacon for re-pulse
        self._hold_until = {}  # nekodrop: key -> deadline while transfer is active
        self._last_repulse = 0.0
        self._post_send_repulse_at = None
        self.receiving_for = lambda: None  # nekodrop: set by Engine
        self._beacon_held = False
        self._last_receiving = 0.0

    def yield_beacon(self):
        now = time.monotonic()
        since = self.receiving_for()
        with self._lock:
            beacon = self._beacon
            sending = any(now < t for t in self._hold_until.values())
            if since is not None:
                self._last_receiving = now
            held = self._beacon_held
            if sending:
                want = False
            elif held:
                want = now - self._last_receiving < BEACON_RESUME_AFTER_S
            else:
                want = since is not None and since >= BEACON_YIELD_AFTER_S
            if not beacon or want == held:
                return
        if beacon.hold(want):
            with self._lock:
                self._beacon_held = want
            logging.info('Bluetooth beacon %s', 'paused while receiving' if want else 'resumed')

    def peer(self, key):
        with self._lock:
            peer = self._peers.get(key)
            return peer if peer and peer.name else None

    def keep_alive(self, key, seconds=6.0):
        if not key:
            return
        deadline = time.monotonic() + seconds
        with self._lock:
            if deadline > self._hold_until.get(key, 0.0):
                self._hold_until[key] = deadline

    def release_hold(self, key):
        with self._lock:
            self._hold_until.pop(key, None)

    def repulse_beacon(self, reason=None):
        now = time.monotonic()
        with self._lock:
            beacon = self._beacon
            if not beacon or not beacon.on:
                return False
            if reason == 'post_send':
                self._post_send_repulse_at = now + POST_SEND_HOLD_S
                return False
            if reason is None and (self._post_send_repulse_at is None or now < self._post_send_repulse_at):
                return False
            if self._beacon_held or now - self._last_repulse < BEACON_REPULSE_COOLDOWN_S:
                return False
            if reason is None:
                reason = 'post_send'
                self._post_send_repulse_at = None
            self._last_repulse = now
        if beacon.repulse():
            logging.info('Bluetooth beacon re-pulsed (%s)', reason)
            return True
        return False

    def find(self, key, wait):
        """nekodrop: the receiver under `key`, or the one that came back with
        its name, waiting up to `wait` seconds for it."""
        deadline = time.monotonic() + wait
        while True:
            with self._lock:
                peer = self._peers.get(key)
                if peer and peer.name:
                    return peer
                name = self._gone_names.get(key)
                if name:
                    for other in self._peers.values():
                        if other.name == name:
                            return other
            if time.monotonic() >= deadline or not self.wanted.is_set():
                return None
            time.sleep(0.5)

    def went_away(self, key):
        with self._lock:
            return key in self._gone_names

    def link(self, scope):
        """Called with the adapter's index when the link comes up, and with
        None when it goes down."""
        self._halt()
        self._scope = scope
        if scope is not None and self.wanted.is_set():
            self._begin()

    def look(self, on):
        if on == self.wanted.is_set():
            return
        if on:
            self.wanted.set()
            if self._scope is not None:
                self._begin()
        else:
            self.wanted.clear()
            self._halt()

    def _begin(self):
        self._stop = threading.Event()
        self._thread = threading.Thread(target=self._run, args=(self._scope, self._stop),
                                        name='looking', daemon=True)
        self._thread.start()

    def _halt(self):
        if not self._thread:
            return
        self._stop.set()
        self._thread.join()
        self._thread = None
        with self._lock:
            named = [key for key, peer in self._peers.items() if peer.name]
            self._peers.clear()
        for key in named:
            self.events.say('peer_gone', id=key)
        self._say_shy(0)
        self.events.say('looking', on=False)

    def _run(self, scope, stop):
        if self.fixed is not None:
            self.events.say('looking', on=True, beacon=False, why='test receivers')
            while not stop.wait(mdns.QUERY_PERIOD_S):
                self._reconcile(self.fixed, scope, stop)
            return
        try:
            browser = mdns.Browser(receiver.SERVICE_TYPE, scope)
        except OSError as error:
            logging.warning('cannot look for receivers: %s', error)
            self.events.say('looking', on=False, why=str(error))
            return
        try:
            with sender.Beacon() as beacon:
                with self._lock:
                    self._beacon = beacon
                try:
                    self.events.say('looking', on=True, beacon=beacon.on, why=beacon.said)
                    while not stop.is_set():
                        browser.poll()
                        self._reconcile(browser.instances.devices(PEER_SILENCE_SECONDS),
                                        scope, stop)
                        if not stop.is_set():
                            self.yield_beacon()
                            self.repulse_beacon()
                finally:
                    if self._beacon_held:
                        beacon.hold(False)  # a standby beacon may outlive this one
                    with self._lock:
                        self._beacon_held = False
                        self._beacon = None
                        self._post_send_repulse_at = None
        finally:
            browser.close()

    def _reconcile(self, located, scope, stop):
        now = time.monotonic()
        gone, probes = [], []
        with self._lock:
            held = [k for k, t in list(self._hold_until.items()) if now < t]
            for k in [k for k, t in list(self._hold_until.items()) if now >= t]:
                self._hold_until.pop(k, None)
            if held:
                located = {**located, **{k: (self._peers[k].address, self._peers[k].port) for k in held if k in self._peers and k not in located}}
            for key in [key for key in self._peers if key not in located]:
                old = self._peers.pop(key)
                if old.name:
                    self._gone_names[key] = old.name
                    gone.append(key)
            for key, (address, port) in located.items():
                peer = self._peers.setdefault(key, Peer(address, port))
                peer.address, peer.port = address, port
                if not peer.name and not peer.probing and now >= peer.next_probe:
                    peer.probing = True
                    probes.append((key, peer))
            shy = sum(1 for peer in self._peers.values() if peer.shy)
        for key in gone:
            self.events.say('peer_gone', id=key)
        for key, peer in probes:
            threading.Thread(target=self._probe, args=(key, peer, scope, stop),
                             name='probe', daemon=True).start()
        self._say_shy(shy)

    def _say_shy(self, shy):
        if shy != self._shy_said:
            self._shy_said = shy
            self.events.say('unwilling', count=shy)

    def _probe(self, key, peer, scope, stop):
        try:
            found = sender.receiver_identity(peer.address, peer.port, scope, self.context)
        except sender.Unwilling as error:
            logging.info('a receiver at %s refuses this computer: %s', peer.address, error)
            found = None
        except sender.Unreachable as error:
            logging.info('a receiver at %s does not answer yet: %s', peer.address, error)
            found = False
            if not stop.is_set() and ('10061' in str(error) or 'refused' in str(error).lower()):
                self.repulse_beacon('refused')
        with self._lock:
            peer.probing = False
            # None is a receiver that keeps its name for those it knows, or
            # would not have our certificate at all.
            peer.shy = found is None
            peer.next_probe = time.monotonic() + (
                UNWILLING_PAUSE_SECONDS if peer.shy else PROBE_PAUSE_SECONDS)
            still_there = self._peers.get(key) is peer and not stop.is_set()
            if found and still_there:
                peer.name, peer.model = found
        if found and still_there:
            self.events.say('peer', id=key, name=peer.name, model=peer.model,
                            address=peer.address)


class SendWatch(sender.Watch):
    def __init__(self, events, key, total):
        self.events = events
        self.key = key
        self.total = total
        self.cancelled = False
        self.was_accepted = False
        self._connection = None
        self._said = 0.0

    def state(self, state, **more):
        self.events.say('send', id=self.key, state=state, total=self.total, **more)

    @property
    def reached(self):
        return self._connection is not None

    def connected(self, connection):
        self._connection = connection
        if self.cancelled:
            self.cancel()

    def accepted(self, total):
        self.was_accepted = True
        self.state('sending', done=0)

    def progress(self, done):
        keep = getattr(self, 'keep_alive', None)
        if keep:
            keep()
        now = time.monotonic()
        if now - self._said >= PROGRESS_GAP_SECONDS:
            self._said = now
            self.state('sending', done=min(done, self.total))

    def uploaded(self):
        self.state('finishing', done=self.total)

    def cancel(self):
        self.cancelled = True
        connection = self._connection
        if connection and connection.sock:
            with contextlib.suppress(OSError):
                connection.sock.shutdown(socket.SHUT_RDWR)


class Sending:
    def __init__(self, events, settings, looking, context):
        self.events = events
        self.settings = settings
        self.looking = looking
        self.context = context
        self._lock = threading.Lock()
        self._watches = {}

    def start(self, key, peer_key, paths, scope, urls=None):
        def failed(reason, detail=None):
            self.events.say('send', id=key, state='failed', reason=reason, detail=detail)

        peer = self.looking.peer(peer_key)
        # None for a receiver that went away: looked for again in _run.
        if (not peer and not self.looking.went_away(peer_key)) or scope is None:
            failed('gone')
            return
        try:
            valid_urls = sender.outgoing_urls(urls) if urls else None
            files = [] if valid_urls else sender.outgoing(paths)
        except sender.Unsendable as error:
            failed(error.kind, str(error))
            return
        except OSError as error:
            failed('unreadable', str(error))
            return
        watch = SendWatch(self.events, key, 0 if valid_urls else sender.archive_bytes(files))
        watch.peer_key = peer_key
        with self._lock:
            self._watches[key] = watch
        watch.keep_alive = lambda: self.looking.keep_alive(peer_key, 6.0)
        threading.Thread(target=self._run, args=(watch, peer, files, scope, valid_urls),
                         name='send', daemon=True).start()

    def cancel(self, key):
        with self._lock:
            watch = self._watches.get(key)
        if watch:
            watch.cancel()

    def _run(self, watch, peer, files, scope, urls=None):
        self.looking.keep_alive(watch.peer_key, 15.0)
        watch.state('asking')
        sent_ok = False
        try:
            if peer is None:
                peer = self.looking.find(watch.peer_key, FOLLOW_SECONDS)
                if peer is None:
                    watch.state('failed', reason='gone')
                    return
            # iOS sharingd closes TCP port 8770 right after a transfer finishes
            # until a fresh BLE rising edge wakes it (6-8 s), and for ~1-2 s
            # right after waking it may accept TLS then close before answering
            # /Ask (RemoteDisconnected / ConnectionResetError). Retry pre-/Ask
            # failures for up to 12 s (checking for a new port too).
            retry_deadline = time.monotonic() + 12.0
            ask_drops = 0
            def deliver_once(target):
                if urls:
                    return sender.deliver_urls(target.address, target.port, scope, self.context,
                                               self.settings.name, urls, watch)
                return sender.deliver(target.address, target.port, scope, self.context,
                                      self.settings.name, files, watch)
            while True:
                try:
                    outcome = deliver_once(peer)
                    break
                except (ConnectionRefusedError, TimeoutError,
                        http.client.RemoteDisconnected, ConnectionResetError) as error:
                    if watch.cancelled or watch.was_accepted:
                        raise
                    is_ask_drop = isinstance(error, (http.client.RemoteDisconnected,
                                                     ConnectionResetError))
                    if not is_ask_drop and watch.reached:
                        raise
                    if is_ask_drop and ask_drops < 3 and time.monotonic() < retry_deadline:
                        ask_drops += 1
                        logging.info('receiver closed connection before /Ask response (%s); '
                                     'retrying (%d/3)', error or type(error).__name__, ask_drops)
                        self.looking.repulse_beacon('send_refused')
                        self.looking.keep_alive(watch.peer_key, 6.0)
                        watch._connection = None
                        time.sleep(1.5)
                        if watch.cancelled:
                            raise
                        fresh = self.looking.peer(watch.peer_key)
                        if fresh is not None:
                            peer = fresh
                        continue
                    is_refused = isinstance(error, ConnectionRefusedError)
                    if is_refused and time.monotonic() < retry_deadline:
                        self.looking.repulse_beacon('send_refused')
                        self.looking.keep_alive(watch.peer_key, 6.0)
                        time.sleep(1.5)
                        if watch.cancelled:
                            raise
                        fresh = self.looking.peer(watch.peer_key)
                        if fresh is not None:
                            peer = fresh
                        continue
                    if is_ask_drop:
                        raise
                    fresh = self.looking.find(watch.peer_key, FOLLOW_SECONDS)
                    if fresh is None or (fresh.address, fresh.port) == (peer.address, peer.port):
                        raise
                    logging.info('receiver came back on port %d; sending again', fresh.port)
                    peer = fresh
                    outcome = deliver_once(peer)
                    break
            watch.state(outcome, done=watch.total if outcome == sender.SENT else None)
            sent_ok = outcome == sender.SENT
            if sent_ok:
                self.looking.repulse_beacon('post_send')
        except TimeoutError:
            watch.state('failed', reason='stalled' if watch.was_accepted else 'no_answer')
        except (OSError, http.client.HTTPException, ValueError) as error:
            if watch.cancelled:
                watch.state('cancelled')
            else:
                watch.state('failed', reason='broken' if watch.reached else 'unreachable',
                            detail=str(error) or type(error).__name__)
        finally:
            if sent_ok:
                self.looking.keep_alive(watch.peer_key, POST_SEND_HOLD_S)
            else:
                self.looking.release_hold(watch.peer_key)
            with self._lock:
                del self._watches[watch.key]


class Engine:
    def __init__(self, args, events):
        self.events = events
        self.settings = Settings(args)
        self.alias = args.iface
        self.loopback = args.loopback
        self.context = receiver.tls_context(args.keys)
        self.incoming = Incoming(events, self.settings)
        self.receiving = Receiving(events, self.settings, self.incoming, self.context,
                                   args.loopback)
        self.looking = Looking(events, sender.client_context(args.keys),
                               dict(args.peer) if args.loopback else None)
        self.looking.receiving_for = self.incoming.receiving_for
        self.sending = Sending(events, self.settings, self.looking, self.looking.context)
        self.stopping = threading.Event()
        self.scope = None
        self._lock = threading.Lock()
        self._link_thread = threading.Thread(target=self._watch_link, name='link', daemon=True)

    def start(self):
        self.events.say('ready', protocol=PROTOCOL, **self.settings.public())
        self._link_thread.start()

    def _found(self):
        if self.loopback:
            return LOOPBACK[1], LOOPBACK[0]
        index = netif.interface_index(self.alias)
        address = netif.link_local_address(index) if index else None
        return (index, address) if address else None

    def _watch_link(self):
        current = None
        next_bind = 0.0
        while not self.stopping.is_set():
            found = self._found()
            if found != current:
                with self._lock:
                    self.receiving.stop()
                    self.scope = found[0] if found else None
                    self.looking.link(self.scope)
                current = found
                next_bind = 0.0
                self.events.say('link', up=bool(found))
            if found and not self.receiving.server and time.monotonic() >= next_bind:
                next_bind = time.monotonic() + BIND_RETRY_SECONDS
                self.receiving.start(*found)
            self.stopping.wait(LINK_POLL_SECONDS)

    def stop(self):
        self.stopping.set()
        self._link_thread.join()
        with self._lock:
            self.looking.look(False)
            self.receiving.stop()

    def set(self, command):
        refused = {}
        if 'name' in command:
            try:
                self.settings.name = receiver.valid_name(str(command['name']).strip())
            except argparse.ArgumentTypeError as error:
                refused['name'] = str(error)
        if 'folder' in command:
            try:
                self.settings.dest = receiver.valid_dir(str(command['folder']))
            except argparse.ArgumentTypeError as error:
                refused['folder'] = str(error)
        if 'ask' in command:
            self.settings.ask = bool(command['ask'])
        if 'preserveTimestamps' in command:
            self.settings.preserve_timestamps = bool(command['preserveTimestamps'])
            transfer.PRESERVE_TIMESTAMPS = self.settings.preserve_timestamps
        self.events.say('settings', refused=refused, **self.settings.public())

    def handle(self, command):
        """Carry out one command; False for the one that ends the engine."""
        do = command.get('do')
        if do == 'quit':
            return False
        if do == 'look':
            with self._lock:
                self.looking.look(bool(command.get('on')))
        elif do == 'send':
            urls = [str(u) for u in command.get('urls') or []]
            self.sending.start(str(command.get('id')), command.get('peer'),
                               [str(path) for path in command.get('files') or []],
                               self.scope, urls=urls or None)
        elif do == 'cancel':
            cancel_id = str(command.get('id'))
            self.sending.cancel(cancel_id)
            self.incoming.cancel(cancel_id)
        elif do == 'answer':
            self.incoming.answer(str(command.get('id')), bool(command.get('accept')))
        elif do == 'set':
            self.set(command)
        else:
            self.events.say('error', reason=f'unknown command {do!r}')
        return True


def fixed_peer(text):
    """A receiver to offer without looking: "[address]:port"."""
    address, _, port = text.rpartition(':')
    try:
        return f'{text}.fixed', (address.strip('[]'), int(port))
    except ValueError:
        raise argparse.ArgumentTypeError('"[address]:port"') from None


def parse_args(argv):
    parser = argparse.ArgumentParser(description=__doc__.split('\n\n')[0])
    parser.add_argument('--name', type=receiver.valid_name,
                        default=socket.gethostname().split('.')[0])
    parser.add_argument('--model', type=receiver.valid_model, default=receiver.DEFAULT_MODEL)
    parser.add_argument('--outdir', dest='dest', type=receiver.valid_dir,
                        default='~/Downloads')  # nekodrop: checked only when --outdir is missing (#45)
    parser.add_argument('--take-all', dest='ask', action='store_false',
                        help='store what anyone sends without asking')
    parser.add_argument('--max-receive-percent', type=receiver.valid_percent,
                        default=receiver.DEFAULT_MAX_RECEIVE_PERCENT)
    parser.add_argument('--iface', default=receiver.DEFAULT_INTERFACE)
    parser.add_argument('--port', type=int, default=receiver.DEFAULT_PORT)
    parser.add_argument('--flags', type=lambda text: int(text, 0), default=receiver.DEFAULT_FLAGS)
    parser.add_argument('--keys', default=identity.default_keys_dir())
    parser.add_argument('--loopback', action='store_true',
                        help='for a test without a radio: receive on this computer '
                             'alone and offer the receivers given with --peer')
    parser.add_argument('--peer', type=fixed_peer, action='append', default=[])
    parser.add_argument('--trace', action='store_true')
    return parser.parse_args(argv)


def main(argv=None):
    args = parse_args(argv)
    for stream in (sys.stdin, sys.stdout, sys.stderr):
        stream.reconfigure(encoding='utf-8')
    logging.basicConfig(level=logging.DEBUG if args.trace else logging.INFO,
                        stream=sys.stderr, format='%(asctime)s %(levelname)s %(message)s')
    events = Events(sys.stdout)
    try:
        engine = Engine(args, events)
    except identity.IdentityError as error:
        events.say('fatal', reason='no_certificate', detail=str(error))
        return 2
    engine.start()
    try:
        for line in sys.stdin:
            if not line.strip():
                continue
            try:
                command = json.loads(line)
                if not isinstance(command, dict):
                    raise ValueError
            except ValueError:
                events.say('error', reason='a command is one JSON object a line')
                continue
            if not engine.handle(command) or events.closed.is_set():
                break
    except KeyboardInterrupt:
        pass
    finally:
        engine.stop()
    return 0


if __name__ == '__main__':
    sys.exit(main())
