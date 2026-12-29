"""A throwaway Ollama on a spare port is taken over by the gate. Never touches the normal Ollama."""
import json, os, subprocess, sys, tempfile, time, urllib.request
H = os.path.dirname(os.path.abspath(__file__)); d = tempfile.mkdtemp(prefix='gate-take-')
key = 'project:' + os.path.dirname(H).lower()
json.dump({'Enabled': False, 'NewApps': 0, 'ProjectFolders': [os.path.dirname(os.path.dirname(H))], 'Apps': [{'Key': key, 'Name': 'Tester', 'Path': '', 'Access': 'Allow'}]}, open(d + '/rules.json', 'w'))
def get(port, path):
    try: return urllib.request.urlopen(f'http://127.0.0.1:{port}{path}', timeout=3).read().decode()
    except OSError as e: return repr(e)
def wait(f, s=30):
    end = time.time() + s
    while time.time() < end:
        if f(): return True
        time.sleep(.1)
    return False
o = subprocess.Popen([os.path.join(os.environ['LOCALAPPDATA'], 'Programs', 'Ollama', 'ollama.exe'), 'serve'], env={**os.environ, 'OLLAMA_HOST': '127.0.0.1:11554'}, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
g = None
try:
    a = wait(lambda: 'version' in get(11554, '/api/version')); t = time.time()
    g = subprocess.Popen([os.environ.get('LATCH_EXE') or os.path.join(H, '..', 'app', 'Latch.exe'), '--public', '11554', '--private', '11555', '--data', d, '--on'])
    b = wait(lambda: '"access":"allowed"' in get(11554, '/latch/status'))
    c = wait(lambda: 'qwen3' in get(11554, '/api/tags'))
    print('ALL PASSED' if a and b and c and o.poll() is not None else 'FAILED', a, b, c, o.poll(), f'{time.time() - t:.1f} s to switch over')
finally:
    if g: g.kill()
    if o.poll() is None: o.kill()
