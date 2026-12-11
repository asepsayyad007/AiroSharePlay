$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

& (Join-Path $PSScriptRoot 'build.ps1') -Configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Running AiroSharePlay.Tests..."
dotnet run --project (Join-Path $root 'tests\AiroSharePlay.Tests\AiroSharePlay.Tests.csproj') -c Release --no-build --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Running AirPlay bridge selftest + GOP replay test..."
$py = "C:\Program Files\nekodrop\python\python.exe"
if (-not (Test-Path $py)) { $py = "python" }
& $py -I -X utf8 -u (Join-Path $root 'dist\engines\airplay\airplay-bridge.py') --selftest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

& $py -X utf8 -c @"
import socket, sys, time
sys.path.insert(0, r'$(Join-Path $root 'dist\engines\airplay')')
from viewer_server import ViewerServer, _read_ws_frame

vs = ViewerServer(static_dir=r'$(Join-Path $root 'dist\engines\airplay')', want_port=48973)
p = vs.start()
vs.send_json({'t': 'mode', 'mirroring': True, 'name': 'iPhone'})
vs.send_json({'t': 'config', 'codec': 'avc1.42c01f', 'avcC': 'AAAA'})
vs.send_video_frame(True, b'IDR')
vs.send_video_frame(False, b'P1')

ws = socket.create_connection(('127.0.0.1', p), timeout=2)
ws.sendall(b'GET /ws HTTP/1.1\r\nHost: 127.0.0.1\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n')
hdr = b''
while b'\r\n\r\n' not in hdr:
    hdr += ws.recv(1)
frames = [_read_ws_frame(ws)[1] for _ in range(4)]
assert frames[2] == b'\x02\x01IDR' and frames[3] == b'\x02\x00P1', frames
ws.close(); vs.stop()
print('PASS: AirPlay GOP replay')
"@
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Running AiroSharePlay UI self-test..."
& (Join-Path $root 'dist\AiroSharePlay.exe') --ui-selftest 2>&1 | Write-Output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "ALL_AIROSHAREPLAY_TESTS_OK"
