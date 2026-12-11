# SPDX-License-Identifier: MIT
"""AirDrop sender for Windows: wakes nearby receivers over Bluetooth, finds
them on the AWDL adapter and uploads files to one of them. The receiver has
to be visible to everyone."""
import argparse
import http.client
import logging
import os
import plistlib
import secrets
import socket
import ssl
import subprocess
import tempfile
import threading
import sys
import time
import uuid
from typing import NamedTuple

import cpio
import identity
import mdns
import nekodrop_identity
import netif
import transfer

SERVICE_TYPE = '_airdrop._tcp.local'
DEFAULT_INTERFACE = 'awdl0'
DEFAULT_MODEL = 'MacBookPro18,3'
INTERFACE_WAIT_SECONDS = 20
DEFAULT_SEARCH_SECONDS = 30
# Once one receiver has answered, how long the others get to show up.
SETTLE_SECONDS = 3
CONNECT_SECONDS = 10
CONNECT_ATTEMPTS = 3
# The receiver's owner has this long to accept.
ASK_SECONDS = 90
UPLOAD_IDLE_SECONDS = 30
IO_BLOCK_BYTES = 512 * 1024  # nekodrop: 512 KiB send reads
PROGRESS_SECONDS = 2
MIB = 1024 * 1024
HEADERS = {'User-Agent': 'AirDrop/1.0', 'Connection': 'keep-alive'}
# A receiver picks the app that takes a file by this type.
UNIFORM_TYPES = {
    '.jpg': 'public.jpeg', '.jpeg': 'public.jpeg', '.png': 'public.png',
    '.heic': 'public.heic', '.gif': 'com.compuserve.gif',
    '.mov': 'com.apple.quicktime-movie', '.mp4': 'public.mpeg-4',
    '.m4v': 'com.apple.m4v-video', '.mp3': 'public.mp3', '.pdf': 'com.adobe.pdf',
    '.txt': 'public.plain-text', '.zip': 'public.zip-archive',
}
DEFAULT_UNIFORM_TYPE = 'public.data'
BEACON_SCRIPT = os.path.join(os.path.dirname(os.path.dirname(os.path.abspath(__file__))),
                             'scripts', 'airdrop-beacon.ps1')
BEACON_READY = 'advertising'


class Unreachable(Exception):
    pass


class Unwilling(Exception):
    """The receiver would not have this computer's certificate."""


def refuses_certificate(error):
    """Whether a receiver ended the TLS handshake over the certificate it was
    shown. An iPhone has been seen to, with "certificate unknown"; it is
    probably what one visible to its contacts only does, since nothing vouches
    for a certificate made here."""
    reason = getattr(error, 'reason', None) or ''
    return (isinstance(error, ssl.SSLError) and 'ALERT' in reason
            and ('CERTIFICATE' in reason or 'UNKNOWN_CA' in reason))


class Outgoing(NamedTuple):
    path: str
    name: str
    size: int
    mtime: float


class Connection(http.client.HTTPConnection):
    """HTTPS to a link-local address, which is only complete with the
    interface it is on."""

    def __init__(self, address, port, scope, context, timeout):
        super().__init__(address, port, timeout=timeout)
        self.scope = scope
        self.context = context
        self._phase = 'init'

    def connect(self):
        sock = socket.socket(socket.AF_INET6, socket.SOCK_STREAM)
        try:
            sock.settimeout(self.timeout)
            for opt in ((socket.IPPROTO_TCP, socket.TCP_NODELAY, 1),
                        (socket.SOL_SOCKET, socket.SO_SNDBUF, 4 * 1024 * 1024),
                        (socket.SOL_SOCKET, socket.SO_RCVBUF, 4 * 1024 * 1024)):
                try:
                    sock.setsockopt(*opt)
                except OSError:
                    pass
            self._phase = 'tcp'
            sock.connect((self.host, self.port, 0, self.scope))
            self._phase = 'tls'
            self.sock = self.context.wrap_socket(sock)
            self._phase = 'http'
        except OSError:
            sock.close()
            raise


