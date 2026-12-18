#!/usr/bin/env python3
"""Exercise released installers and the prepared candidate on disposable CI accounts."""
import hashlib
import http.client
import json
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
import sys
import tempfile
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]
WINDOWS = sys.platform == 'win32'
HOME_URL = 'https://example.test/preserved'


def read(path):
    return json.loads(path.read_text(encoding='utf-8-sig'))


def install(package, install_dir, version):
    if WINDOWS:
        subprocess.run([package, '/VERYSILENT', '/SP-', '/NORESTART', f'/DIR={install_dir}'],
                       check=True, timeout=120)
        exe = install_dir / 'YTray.exe'
        report = install_dir.parent / f'{version}.json'
        subprocess.run([exe, '--verify-standalone', report], check=True, timeout=45)
        assert read(report)['version'] == version
        return exe

    mount = install_dir.parent / 'mount'
    mount.mkdir(exist_ok=True)
    subprocess.run(['hdiutil', 'attach', package, '-mountpoint', mount, '-nobrowse', '-readonly'], check=True)
    try:
        app = install_dir / 'YTray.app'
        if app.exists():
            app.rename(install_dir / 'Previous.app')
        subprocess.run(['ditto', mount / 'YTray.app', app], check=True)
        info = plistlib.loads((app / 'Contents/Info.plist').read_bytes())
        assert info['CFBundleShortVersionString'] == version
        return app / 'Contents/MacOS/YTray'
    finally:
        subprocess.run(['hdiutil', 'detach', mount], check=True)


def rpc(method, params):
    conn = http.client.HTTPConnection('127.0.0.1', 19222, timeout=5)
    try:
        body = dict(jsonrpc='2.0', method=method, params=params)
        if not method.startswith('notifications/'):
            body['id'] = 1
        conn.request('POST', '/mcp', json.dumps(body), {'Content-Type': 'application/json',
                     'Accept': 'application/json, text/event-stream', 'MCP-Protocol-Version': '2025-11-25'})
        response = conn.getresponse()
        data = response.read()
        if 'id' in body:
            assert response.status == 200, response.status
            return json.loads(data)['result']
        assert response.status in (200, 202)
    finally:
        conn.close()


def check_app(exe, data, instance_id, expected_extension):
    process = subprocess.Popen([exe])
    try:
        deadline = time.monotonic() + 60
        while True:
            assert process.poll() is None, f'{exe.name} exited during startup'
            try:
                hello = rpc('initialize', dict(protocolVersion='2025-11-25', capabilities={},
                            clientInfo=dict(name='upgrade-test', version='1')))
                assert 'serverInfo' in hello
                break
            except OSError:
                if time.monotonic() >= deadline:
                    raise
                time.sleep(.25)
        rpc('notifications/initialized', {})
        result = rpc('tools/call', dict(name='list_browser_instances', arguments={'include_history': True}))
        instances = json.loads(result['content'][0]['text'])['instances']
        assert any(i['id'].lower() == instance_id and i['start_url'] == HOME_URL for i in instances)
        state = read(data / 'state.json')
        settings = state['Settings' if WINDOWS else 'settings']
        assert settings['HomeURL' if WINDOWS else 'homeURL'] == HOME_URL
        plugins = state['Plugins' if WINDOWS else 'plugins']
        plugin, = [{k.lower(): v for k, v in item.items()} for item in plugins]
        assert plugin['version'] == expected_extension, plugin['version']
        assert read(Path(plugin['path']) / 'manifest.json')['version'] == expected_extension
        return plugin['id']
    finally:
        if process.poll() is None:
            process.terminate()
        process.wait(timeout=30)


def upgrade(root, data, package, baseline):
    version = baseline['version']
    old = root / f'YTray-{version}-{package}'
    url = f"https://github.com/yaklang/ytray/releases/download/{baseline['tag']}/{old.name}"
    subprocess.run(['curl.exe' if WINDOWS else 'curl', '-fsSL', '--retry', '3', url, '-o', old], check=True)
    assert hashlib.sha256(old.read_bytes()).hexdigest() == baseline['sha256'][package]
    candidate = read(ROOT / 'dist/manifest.json')
    new = ROOT / 'dist' / f"YTray-{candidate['version']}-{package}"
    asset = next(a for a in candidate['assets'] if a['filename'] == new.name)
    assert hashlib.sha256(new.read_bytes()).hexdigest() == asset['sha256']

    install_dir = root / 'app'
    install_dir.mkdir()
    first = install(old, install_dir, version)
    instance_id = str(uuid.uuid4())
    profile = data / 'Profiles' / instance_id
    profile.mkdir(parents=True)
    marker = profile / 'upgrade.txt'
    marker.write_text(instance_id)
    instance = dict(id=instance_id, name='Upgrade fixture', runtimeID=str(uuid.uuid4()), runtimeName='Fixture',
                    mode='quick', processID=0, debugPort=0, profilePath=str(profile), startURL=HOME_URL,
                    startedAt='2026-01-01T00:00:00Z', status='stopped')
    if WINDOWS:
        instance.update(mode=0, status=1)
        state = dict(Instances=[instance], Settings=dict(HomeURL=HOME_URL, McpAutoStart=True,
                     LaunchAtLoginSetupCompleted=True, CheckForAppUpdates=False))
    else:
        state = dict(instances=[instance], runtimes=[], plugins=[], settings=dict(homeURL=HOME_URL, mcpAutoStart=True))
    (data / 'state.json').write_text(json.dumps(state), encoding='utf-8')
    original = check_app(first, data, instance_id, baseline['extension'])
    print(f"Baseline {version}, extension {baseline['extension']} and MCP verified", flush=True)
    second = install(new, install_dir, candidate['version'])
    if not WINDOWS:
        assert plistlib.loads((second.parents[1] / 'Info.plist').read_bytes())['CFBundleVersion'] == str(candidate['build_number'])
    updated = check_app(second, data, instance_id, candidate['plugin']['version'])
    assert original == updated and marker.read_text() == instance_id
    print(f"{package}: {version} -> {candidate['version']}, extension {candidate['plugin']['version']}, "
          "plugin identity, settings, profile, instance history and MCP verified", flush=True)
    if WINDOWS:
        subprocess.run([install_dir / 'unins000.exe', '/VERYSILENT', '/NORESTART'], check=True, timeout=120)


if __name__ == '__main__':
    if not __debug__ or os.environ.get('RUNNER_ENVIRONMENT') != 'github-hosted':
        raise SystemExit('Only run on disposable GitHub-hosted runners with assertions enabled')
    base = Path(os.environ['LOCALAPPDATA']) if WINDOWS else Path.home() / 'Library/Application Support'
    directory = base / 'YTray'
    if directory.exists():
        raise SystemExit('Upgrade tests require a fresh account')
    for release in read(ROOT / 'script/fixtures/upgrade-baselines.json'):
        with tempfile.TemporaryDirectory() as work:
            upgrade(Path(work), directory, sys.argv[1], release)
            shutil.rmtree(directory)
