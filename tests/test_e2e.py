"""Real Chromium + relay + native host integration on loopback.

Run with the relay Python environment: python tests/test_e2e.py
Only a synthetic screen is sent; native --test-source disables SendInput.
No external service, browser profile, account, or existing host is used.
"""
from pathlib import Path
import argparse
import json
import os
import shutil
import socket
import subprocess
import sys
import tempfile
import time
import uuid
from urllib.request import urlopen
import websocket

ROOT = Path(__file__).resolve().parents[1]
HOST = ROOT / 'native/RemoteControlHost/bin/Release/net10.0-windows/RemoteControlHost.dll'
CHROME = Path(r'C:\Program Files\Google\Chrome\Application\chrome.exe')
FLAGS = subprocess.CREATE_NO_WINDOW if os.name == 'nt' else 0
if hasattr(sys.stdout, 'reconfigure'):
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')

def free_port():
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        return listener.getsockname()[1]

def wait_for(run, timeout=30):
    deadline = time.monotonic() + timeout
    last_error = None
    while time.monotonic() < deadline:
        try:
            result = run()
            if result:
                return result
        except Exception as exc:
            last_error = exc
        time.sleep(.15)
    raise TimeoutError(str(last_error or 'Condition was not met'))

def get_json(url):
    with urlopen(url, timeout=2) as response:
        return json.load(response)

def stop_process(process):
    if process.poll() is not None:
        return
    if os.name == 'nt':
        subprocess.run(['taskkill', '/PID', str(process.pid), '/T', '/F'], stdout=subprocess.DEVNULL,
                       stderr=subprocess.DEVNULL, creationflags=FLAGS, timeout=15)
    else:
        process.terminate()
    try: process.wait(timeout=10)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=10)

def ensure_opaque_helper(host_path):
    helper = host_path.parent / 'opaque-server.exe'
    if helper.is_file():
        return
    is_x86 = any(part.lower() in ('x86', 'win-x86') for part in host_path.parts)
    target = 'i686-pc-windows-msvc' if is_x86 else 'x86_64-pc-windows-msvc'
    source = ROOT / 'native' / 'OpaqueServer' / 'target' / target / 'release' / 'remote-control-opaque-server.exe'
    if not source.is_file():
        cargo = shutil.which('cargo')
        if not cargo:
            raise FileNotFoundError(f'Missing OPAQUE helper for {target}; build it with Rust and cargo.')
        subprocess.run(
            [cargo, 'build', '--locked', '--release', '--manifest-path',
             str(ROOT / 'native' / 'OpaqueServer' / 'Cargo.toml'), '--target', target],
            cwd=ROOT, check=True,
        )
    shutil.copy2(source, helper)

class DevTools:
    def __init__(self, url):
        self.socket = websocket.create_connection(url, timeout=35, suppress_origin=True)
        self.sequence = 0
    def call(self, method, params):
        self.sequence += 1
        self.socket.send(json.dumps(dict(id=self.sequence, method=method, params=params)))
        while True:
            response = json.loads(self.socket.recv())
            if response.get('id') == self.sequence:
                if 'error' in response:
                    raise RuntimeError(response['error'])
                return response.get('result', {})
    def js(self, expression):
        result = self.call('Runtime.evaluate', dict(expression=expression, awaitPromise=True, returnByValue=True))
        if 'exceptionDetails' in result:
            raise RuntimeError(json.dumps(result['exceptionDetails']))
        return result.get('result', {}).get('value')

