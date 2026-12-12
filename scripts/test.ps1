$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

& (Join-Path $PSScriptRoot 'build.ps1') -Configuration Release
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Running AirPlay bridge selftest (warms bundled Python)..."
$py = Join-Path $root 'dist\python\python.exe'
if (-not (Test-Path $py)) { $py = "python" }
& $py -I -X utf8 -u (Join-Path $root 'dist\engines\airplay\airplay-bridge.py') --selftest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Running AiroSharePlay.Tests..."
dotnet run --project (Join-Path $root 'tests\AiroSharePlay.Tests\AiroSharePlay.Tests.csproj') -c Release --no-build --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "Running AiroSharePlayService self-test..."
& (Join-Path $root 'dist\AiroSharePlayService.exe') --selftest
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
if (-not (Test-Path (Join-Path $root 'dist\engines\airdrop\engine.py'))) {
    throw "Missing staged dist\engines\airdrop\engine.py"
}
if (-not (Test-Path (Join-Path $root 'dist\engines\scripts\airdrop-beacon.ps1'))) {
    throw "Missing staged dist\engines\scripts\airdrop-beacon.ps1"
}
foreach ($scFile in @('Send to PC.shortcut', 'Copy from PC.shortcut')) {
    if (-not (Test-Path (Join-Path $root "dist\shortcuts\$scFile"))) {
        throw "Missing staged dist\shortcuts\$scFile"
    }
}
if (Test-Path (Join-Path $root 'dist\pydeps\cryptography')) {
    & $py -I -X utf8 -c "import sys; sys.path.insert(0, r'$(Join-Path $root 'dist\pydeps')'); sys.path.insert(0, r'$(Join-Path $root 'dist\engines\airdrop')'); import engine; print('PASS: AirDrop engine import')"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

& $py -X utf8 -c @"
import socket, sys, time, urllib.request
sys.path.insert(0, r'$(Join-Path $root 'dist\engines\airplay')')
from viewer_server import ViewerServer, _read_ws_frame

stopped = []
vs = ViewerServer(static_dir=r'$(Join-Path $root 'dist\engines\airplay')', want_port=48973, on_control=lambda m: stopped.append(m))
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
req = urllib.request.Request(f'http://127.0.0.1:{p}/stop', method='POST', data=b'')
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
with opener.open(req, timeout=2) as resp:
    assert resp.status == 204
assert stopped == [{'t': 'stop'}], stopped
ws.close(); vs.stop()
print('PASS: AirPlay GOP replay + POST /stop')
"@
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Running AiroSharePlay UI self-test..."
& (Join-Path $root 'dist\AiroSharePlay.exe') --ui-selftest 2>&1 | Write-Output
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "ALL_AIROSHAREPLAY_TESTS_OK"