class Beacon:
    """The Bluetooth advertisement that makes Apple devices nearby turn AWDL
    on and announce AirDrop. Windows PowerShell sends it: it reaches the
    Bluetooth API with nothing installed."""

    _lock = threading.Lock()
    _owner = None
    _refs = 0
    _looking_refs = 0

    def __init__(self, script=BEACON_SCRIPT, standby_pulse=0, role='looking'):
        self.script = script
        self.process = None
        self.on = False
        self.said = ''  # why it is off
        self._pulse_file = None  # nekodrop: BLE re-pulse trigger
        self._mode_file = None  # nekodrop: looking vs standby mode
        self._standby_pulse = int(standby_pulse or 0)
        self._role = role
        self._proxy = False

    def _write_mode(self, mode):
        if not self._mode_file:
            return
        try:
            with open(self._mode_file, 'w', encoding='ascii') as handle:
                handle.write(mode + '\n')
        except OSError:
            pass

    def __enter__(self):
        # Single coordinated WinRT BLE publisher process-wide so repulse() always
        # produces a genuine 2.5 s silent gap over the air instead of being masked
        # by a second standby publisher.
        with Beacon._lock:
            owner = Beacon._owner
            alive = (owner is not None and owner.on and
                     (owner.process is None or owner.process.poll() is None))
            if alive:
                Beacon._refs += 1
                if self._role == 'looking':
                    Beacon._looking_refs += 1
                    owner._write_mode('looking')
                self._proxy = True
                self.on = owner.on
                self.said = owner.said
                self.process = None
                self._pulse_file = owner._pulse_file
                self._mode_file = owner._mode_file
                need_edge = self._role == 'looking'
            else:
                need_edge = False
                self._start_unlocked()
        if need_edge:
            # Looking attached to an already-running standby beacon: force one
            # clean 2.5 s OFF->ON rising edge so iOS sharingd wakes immediately.
            if owner.repulse():
                logging.info('Bluetooth beacon re-pulsed (looking_start)')
        return self

    def _start_unlocked(self):
        shell = os.path.join(os.environ.get('SYSTEMROOT', r'C:\Windows'), 'System32',
                             'WindowsPowerShell', 'v1.0', 'powershell.exe')
        try:
            # A PC that never ran a script of its own refuses script files; this
            # one is the project's, and the setting holds for this process only.
            self._pulse_file = os.path.join(tempfile.gettempdir(), f'nekodrop-beacon-{os.getpid()}-{id(self)}.pulse')
            self._mode_file = os.path.join(tempfile.gettempdir(), f'nekodrop-beacon-{os.getpid()}-{id(self)}.mode')
            self._write_mode('looking' if self._role == 'looking' else 'standby')
            env = os.environ.copy()
            env['NEKODROP_BEACON_PULSE'] = self._pulse_file
            env['NEKODROP_BEACON_MODE'] = self._mode_file
            if self._standby_pulse > 0:
                env['NEKODROP_BEACON_STANDBY_S'] = str(self._standby_pulse)
            else:
                env.pop('NEKODROP_BEACON_STANDBY_S', None)
            self.process = subprocess.Popen(
                [shell, '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass',
                 '-File', self.script],
                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                stderr=subprocess.STDOUT, text=True, env=env)
            said = self.process.stdout.readline().strip()
        except OSError as error:
            said = str(error)
        self.on = said == BEACON_READY
        self.said = '' if self.on else said or 'no answer'
        if self.on:
            Beacon._owner = self
            Beacon._refs = 1
            Beacon._looking_refs = 1 if self._role == 'looking' else 0
        if self.on:
            logging.info('Bluetooth beacon on')
        else:
            logging.warning('no Bluetooth beacon (%s): a receiver shows up only while '
                            'its own share sheet is open', said or 'no answer')
        return self

    def repulse(self):
        """Signal airdrop-beacon.ps1 to stop for 2.5 s and restart advertising."""
        if self._proxy:
            with Beacon._lock:
                owner = Beacon._owner
            return owner.repulse() if owner and owner is not self else False
        if not self.on or not self._pulse_file:
            return False
        try:
            with open(self._pulse_file, 'w', encoding='ascii') as handle:
                handle.write(f'{time.time():.6f}\n')
            return True
        except OSError:
            return False

    def hold(self, on):
        """Pause (or resume) advertising; airdrop-beacon.ps1 watches the file."""
        path = self._pulse_file
        if not self.on or not path:
            return False
        try:
            if on:
                with open(path + '.hold', 'w', encoding='ascii'):
                    pass
            elif os.path.exists(path + '.hold'):
                os.unlink(path + '.hold')
            return True
        except OSError:
            return False

    def _close_owner(self):
        if self.process:
            self.process.terminate()
            self.process.wait()
            self.process = None
        hold_file = self._pulse_file + '.hold' if self._pulse_file else None
        for path in (self._pulse_file, self._mode_file, hold_file):
            if path:
                try:
                    os.unlink(path)
                except OSError:
                    pass
        self._pulse_file = None
        self._mode_file = None

    def __exit__(self, *_):
        to_close = None
        with Beacon._lock:
            if self._role == 'looking' and Beacon._looking_refs > 0:
                Beacon._looking_refs -= 1
            if self._proxy:
                self._proxy = False
                if Beacon._refs > 0:
                    Beacon._refs -= 1
                if Beacon._owner is not None:
                    if Beacon._refs == 0:
                        to_close = Beacon._owner
                        Beacon._owner = None
                    elif Beacon._looking_refs == 0:
                        Beacon._owner._write_mode('standby')
            elif Beacon._owner is self:
                if Beacon._refs > 0:
                    Beacon._refs -= 1
                if Beacon._refs == 0:
                    to_close = self
                    Beacon._owner = None
                elif Beacon._looking_refs == 0:
                    self._write_mode('standby')
            else:
                to_close = self
        if to_close is not None:
            to_close._close_owner()