def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--loss', action='store_true', help='Drop every 40th initial video packet and verify NACK recovery')
    parser.add_argument('--audio', action='store_true', help='Also verify real system loopback audio reaches the local browser')
    parser.add_argument('--encoder', default='software')
    parser.add_argument('--host', type=Path, default=HOST, help='Native host DLL or published self-contained EXE')
    args = parser.parse_args()
    args.host = args.host.resolve()
    assert args.host.exists(), 'Build the native host in Release first'
    ensure_opaque_helper(args.host)
    is_x86 = any(part.lower() in ('x86', 'win-x86') for part in args.host.parts)
    ffmpeg_candidates = [
        args.host.parent / 'ffmpeg.exe',
        ROOT / 'release' / 'RemoteControlHost' / ('x86' if is_x86 else '') / 'ffmpeg.exe',
        ROOT / 'tools' / ('ffmpeg-x86' if is_x86 else 'ffmpeg-x64') / 'bin' / 'ffmpeg.exe',
    ]
    ffmpeg_path = shutil.which('ffmpeg') or next(
        (str(path) for path in ffmpeg_candidates if path.is_file()), None)
    if not ffmpeg_path:
        raise FileNotFoundError('The E2E test requires an FFmpeg executable matching the host architecture.')
    host_command = (['dotnet', str(args.host)] if args.host.suffix.lower() == '.dll' else [str(args.host)])
    assert CHROME.exists(), 'Set CHROME in this test to an installed Chromium browser'
    build = ROOT / '.build'
    build.mkdir(exist_ok=True)
    port, debug_port = free_port(), free_port()
    url = f'http://127.0.0.1:{port}'
    host_id = 'integration-' + uuid.uuid4().hex
    host_password = 'e2e connection password'
    env = dict(os.environ, PORT=str(port), HOST='127.0.0.1', RTC_ICE_SERVERS='[]',
               RTC_SECRET_KEY='local-integration-test-secret', RTC_TURN_URLS='', RTC_HOST_REGISTRATION_TOKEN='',
               RTC_TRUST_PROXY='0', RTC_SECURE_COOKIES='0', PYTHONIOENCODING='utf-8')
    invitation_result = subprocess.run(
        [*host_command, '--relay', url, '--id', host_id, '--password', host_password,
         '--test-create-invitation', '--test-no-owner-approval'],
        cwd=ROOT, env=env, capture_output=True, text=True, timeout=30,
    )
    assert invitation_result.returncode == 0, invitation_result.stderr
    invitation_code = invitation_result.stdout.strip().splitlines()[-1]
    assert invitation_code, 'Host did not create an invitation for the integration test'
    processes = []
    logs = []
    report = {}
    try:
        with tempfile.TemporaryDirectory(prefix='e2e-', dir=build, ignore_cleanup_errors=True) as profile:
            for label, command in (
                ('relay', [sys.executable, '-u', str(ROOT / 'web_server.py')]),
                ('host', [*host_command, '--relay', url, '--id', host_id, '--password', host_password,
                          '--no-tray', '--test-source', '--encoder', args.encoder,
                          '--ffmpeg', ffmpeg_path]
                 + (['--test-drop-every', '40'] if args.loss else []) + (['--audio'] if args.audio else [])),
                ('chrome', [str(CHROME), '--headless=new', '--no-first-run', '--disable-background-networking',
                            '--autoplay-policy=no-user-gesture-required', f'--user-data-dir={profile}',
                            f'--remote-debugging-port={debug_port}', 'about:blank']),
            ):
                log = open(build / f'e2e-{label}.log', 'w', encoding='utf-8')
                logs.append(log)
                process = subprocess.Popen(command, cwd=ROOT, env=env, stdout=log, stderr=subprocess.STDOUT, creationflags=FLAGS)
                processes.append(process)
                if label == 'relay': wait_for(lambda: get_json(url + '/healthz'))
                if label == 'host': time.sleep(2)
            target = wait_for(lambda: next((x for x in get_json(f'http://127.0.0.1:{debug_port}/json/list') if x['type'] == 'page'), None))
            dev = DevTools(target['webSocketDebuggerUrl'])
            # External fonts/icons are decorative; test with no external requests.
            dev.call('Network.enable', {})
            dev.call('Network.setBlockedURLs', {'urls': ['https://*', 'http://fonts.*']})
            dev.call('Page.navigate', {'url': url + '/#invite=' + invitation_code})
            wait_for(lambda: dev.js("typeof socket !== 'undefined' && socket.connected"))
            dev.js(f"document.getElementById('hostPassword').value={json.dumps(host_password)}")
            dev.js("window.__failures=[];window.__originalFail=failWebRTCConnection;failWebRTCConnection=(...args)=>{__failures.push(args);return __originalFail(...args);}")
            dev.js("socket.on('webrtc_answer',data=>window.__answer=data.answer);true")
            dev.js("document.getElementById('invitationForm').dispatchEvent(new Event('submit',{bubbles:true,cancelable:true}))")
            try:
                wait_for(lambda: dev.js("webrtcReady && pointerChannel?.readyState === 'open'"), 25)
            except Exception:
                print('Browser failure:', dev.js("({failures:__failures,notice:appNotice.textContent,overlay:connectionOverlayText.textContent})"))
                print('SDP answer:', dev.js("window.__answer"))
                raise
            try:
                wait_for(lambda: dev.js("document.getElementById('remoteVideo').videoWidth > 0 && document.getElementById('remoteVideo').getVideoPlaybackQuality().totalVideoFrames > 30"), 30)
            except Exception:
                print('Video failure state:', dev.js("webrtcPeer?.getStats().then(r=>({inbound:Array.from(r.values()).filter(x=>x.type==='inbound-rtp'),state:remoteVideo.readyState,width:remoteVideo.videoWidth,frames:remoteVideo.getVideoPlaybackQuality().totalVideoFrames,answer:window.__answer}))"))
                raise
            report['firstVideo'] = dev.js("({width:remoteVideo.videoWidth,height:remoteVideo.videoHeight,frames:remoteVideo.getVideoPlaybackQuality().totalVideoFrames,encoder:latestHostInfo?.encoder})")
            assert report['firstVideo']['encoder'] not in (None, 'starting'), report
            report['input'] = dev.js("""new Promise((resolve,reject)=>{
                const timeout=setTimeout(()=>reject(Error('No input acknowledgement')),3000);
                webrtcChannel.addEventListener('message',function receive(e){const p=JSON.parse(e.data);if(p.type==='pong'&&p.id==='input-proof'){
                    webrtcChannel.removeEventListener('message',receive);clearTimeout(timeout);resolve(p);}});
                sendCommand({type:'key_down',code:'ControlLeft'});sendCommand({type:'key_down',code:'KeyA'});
                sendCommand({type:'key_up',code:'KeyA'});sendCommand({type:'key_up',code:'ControlLeft'});
                sendCommand({type:'mouse_move',x:.4,y:.2,normalized:true});
                sendCommand({type:'mouse_click',button:'left',x:.4,y:.2,normalized:true});releaseAllInputs();
                sendCommand({type:'ping',id:'input-proof'});
            })""")
            assert report['input']['acceptedCommands'] >= 6, report
            dev.js("setQualityProfile('low'); setStreamSetting('fps',60)")
            wait_for(lambda: dev.js("latestHostInfo?.fps === 60 && latestHostInfo?.bitrateKbps === 2500"), 20)
            time.sleep(4)
            report['stats'] = dev.js("webrtcPeer.getStats().then(r=>({inbound:Array.from(r.values()).filter(s=>s.type==='inbound-rtp'),display:{fps:statFps.textContent,mbps:statMbps.textContent,rtt:statRtt.textContent,route:statRoute.textContent}}))")
            inbound = next(x for x in report['stats']['inbound'] if x.get('kind') == 'video')
            assert inbound.get('framesDecoded', 0) > 100, report
            if args.loss:
                assert inbound.get('nackCount', 0) > 0, 'Browser did not request lost RTP packets'
                assert report['input']['recoveredPackets'] > 0, 'Host did not recover lost RTP packets'
            if args.audio:
                audio = next(x for x in report['stats']['inbound'] if x.get('kind') == 'audio')
                assert audio.get('totalSamplesReceived', 0) > 48000, 'No decoded audio received'
            assert float(report['stats']['display']['fps'].split()[0]) >= 15, report
            dev.js("toggleHostDataSending()")
            time.sleep(1)
            paused = dev.js("remoteVideo.getVideoPlaybackQuality().totalVideoFrames")
            time.sleep(1)
            assert dev.js("remoteVideo.getVideoPlaybackQuality().totalVideoFrames") <= paused + 2, 'Pause kept streaming'
            dev.js("toggleHostDataSending()")
            wait_for(lambda: dev.js(f"remoteVideo.getVideoPlaybackQuality().totalVideoFrames > {paused + 15}"), 15)
            old_session = dev.js('activeSessionId')
            dev.js('disconnectAndBack()')
            wait_for(lambda: dev.js('webrtcPeer === null && activeSessionId === null'))
            time.sleep(.5)
            dev.js("document.getElementById('invitationForm').dispatchEvent(new Event('submit',{bubbles:true,cancelable:true}))")
            wait_for(lambda: dev.js('webrtcReady'), 30)
            assert dev.js('activeSessionId') != old_session, 'Reconnect reused nonce'
            wait_for(lambda: dev.js('remoteVideo.videoWidth > 0'), 15)
            report['reconnect'] = 'passed with a new session nonce and video'
            dev.js('disconnectAndBack()')
            dev.socket.close()
            report['configuration'] = dict(vars(args), host=str(args.host))
            (build / ('e2e-loss-result.json' if args.loss else 'e2e-result.json')).write_text(json.dumps(report, indent=2), encoding='utf-8')
            for process in reversed(processes):
                stop_process(process)
            processes.clear()
        report['configuration'] = dict(vars(args), host=str(args.host))
        (build / ('e2e-loss-result.json' if args.loss else 'e2e-result.json')).write_text(json.dumps(report, indent=2), encoding='utf-8')
        print(json.dumps(report, indent=2))
        print('PASS: real browser H264 decode, input acknowledgement, settings, pause/resume, disconnect/reconnect.')
    finally:
        for process in reversed(processes):
            stop_process(process)
        for log in logs: log.close()
        if processes:
            for name in ('host', 'relay', 'chrome'):
                print(f'{name} log:', (build / f'e2e-{name}.log').read_text(encoding='utf-8', errors='replace')[-6000:])

if __name__ == '__main__':
    main()
