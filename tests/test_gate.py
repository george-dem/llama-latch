"""Tests Latch on spare ports with throwaway data. Never touches the normal Ollama.
   py -3.14 test_gate.py          rules, streaming, identity and window (pretend Ollama)
   py -3.14 test_gate.py host     starting, restarting and cleaning up a real Ollama (loads no model)"""
import http.client, http.server, json, os, subprocess, sys, tempfile, threading, time
HERE = os.path.dirname(os.path.abspath(__file__)); EXE = os.environ.get('LATCH_EXE') or os.path.join(HERE, '..', 'app', 'Latch.exe')   # LATCH_EXE: test a build before installing it
ME = 'project:' + os.path.dirname(HERE).lower()
MODE = sys.argv[1] if len(sys.argv) > 1 else 'rules'
PUB, PRIV = (11544, 11545) if MODE == 'rules' else (11548, 11549)
DATA = tempfile.mkdtemp(prefix='gate-test-'); fails = 0

def check(name, ok, extra=''):
    global fails; fails += not ok; print('PASS' if ok else 'FAIL', name, '' if ok else extra, flush=True)

def call(method='GET', path='/api/tags', body=None, headers=None, timeout=60):
    c = http.client.HTTPConnection('127.0.0.1', PUB, timeout=timeout)
    c.request(method, path, json.dumps(body) if body is not None else None, headers or {}); r = c.getresponse(); d = r.read(); c.close()
    return r.status, dict(r.getheaders()), d

def wait(f, s=20):
    end = time.time() + s
    while time.time() < end:
        try:
            if f(): return True
        except OSError: pass
        time.sleep(.1)
    return False

def ui(name, action, value=None):   # presses a control in the test copy's window, by its accessible name
    ps = f'''Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes
$A=[System.Windows.Automation.AutomationElement]; $S=[System.Windows.Automation.TreeScope]
$w=$A::RootElement.FindAll($S::Children,(New-Object System.Windows.Automation.PropertyCondition($A::ProcessIdProperty,{gate.pid})))
foreach($x in $w){{ $e=$x.FindFirst($S::Descendants,(New-Object System.Windows.Automation.PropertyCondition($A::NameProperty,'{name}')))
 if($e){{ $e.GetCurrentPattern([System.Windows.Automation.{action}Pattern]::Pattern).{dict(Toggle='Toggle', Invoke='Invoke', SelectionItem='Select', RangeValue='SetValue')[action]}({'' if value is None else value}); 'ok'; break }} }}'''
    return 'ok' in subprocess.run(['powershell', '-NoProfile', '-Command', ps], capture_output=True, text=True).stdout

class Fake(http.server.BaseHTTPRequestHandler):
    protocol_version = 'HTTP/1.1'; seen = {}; gone = threading.Event()
    def log_message(self, *a): pass
    def send(self, b):
        self.send_response(200); self.send_header('Content-Type', 'application/json'); self.send_header('Content-Length', str(len(b))); self.end_headers(); self.wfile.write(b)
    def do_GET(self):
        Fake.seen = {'path': self.path, 'host': self.headers['Host'], 'x': self.headers['X-Test']}
        if 'releases' in self.path: return self.send(b'{"tag_name":"v9.9.9","html_url":"https://github.com/test/latch/releases/tag/v9.9.9"}')
        self.send(b'{"models":[]}' if self.path == '/api/ps' else b'{"models":[{"name":"alpha:1b","size":5200000000,"details":{"parameter_size":"8.2B"}},{"name":"beta:latest","size":1300000000}]}')
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])) or b'{}')
        if body.get('slow'):
            try:
                self.connection.settimeout(20)
                if self.connection.recv(1) == b'': Fake.gone.set()
            except TimeoutError: pass
            except OSError: Fake.gone.set()
            self.close_connection = True; return
        if body.get('stream'):
            self.send_response(200); self.send_header('Transfer-Encoding', 'chunked'); self.end_headers()
            for i in range(4):
                line = json.dumps({'message': {'content': str(i)}, 'done': i == 3, **({'total_duration': 2_000_000_000, 'prompt_eval_count': 11, 'eval_count': 7} if i == 3 else {})}).encode() + b'\n'
                self.wfile.write(b'%x\r\n%s\r\n' % (len(line), line)); self.wfile.flush(); time.sleep(.3)
            self.wfile.write(b'0\r\n\r\n'); return
        self.send(json.dumps({'echo': len(body.get('pad', '')), 'total_duration': 10**9, 'prompt_eval_count': 5, 'eval_count': 3}).encode())

def rules(): return json.load(open(os.path.join(DATA, 'rules.json'), encoding='utf-8'))
def start(): return subprocess.Popen([EXE, '--public', str(PUB), '--private', str(PRIV), '--data', DATA, '--on', '--repo', 'test/latch', '--update-api', f'http://127.0.0.1:{PRIV}'])