class Watch:
    """What a program that shows a transfer is told. This one says nothing."""

    def connected(self, connection):
        """Closing `connection` from another thread stops the transfer."""

    def accepted(self, total):
        pass

    def progress(self, done):
        pass

    def uploaded(self):
        """Everything is on its way; the receiver has yet to confirm it."""


class Progress:
    def __init__(self, total, watch=None):
        self.total = total
        self.done = 0
        self.started = time.monotonic()
        self._last = self.started
        self._watch = watch or Watch()

    def note(self, size):
        self.done += size
        self._watch.progress(self.done)
        now = time.monotonic()
        if now - self._last >= PROGRESS_SECONDS:
            self._last = now
            logging.info('sent %d%% at %.1f MB/s', self.done * 100 // max(self.total, 1),
                         self.rate())

    def rate(self):
        return self.done / MIB / max(time.monotonic() - self.started, 0.001)


def client_context(keys_dir):
    # Present no client certificate.  An iPhone in Everyone mode rejects a
    # self-signed one with SSLV3_ALERT_BAD_CERTIFICATE on every connection.
    # AirDrop receivers accept a connection with no client cert; identity
    # is carried in the plist record, not in the TLS client certificate.
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)
    context.check_hostname = False
    context.verify_mode = ssl.CERT_NONE
    # With an Apple ID identity the Apple-signed certificate goes on: an
    # iPhone takes that one (a self-signed one it refuses, see above).
    nekodrop_identity.load_into(context)
    return context


class Unsendable(SystemExit):
    """Why a list of paths cannot go out; `kind` names the reason for a
    program, the message for a person."""

    def __init__(self, kind, message):
        super().__init__(message)
        self.kind = kind


def outgoing_urls(urls):
    """Validate http(s) URLs to send natively via AirDrop /Ask Items."""
    cleaned = [str(u).strip() for u in urls if str(u).strip()]
    if not cleaned:
        raise Unsendable('not_a_link', 'no URL to send')
    for url in cleaned:
        if not transfer.is_web_link(url):
            raise Unsendable('not_a_link', f'{url} is not a web URL')
    return cleaned


def link_ask_body(sender_name, urls, transfer_id):
    """The /Ask plist for native web links (no /Upload follows)."""
    return {
        'TransferID': {'id': transfer_id},
        'TransferType': {'links': {}},
        'SenderID': secrets.token_hex(6),
        'BundleID': 'com.apple.mobilesafari',
        'SenderComputerName': sender_name,
        'SenderModelName': DEFAULT_MODEL,
        **nekodrop_identity.sender_extra(),
        'Items': list(urls),
        'Files': [],
        'ConvertMediaFormats': False,
    }


def outgoing(paths):
    """The files to send, refusing what an archive cannot hold apart."""
    files = []
    for path in paths:
        if not os.path.isfile(path):
            raise Unsendable('not_a_file', f'{path} is not a file')
        status = os.stat(path)
        files.append(Outgoing(path, os.path.basename(path), status.st_size, status.st_mtime))
    names = [file.name.lower() for file in files]
    if len(set(names)) != len(names):
        raise Unsendable('same_name', 'two of the files have the same name')
    return files


def post_plist(connection, path, value):
    connection.request('POST', path, body=plistlib.dumps(value, fmt=plistlib.FMT_BINARY),
                       headers={**HEADERS, 'Content-Type': 'application/octet-stream'})
    response = connection.getresponse()
    return response.status, response.read()


def outline(body):
    """What a plist answer holds, for the trace."""
    try:
        return transfer.outline(plistlib.loads(body))
    except ValueError:
        return f'<{len(body)} bytes that are no plist>'


def receiver_identity(address, port, scope, context):
    """(name, model) the receiver here gives for itself; None from one that
    keeps its name for its contacts. The model may be None. Unwilling is
    raised by one that refuses the certificate, Unreachable by one that
    cannot be talked to for now."""
    connection = Connection(address, port, scope, context, CONNECT_SECONDS)
    try:
        status, body = post_plist(connection, '/Discover', nekodrop_identity.sender_body({}))
        if status != 200:
            return None
        answer = plistlib.loads(body)
        name = answer.get('ReceiverComputerName')
        return (name, answer.get('ReceiverModelName')) if name else None
    except (OSError, http.client.HTTPException) as error:
        if refuses_certificate(error):
            raise Unwilling(str(error)) from None
        raise Unreachable(f'{connection._phase}:{port} {error or type(error).__name__}') from None
    except ValueError:
        return None
    finally:
        connection.close()


def receiver_name(address, port, scope, context):
    identity = receiver_identity(address, port, scope, context)
    return identity[0] if identity else None


def find_receivers(browser, scope, context, wanted, seconds):
    """{name: (address, port)} of the receivers that answer with a name. Stops
    at the first whose name contains `wanted`, if that is given."""
    named = {}
    attempts = {}
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        for instance, (address, port) in browser.poll().items():
            if attempts.get(instance, 0) >= CONNECT_ATTEMPTS:
                continue
            try:
                name = receiver_name(address, port, scope, context)
            except Unwilling:
                attempts[instance] = CONNECT_ATTEMPTS
                logging.info('a receiver at %s refuses this computer\'s certificate: it '
                             'probably takes files from its contacts only', address)
                continue
            except Unreachable as error:
                attempts[instance] = attempts.get(instance, 0) + 1
                logging.info('a receiver at %s does not answer yet: %s', address, error)
                continue
            attempts[instance] = CONNECT_ATTEMPTS
            if name is None:
                logging.info('a receiver at %s is visible to its contacts only', address)
                continue
            logging.info('found %s', name)
            named[name] = (address, port)
            if wanted and wanted.lower() in name.lower():
                return {name: (address, port)}
            deadline = min(deadline, time.monotonic() + SETTLE_SECONDS)
    return named