if MODE == 'rules':
    s = http.server.ThreadingHTTPServer(('127.0.0.1', PRIV), Fake); s.daemon_threads = True; threading.Thread(target=s.serve_forever, daemon=True).start()
    json.dump({'Enabled': True, 'NewApps': 0, 'ProjectFolders': [os.path.dirname(os.path.dirname(HERE))], 'Apps': [{'Key': ME, 'Name': 'Tester', 'Path': 'x', 'Access': 'Allow'}]}, open(os.path.join(DATA, 'rules.json'), 'w'))
gate = start()
try:
    check('gate answers', wait(lambda: call(path='/latch/status')[0] == 200))
    if MODE == 'rules':
        st = json.loads(call(path='/latch/status')[2]); check('recognised as this project', st['app'] == 'Tester' and st['access'] == 'allowed', st)
        r = call(path='/api/tags?a=1%20b', headers={'X-Test': 'hi'})
        check('request passed on intact', r[0] == 200 and Fake.seen == {'path': '/api/tags?a=1%20b', 'host': f'127.0.0.1:{PUB}', 'x': 'hi'}, Fake.seen)
        check('large body', json.loads(call('POST', '/api/chat', {'pad': 'x' * 40_000_000})[2])['echo'] == 40_000_000)
        c = http.client.HTTPConnection('127.0.0.1', PUB); c.request('POST', '/api/chat', json.dumps({'stream': True})); r = c.getresponse(); t = []
        while r.readline(): t.append(time.time())
        check('streaming arrives piece by piece', len(t) == 4 and t[3] - t[0] > .6, t)
        # several at once
        out = []; th = [threading.Thread(target=lambda: out.append(call('POST', '/api/chat', {'pad': 'a'})[0])) for _ in range(40)]
        [x.start() for x in th]; [x.join() for x in th]; check('40 at once', out == [200] * 40, out)
        # helper process started by multiprocessing counts as this app
        code = "import multiprocessing as m,http.client\ndef f(q):\n c=http.client.HTTPConnection('127.0.0.1',%d);c.request('GET','/latch/status');q.put(c.getresponse().read())\nif __name__=='__main__':\n q=m.Queue();p=m.Process(target=f,args=(q,));p.start();print(q.get().decode());p.join()" % PUB
        path = os.path.join(DATA, 'helper.py'); open(path, 'w').write(code)
        o = subprocess.run([sys.executable, path], capture_output=True, text=True, cwd=DATA); check('helper process belongs to its script', '"app":"helper.py (' in o.stdout, o)
        o = subprocess.run([sys.executable, '-m', 'helper'], capture_output=True, text=True, cwd=HERE, env={**os.environ, 'PYTHONPATH': DATA}); check('module in a project folder belongs to the project', '"app":"Tester"' in o.stdout, o)
        o = subprocess.run([sys.executable, path], capture_output=True, text=True, cwd=HERE); check('outside script run from a project folder is not the project', '"app":"helper.py (' in o.stdout, o)
        # blocking mid-answer
        res = []; th = threading.Thread(target=lambda: res.append(call('POST', '/api/chat', {'slow': 1}))); th.start(); time.sleep(1)
        check('switch in window works', ui('Access for Tester', 'RangeValue', 0)); th.join(15)
        ok = bool(res) and res[0][0] == 403 and res[0][1].get('X-Latch') == 'blocked' and json.loads(res[0][2])['reason'] == 'app'
        check('blocking stops running work with a clear reply', ok, res); check('Ollama is told to stop too', Fake.gone.wait(3))
        check('blocked for everything', call()[0] == 403 and call('POST', '/v1/chat/completions', {})[0] == 403)
        check('block is saved', next(a for a in rules()['Apps'] if a['Key'] == ME)['Access'] == 'Block')
        ui('Access for Tester', 'RangeValue', 2); check('allowed again', wait(lambda: call()[0] == 200, 5))
        ui('Access for Tester', 'RangeValue', 1); check('middle means ask', wait(lambda: next(a for a in rules()['Apps'] if a['Key'] == ME)['Access'] == 'Ask', 5))
        ui('Access for Tester', 'RangeValue', 2); check('right means allowed', wait(lambda: call()[0] == 200, 5))
        ui('Block all', 'Invoke'); wait(lambda: call()[0] == 403, 5); r = call(); check('block all', r[0] == 403 and json.loads(r[2])['reason'] == 'all', r)
        ui('Unblock all', 'Invoke'); check('unblock all', wait(lambda: call()[0] == 200, 5))
        # models
        chat = lambda m, **k: call('POST', '/api/chat', {'model': m, **k})
        why = lambda r: (r[0], json.loads(r[2]).get('reason'), json.loads(r[2]).get('model'))
        ui('Models', 'SelectionItem'); check('models listed in window', wait(lambda: ui('Allow model beta:latest', 'Toggle'), 15))
        check('model blocked for all', wait(lambda: chat('beta')[0] == 403, 5) and why(chat('beta')) == (403, 'model', 'beta:latest'))
        check('other model still works', chat('alpha:1b')[0] == 200)
        check('other spellings are caught', all(chat(m)[0] == 403 for m in ('BETA', 'beta:latest', 'library/beta', 'registry.ollama.ai/library/beta:latest')) and call('POST', '/v1/chat/completions', {'model': 'beta'})[0] == 403
              and call('POST', '/api/chat', {'model': 'alpha:1b', 'MODEL': 'beta'})[0] == 403 and call('POST', '/api/chat', ['x'])[0] == 403)
        s = lambda q='': json.loads(call(path='/latch/status' + q)[2]); check('status knows about models', s()['access'] == 'allowed' and s()['blocked_models'] == ['beta:latest'] and s('?model=beta')['access'] == 'blocked', s())
        check('model rule is saved', rules()['BlockedModels'] == ['beta:latest'])
        ui('Allow model beta:latest', 'Toggle'); check('model allowed again', wait(lambda: chat('beta')[0] == 200, 5))
        res = []; Fake.gone.clear(); th = threading.Thread(target=lambda: res.append(chat('alpha:1b', slow=1))); th.start(); time.sleep(1)
        ui('Allow alpha:1b for Tester', 'Toggle'); th.join(10)
        check('model blocked for one app stops its work', bool(res) and why(res[0]) == (403, 'model', 'alpha:1b') and Fake.gone.wait(3), res); check('that app keeps its other models', chat('beta')[0] == 200)
        ui('Allow alpha:1b for Tester', 'Toggle'); check('and is allowed again', wait(lambda: chat('alpha:1b')[0] == 200, 5)); ui('Apps', 'SelectionItem')
        # updates
        check('Updates button opens the panel', ui('Updates: 9.9.9 is available', 'Invoke')); check('checked by itself', wait(lambda: rules().get('LastLooked'), 5))
        check('interval can be chosen', ui('6 hours', 'SelectionItem') and wait(lambda: rules()['UpdateHours'] == 6, 5)); check('Look now', ui('Look now', 'Invoke')); ui('Close updates', 'Invoke')
        # a new app has to ask
        curl = ['curl.exe', '-s', '-w', '%{http_code}', f'http://127.0.0.1:{PUB}/api/tags']
        p = subprocess.Popen(curl, stdout=subprocess.PIPE, text=True); time.sleep(2); held = p.poll() is None
        check('new app waits for an answer', held); check('Allow in the pop-up', ui('Allow', 'Invoke')); check('then goes through', p.communicate(timeout=15)[0].endswith('200'))
        L = {a['Name']: a['Launched'].lower() for a in rules()['Apps']}
        check('remembers what was started', L['Tester'] in (os.path.abspath(__file__).lower(), HERE.lower()) and any(v == path.lower() for v in L.values()) and any(v.endswith('curl.exe') for v in L.values()), L)
        # rules survive a crash
        ui('Access for Tester', 'RangeValue', 0); time.sleep(6); gate.kill(); gate.wait(); gate = start()
        check('still blocked after a crash', wait(lambda: call()[0] == 403))
        u = list(json.load(open(os.path.join(DATA, 'usage.json'))).values())[0][ME]
        d = list(json.load(open(os.path.join(DATA, 'usage.json'))).values())[0]; m = {k.split('|model:')[1]: v for k, v in d.items() if k.startswith(ME + '|')}
        done = u['Requests'] - 2     # two were cut off
        check('usage counted', u['TokensIn'] == 11 + (done - 1) * 5 and u['TokensOut'] == 7 + (done - 1) * 3 and u['Seconds'] == 2 + done - 1, u)
        check('usage counted per model', m['alpha:1b']['Requests'] == 3 and m['alpha:1b']['TokensOut'] == 6 and m['beta:latest']['Blocked'] >= 6, m)
    else:
        json_ok = lambda: call(path='/api/version')[0] == 200
        a = rules(); print('new app rule ->', [(x['Name'], x['Access']) for x in a['Apps']])
        threading.Timer(3, lambda: print('popup:', ui('Allow', 'Invoke'))).start()
        check('real Ollama started behind the gate', wait(json_ok, 40)); check('models listed', b'qwen3' in call()[2])
        pid = lambda: next((int(l.split()[-1]) for l in subprocess.run(['netstat', '-ano'], capture_output=True, text=True).stdout.splitlines() if f'127.0.0.1:{PRIV} ' in l and 'LISTENING' in l), 0)
        old = pid(); assert old; subprocess.run(['taskkill', '/F', '/PID', str(old)], capture_output=True)
        check('restarts Ollama if it is killed', wait(lambda: pid() not in (0, old), 20)); check('works again', wait(json_ok, 20))
        gate.kill(); check('no Ollama left behind if the gate dies', wait(lambda: pid() == 0, 10))
finally:
    gate.kill()
print('FAILED' if fails else 'ALL PASSED', fails, DATA)