def choose(named, wanted):
    if wanted:
        named = {name: where for name, where in named.items()
                 if wanted.lower() in name.lower()}
    if not named:
        raise SystemExit('no receiver found: on the iPhone set AirDrop to '
                         '"Everyone for 10 Minutes" and keep its screen on')
    if len(named) > 1:
        raise SystemExit('several receivers: pick one with --to: ' + ', '.join(sorted(named)))
    return next(iter(named.items()))


def ask_body(sender_name, files, transfer_id):
    """The request to send, with the keys an iPhone's own has, less its Apple
    identity and its preview picture."""
    return {
        'TransferID': {'id': transfer_id},
        'TransferType': {'files': {}},
        'SenderID': secrets.token_hex(6),
        'BundleID': 'com.apple.finder',
        'SenderComputerName': sender_name,
        'SenderModelName': DEFAULT_MODEL,
        **nekodrop_identity.sender_extra(),
        'Items': [],
        'Files': [{
            'FileName': file.name,
            'FileType': UNIFORM_TYPES.get(os.path.splitext(file.name)[1].lower(),
                                          DEFAULT_UNIFORM_TYPE),
            'FileSize': file.size,
            'FileBomPath': f'./{file.name}',
            'FileIsDirectory': False,
            'ShouldConvertMediaFormats': False,
        } for file in files],
        'ConvertMediaFormats': False,
    }


def _blocks(path):
    with open(path, 'rb', buffering=4 * MIB) as source:
        while block := source.read(IO_BLOCK_BYTES):
            yield block


def _members(files):
    # An iPhone's archive starts with the folder its files are named in.
    yield '.', cpio.DIRECTORY_MODE, 0, time.time(), ()
    for file in files:
        yield f'./{file.name}', cpio.FILE_MODE, file.size, file.mtime, _blocks(file.path)


def _archive(files, progress):
    for piece in cpio.write_archive(_members(files)):
        progress.note(len(piece))
        yield piece


def archive_body(files, progress):
    """The upload: the cpio archive of the files, in DVZip blocks."""
    return transfer.encode_dvzip(_archive(files, progress))


def archive_bytes(files):
    """How long the archive of these files is, which is what a transfer's
    progress counts up to."""
    return cpio.archive_length([('.', 0)] + [(f'./{file.name}', file.size) for file in files])


SENT, DECLINED, REFUSED = 'sent', 'declined', 'refused'


def deliver(address, port, scope, context, sender_name, files, watch=None):
    """Ask the receiver, and upload once its owner accepts. Returns SENT,
    DECLINED, or REFUSED for an upload the receiver did not take."""
    watch = watch or Watch()
    connection = Connection(address, port, scope, context, ASK_SECONDS)
    try:
        transfer_id = str(uuid.uuid4()).upper()
        connection.connect()
        watch.connected(connection)
        status, answer = post_plist(connection, '/Ask',
                                    ask_body(sender_name, files, transfer_id))
        logging.debug('answer to the ask: status %d, %s', status, outline(answer))
        if status != 200:
            logging.warning('declined (status %d)', status)
            return DECLINED
        total = sum(file.size for file in files)
        logging.info('accepted; sending %d file(s), %.1f MB', len(files), total / MIB)
        watch.accepted(total)
        connection.sock.settimeout(UPLOAD_IDLE_SECONDS)
        progress = Progress(total, watch)
        # The receiver ties the upload to what it accepted by the transfer's
        # identifier.
        connection.request('POST', '/Upload', body=archive_body(files, progress),
                           headers={**HEADERS, 'TotalBytes': str(total),
                                    'Content-Type': 'application/x-dvzip',
                                    'TransferID': transfer_id},
                           encode_chunked=True)
        watch.uploaded()
        response = connection.getresponse()
        response.read()
        if response.status != 200:
            logging.warning('the receiver refused the upload (status %d)', response.status)
            return REFUSED
        logging.info('sent, at %.1f MB/s', progress.rate())
        return SENT
    finally:
        connection.close()


def deliver_urls(address, port, scope, context, sender_name, urls, watch=None):
    """Ask the receiver to accept native web link(s); AirDrop completes on
    /Ask HTTP 200 with no /Upload. Returns SENT or DECLINED."""
    watch = watch or Watch()
    connection = Connection(address, port, scope, context, ASK_SECONDS)
    try:
        transfer_id = str(uuid.uuid4()).upper()
        connection.connect()
        watch.connected(connection)
        status, answer = post_plist(connection, '/Ask',
                                    link_ask_body(sender_name, urls, transfer_id))
        logging.debug('answer to the link ask: status %d, %s', status, outline(answer))
        if status != 200:
            logging.warning('link declined (status %d)', status)
            return DECLINED
        logging.info('link accepted (%d url(s))', len(urls))
        watch.accepted(0)
        return SENT
    finally:
        connection.close()


def send(address, port, scope, context, sender_name, files):
    """Whether the files went through."""
    return deliver(address, port, scope, context, sender_name, files) == SENT


def parse_args(argv):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('files', nargs='+', help='the files to send')
    parser.add_argument('--to', help='part of the receiver\'s name, when several answer')
    parser.add_argument('--name', default=socket.gethostname().split('.')[0],
                        help='the name the receiver sees (default: the computer name)')
    parser.add_argument('--search', type=int, default=DEFAULT_SEARCH_SECONDS,
                        help='how many seconds to look for receivers')
    parser.add_argument('--trace', action='store_true',
                        help='also print what the receiver answers')
    parser.add_argument('--no-beacon', action='store_true',
                        help='do not advertise over Bluetooth')
    parser.add_argument('--iface', default=DEFAULT_INTERFACE)
    parser.add_argument('--keys', default=identity.default_keys_dir(),
                        help='directory holding the TLS certificate and key')
    return parser.parse_args(argv)


def run(settings, files, context, scope):
    browser = mdns.Browser(SERVICE_TYPE, scope)
    try:
        named = find_receivers(browser, scope, context, settings.to, settings.search)
        if not named:
            logging.info('%d mDNS answers came in over AWDL', browser.heard)
    finally:
        browser.close()
    name, (address, port) = choose(named, settings.to)
    logging.info('asking %s; accept on the device', name)
    try:
        return send(address, port, scope, context, settings.name, files)
    except TimeoutError:
        logging.warning('%s did not answer in time', name)
    except (OSError, http.client.HTTPException) as error:
        logging.warning('the connection to %s broke: %s', name, error or type(error).__name__)
    return False


def main(argv=None):
    settings = parse_args(argv)
    logging.basicConfig(level=logging.DEBUG if settings.trace else logging.INFO,
                        stream=sys.stdout,
                        format='%(asctime)s %(levelname)s %(message)s')
    files = outgoing(settings.files)
    try:
        context = client_context(settings.keys)
    except identity.IdentityError as error:
        raise SystemExit(str(error)) from None
    found = netif.wait_for_interface(settings.iface, INTERFACE_WAIT_SECONDS)
    if not found:
        raise SystemExit(f'interface {settings.iface} is not up: start '
                         'scripts\\awdl-run.ps1 first')
    scope, _ = found
    if settings.no_beacon:
        return 0 if run(settings, files, context, scope) else 1
    with Beacon():
        return 0 if run(settings, files, context, scope) else 1


if __name__ == '__main__':
    sys.exit(main())
