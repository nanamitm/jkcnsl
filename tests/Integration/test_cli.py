"""Local-only CLI regression tests; standard library, no real accounts."""
import base64, hashlib, json, os, re, select, socket, struct, subprocess, sys, threading, time, tempfile, stat, unittest, shutil
from pathlib import Path
from datetime import datetime, timezone, timedelta

REPO = Path(__file__).resolve().parents[2]
# Set JKCNSL_TEST_EXE to test a published executable (e.g. a trimmed release build)
# instead of building and running bin/Release/net10.0/jkcnsl.dll.
TEST_EXE = os.environ.get('JKCNSL_TEST_EXE')
EXE = [TEST_EXE] if TEST_EXE else ['dotnet', str(REPO / 'bin/Release/net10.0/jkcnsl.dll')]

def wait(predicate, seconds=4):
    deadline=time.monotonic()+seconds
    while time.monotonic()<deadline:
        if predicate(): return True
        time.sleep(.03)
    return bool(predicate())

def chat(thread, content, no=1, user_id='LOCAL_USER'):
    return {'thread':thread,'no':no,'vpos':0,'date':int(time.time()),'date_usec':0,'user_id':user_id,'content':content}

def chat_line(lines, content):
    """Returns the single <chat> output line carrying content, or None."""
    found = [line for line in lines if '<chat' in line and '>' + content + '</chat>' in line]
    return found[0] if len(found) == 1 else None

def write_pipe(name, data):
    deadline = time.monotonic() + 4
    while True:
        try:
            with open('\\\\.\\pipe\\' + name, 'wb', buffering=0) as pipe:
                pipe.write(data)
            return
        except OSError:
            if time.monotonic() >= deadline:
                raise
            time.sleep(.03)

class Mock:
    def __init__(self):
        self.lock=threading.Lock()
        self.sock=socket.socket(); self.sock.bind(('127.0.0.1',0)); self.sock.listen()
        self.port=self.sock.getsockname()[1]; self.messages=[]; self.errors=[]; self.connections=[]; self.post_errors=[]
        # Comments sent on /comment/{channel} right after the thread response.
        self.chats={}; self.close_after_chats=False
        # Delay before answering a client's close frame, and what the client did meanwhile.
        self.close_reply_delay=0; self.close_replies=0; self.closed_before_reply=0
        threading.Thread(target=self.accept,daemon=True).start()
    def snapshot_messages(self):
        with self.lock: return list(self.messages)
    def snapshot_errors(self):
        with self.lock: return list(self.errors)
    def accept(self):
        while True:
            try: conn,_=self.sock.accept()
            except OSError: return
            with self.lock: self.connections.append(conn)
            threading.Thread(target=self.handle,args=(conn,),daemon=True).start()
    def close(self):
        self.sock.close()
        with self.lock: conns = list(self.connections)
        for conn in conns:
            try: conn.shutdown(socket.SHUT_RDWR)
            except OSError: pass
            conn.close()
    def frame(self,conn,value,opcode=1):
        data=json.dumps(value).encode() if opcode==1 else value
        header=bytes([0x80|opcode,len(data)]) if len(data)<126 else bytes([0x80|opcode,126])+struct.pack('!H',len(data))
        conn.sendall(header+data)
    @staticmethod
    def peer_closed(c):
        if not select.select([c],[],[],0)[0]: return False
        try: return c.recv(1,socket.MSG_PEEK)==b''
        except OSError: return True
    def exact(self,c,n):
        data=b''
        while len(data)<n:
            part=c.recv(n-len(data))
            if not part: raise EOFError()
            data+=part
        return data
    def recv(self,c):
        a,b=self.exact(c,2); n=b&127
        if n==126: n=struct.unpack('!H',self.exact(c,2))[0]
        elif n==127: n=struct.unpack('!Q',self.exact(c,8))[0]
        mask=self.exact(c,4) if b&128 else None
        data=self.exact(c,n)
        if mask: data=bytes(x^mask[i%4] for i,x in enumerate(data))
        return a&15,data
    def handle(self,c):
        with c:
            try:
                raw=b''
                while not raw.endswith(b'\r\n\r\n'): raw+=self.exact(c,1)
                lines=raw.decode().split('\r\n'); path=lines[0].split()[1]
                headers=dict(line.split(': ',1) for line in lines[1:] if ': ' in line)
                accept=base64.b64encode(hashlib.sha1((headers['Sec-WebSocket-Key']+'258EAFA5-E914-47DA-95CA-C5AB0DC85B11').encode()).digest()).decode()
                reply='HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: '+accept+'\r\n'
                if 'Sec-WebSocket-Protocol' in headers: reply+='Sec-WebSocket-Protocol: '+headers['Sec-WebSocket-Protocol']+'\r\n'
                c.sendall((reply+'\r\n').encode())
                op,data=self.recv(c)
                value=json.loads(data)
                with self.lock: self.messages.append((path,value))
                channel=path.rsplit('/',1)[1]
                now=datetime.now(timezone.utc)
                if path.startswith('/watch/'):
                    self.frame(c,{'type':'seat','data':{'keepIntervalSec':30}})
                    self.frame(c,{'type':'serverTime','data':{'currentMs':now.isoformat()}})
                    self.frame(c,{'type':'room','data':{'threadId':channel,'yourPostKey':'','vposBaseTime':(now-timedelta(hours=1)).isoformat(),'messageServer':{'uri':f'ws://127.0.0.1:{self.port}/comment/{channel}'}}})
                else:
                    self.frame(c,{'thread':{'thread':channel,'resultcode':0,'server_time':int(time.time()),'last_res':1}})
                    for chat in self.chats.get(channel,[]): self.frame(c,{'chat':chat})
                    if self.close_after_chats:
                        self.frame(c,struct.pack('!H',1000),8)
                        self.recv(c); return
                while True:
                    op,data=self.recv(c)
                    if op==8:
                        if self.close_reply_delay:
                            time.sleep(self.close_reply_delay)
                            # A client that waits for the close response keeps the connection open.
                            if self.peer_closed(c):
                                with self.lock: self.closed_before_reply+=1
                                return
                        self.frame(c,data,8)
                        with self.lock: self.close_replies+=1
                        return
                    if op!=1 or not data: continue
                    value=json.loads(data)
                    with self.lock:
                        self.messages.append((path,value))
                        error = self.post_errors.pop(0) if (isinstance(value,dict) and value.get('type')=='postComment' and self.post_errors) else None
                    if isinstance(value,dict) and value.get('type')=='postComment':
                        self.frame(c, {'type':'error','data':{'code':error}} if error else
                            {'type':'postCommentResult','data':{}})
            except (EOFError,ConnectionError,OSError): pass
            except Exception as e:
                with self.lock: self.errors.append(str(e))

class Client:
    def __init__(self,name,settings,root):
        self.folder=Path(tempfile.mkdtemp(prefix=name+'-',dir=root))
        (self.folder/'jkcnsl.json').write_text(json.dumps(settings))
        self.out=[]; self.err=[]
    def start(self,*args):
        self.pipe_name = args[args.index('-n') + 1] if '-n' in args else None
        self.p=subprocess.Popen(EXE+['-d',str(self.folder)]+list(args),stdin=subprocess.PIPE,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8',errors='replace')
        self.t1=threading.Thread(target=lambda:self.out.extend(self.p.stdout),daemon=True); self.t2=threading.Thread(target=lambda:self.err.extend(self.p.stderr),daemon=True); self.t1.start(); self.t2.start()
    def send(self,line): self.p.stdin.write(line+'\n'); self.p.stdin.flush()
    def close(self):
        try:
            if self.p.poll() is None:
                try:
                    if self.pipe_name: write_pipe(self.pipe_name, b'q\n')
                    else: self.send('q')
                except OSError:
                    pass
            try:
                self.p.wait(timeout=12)
            except subprocess.TimeoutExpired:
                self.p.kill()
                self.p.wait(timeout=5)
                raise
        finally:
            if self.p.poll() is None:
                self.p.kill()
                self.p.wait(timeout=5)
            self.t1.join(timeout=5); self.t2.join(timeout=5)
            for stream in (self.p.stdin, self.p.stdout, self.p.stderr):
                try: stream.close()
                except OSError: pass

class CliTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.root = Path(tempfile.mkdtemp(prefix='jkcnsl-integration-'))
        cls.addClassCleanup(shutil.rmtree, cls.root, ignore_errors=True)
        if not TEST_EXE:
            subprocess.run(['dotnet', 'build', str(REPO / 'jkcnsl.csproj'), '-c', 'Release', '--nologo'], check=True)

    def mock(self):
        server = Mock()
        def cleanup():
            server.close()
            self.assertEqual(server.snapshot_errors(), [])
        self.addCleanup(cleanup)
        return server

    def client(self, settings):
        return Client(self._testMethodName, settings, self.root)

    def start(self, client, *args):
        client.start(*args)
        self.addCleanup(client.close)

    def set_fake_cookie(self, client):
        result = subprocess.run(EXE + ['-d', str(client.folder), '-c',
            'Snicovideo_cookie user_session=LOCAL_REVIEW_SENTINEL'], capture_output=True, timeout=8)
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_refuge_never_receives_login_cookie(self):
        for commentable in (False, True):
            with self.subTest(commentable=commentable):
                server = self.mock()
                client = self.client({'cache_commentable': commentable})
                self.set_fake_cookie(client)
                self.start(client)
                client.send(f'R1 ws://127.0.0.1:{server.port}/watch/jk1')
                self.assertTrue(wait(lambda: server.messages))
                self.assertNotIn('cookie', server.messages[0][1]['data'])

    def test_cache_only_receives_cookie_when_posting_is_enabled(self):
        for commentable in (False, True):
            with self.subTest(commentable=commentable):
                server = self.mock()
                client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}',
                    'cache_commentable': commentable})
                self.set_fake_cookie(client)
                self.start(client)
                client.send('Lch123')
                self.assertTrue(wait(lambda: server.messages))
                data = server.messages[0][1]['data']
                self.assertEqual(data['room']['commentable'], commentable)
                if commentable:
                    self.assertEqual(data['cookie'], 'user_session=LOCAL_REVIEW_SENTINEL')
                else:
                    self.assertNotIn('cookie', data)

    def test_mixed_cache_does_not_leak_cookie_to_refuge(self):
        server = self.mock()
        client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}', 'cache_commentable': True})
        self.set_fake_cookie(client)
        self.start(client)
        client.send(f'R2 ws://127.0.0.1:{server.port}/watch/jk1 ch123')
        self.assertTrue(wait(lambda: {'/watch/jk1', '/watch/ch123'}.issubset({path for path, msg in server.snapshot_messages() if isinstance(msg, dict) and msg.get('type') == 'startWatching'})))
        starts = {path: msg['data'] for path, msg in server.snapshot_messages() if isinstance(msg, dict) and msg.get('type') == 'startWatching'}
        self.assertEqual(starts['/watch/ch123']['cookie'], 'user_session=LOCAL_REVIEW_SENTINEL')
        self.assertNotIn('cookie', starts['/watch/jk1'])

    def test_mixed_posts_only_reach_the_selected_destination(self):
        server = self.mock()
        client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}', 'cache_commentable': True})
        self.start(client)
        client.send(f'R2 ws://127.0.0.1:{server.port}/watch/jk1 ch123')
        self.assertTrue(wait(lambda: sum(path.startswith('/comment/') for path, _ in server.messages) == 2))
        # Wait for the thread responses to establish both server clocks.
        self.assertTrue(wait(lambda: sum('<thread ' in line for line in client.out) == 2))
        client.send('+[nico]LOCAL_ONLY_NICO_TEST')
        client.send('+[refuge]LOCAL_ONLY_REFUGE_TEST')
        client.send('+[]LOCAL_ONLY_UNSPECIFIED_TEST')
        self.assertTrue(wait(lambda: sum('chat_result' in line for line in client.out) >= 2))
        # A second input round proves both command queues have also drained the
        # unspecified post, rather than asserting before it could be delivered.
        client.send('+[nico]LOCAL_ONLY_NICO_BARRIER')
        client.send('+[refuge]LOCAL_ONLY_REFUGE_BARRIER')
        self.assertTrue(wait(lambda: sum('chat_result' in line for line in client.out) >= 4))
        posts = [(path, msg['data']['text']) for path, msg in server.messages
            if isinstance(msg, dict) and msg.get('type') == 'postComment']
        self.assertCountEqual(posts, [('/watch/ch123', 'LOCAL_ONLY_NICO_TEST'),
            ('/watch/jk1', 'LOCAL_ONLY_REFUGE_TEST'), ('/watch/ch123', 'LOCAL_ONLY_NICO_BARRIER'),
            ('/watch/jk1', 'LOCAL_ONLY_REFUGE_BARRIER')])

    def test_single_cache_rejects_refuge_destination(self):
        server = self.mock()
        client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}', 'cache_commentable': True})
        self.start(client)
        client.send('Lch123')
        self.assertTrue(wait(lambda: any('<thread ' in line for line in client.out)))
        client.send('+[refuge]LOCAL_ONLY_WRONG_TARGET')
        self.assertTrue(wait(lambda: any('chat_result status="1"' in line for line in client.out)))
        client.send('+[]LOCAL_ONLY_DEFAULT_TARGET')
        self.assertTrue(wait(lambda: any('chat_result status="0"' in line for line in client.out)))
        posts = [(path, msg['data']['text']) for path, msg in server.messages
            if isinstance(msg, dict) and msg.get('type') == 'postComment']
        self.assertEqual(posts, [('/watch/ch123', 'LOCAL_ONLY_DEFAULT_TARGET')])

    def test_post_result_tags_match_the_connection_role(self):
        for cached in (False, True):
            with self.subTest(cached=cached):
                server = self.mock()
                server.post_errors = ['INVALID_MESSAGE', 'COMMENT_POST_NOT_ALLOWED', None]
                client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}' if cached else None,
                    'cache_commentable': True})
                self.start(client, '--post-drop-dup', '--post-maxlen', '8')
                client.send('Lch123' if cached else f'R1 ws://127.0.0.1:{server.port}/watch/jk1')
                self.assertTrue(wait(lambda: any('<thread ' in line for line in client.out)))
                wrong_target = 'refuge' if cached else 'nico'
                commands = [f'+[{wrong_target}]BAD', '+[]INVALID', '+[]DENIED', '+[]OK', '+[]OK', '+[]TOO_LONG_MESSAGE']
                statuses = [1, 1, 4, 0, 5, 8]
                for count, command in enumerate(commands, 1):
                    client.send(command)
                    self.assertTrue(wait(lambda: sum('chat_result' in line for line in client.out) >= count))
                attribute = '' if cached else ' x_refuge="1"'
                self.assertEqual([line.strip() for line in client.out if 'chat_result' in line],
                    [f'-<chat_result status="{status}"{attribute} />' for status in statuses])

    @unittest.skipUnless(os.name == 'nt', 'Windows read-only file semantics')
    def test_failed_save_reports_failure_and_can_be_retried(self):
        client = self.client({'useragent': 'OriginalAgent'})
        config = client.folder / 'jkcnsl.json'
        original = config.read_bytes()
        os.chmod(config, stat.S_IREAD)
        try:
            result = subprocess.run(EXE + ['-d', str(client.folder), '-c', 'Suseragent ChangedAgent'],
                capture_output=True, timeout=8)
            self.assertEqual(result.returncode, 1)
            self.assertEqual(config.read_bytes(), original)
            self.start(client)
            client.send('Suseragent ChangedAgent')
            self.assertTrue(wait(lambda: '!\n' in client.out))
            client.send('S')
            self.assertTrue(wait(lambda: '.\n' in client.out))
            self.assertIn('-useragent OriginalAgent\n', client.out)
            self.assertEqual(config.read_bytes(), original)
        finally:
            os.chmod(config, stat.S_IREAD | stat.S_IWRITE)
        client.send('Suseragent ChangedAgent')
        self.assertTrue(wait(lambda: client.out.count('.\n') == 2))
        self.assertEqual(json.loads(config.read_text())['useragent'], 'ChangedAgent')

    def test_successful_save_preserves_other_settings(self):
        client = self.client({'cache_server_url': 'ws://127.0.0.1:12345',
            'cache_commentable': True, 'web_socket_timeout_sec': 12})
        self.set_fake_cookie(client)
        result = subprocess.run(EXE + ['-d', str(client.folder), '-c', 'Suseragent ChangedAgent'],
            capture_output=True, timeout=8)
        self.assertEqual(result.returncode, 0, result.stderr)
        saved = json.loads((client.folder / 'jkcnsl.json').read_text())
        self.assertEqual(saved['useragent'], 'ChangedAgent')
        self.assertEqual(saved['cache_server_url'], 'ws://127.0.0.1:12345')
        self.assertTrue(saved['cache_commentable'])
        self.assertEqual(saved['web_socket_timeout_sec'], 12)
        result = subprocess.run(EXE + ['-d', str(client.folder), '-c', 'S'], capture_output=True, timeout=8)
        self.assertEqual(result.returncode, 0)
        self.assertIn(b'nicovideo_cookie user_session=LOCAL_REVIEW_SENTINEL', result.stdout)

    def test_blank_stdin_lines_are_ignored(self):
        client = self.client({})
        self.start(client)
        client.send('')
        client.send('S')
        self.assertTrue(wait(lambda: '.\n' in client.out))
        self.assertNotIn('?\n', client.out)

    @unittest.skipUnless(os.name == 'nt', 'Windows named pipes')
    def test_blank_pipe_lines_do_not_stop_command_processing(self):
        client = self.client({})
        name = 'jkcnsl-test-' + client.folder.name
        self.start(client, '-n', name)
        for count, newline in enumerate((b'\n', b'\r\n', b'\n', b'\r\n'), 1):
            write_pipe(name, newline)
            write_pipe(name, b'S\n')
            self.assertTrue(wait(lambda: client.out.count('.\n') == count))
            self.assertIsNone(client.p.poll())
        self.assertNotIn('!\n', client.out)

    @unittest.skipUnless(os.name == 'nt', 'Windows named pipes')
    def test_blank_pipe_lines_preserve_an_active_stream(self):
        server = self.mock()
        client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}', 'cache_commentable': True})
        name = 'jkcnsl-test-' + client.folder.name
        self.start(client, '-n', name)
        write_pipe(name, b'Lch123\n')
        self.assertTrue(wait(lambda: any('<thread ' in line for line in client.out)))
        write_pipe(name, b'\n')
        write_pipe(name, b'\r\n')
        write_pipe(name, b'+[nico]LOCAL_ONLY_PIPE_TEST\n')
        self.assertTrue(wait(lambda: any('chat_result status="0"' in line for line in client.out)))
        self.assertIsNone(client.p.poll())

    def test_mixed_cache_keeps_official_comments_and_drops_forwarded(self):
        # The cache server's official stream uses the Jikkyo thread ID (jk9_...) in chats while
        # its room threadId is the chat stream ID (ch...). Those comments must not be treated as
        # forwarded, or mixing would drop every official comment.
        server = self.mock()
        server.chats = {
            'ch123': [chat('jk9_1', 'LOCAL_OFFICIAL')],
            'jk1': [chat('jk1', 'LOCAL_REFUGE_OWN', 1), chat('jk9_1', 'LOCAL_FORWARDED_NEW', 2),
                    chat('jk1', 'LOCAL_FORWARDED_OLD', 3, 'nicolive:42'), chat('jk1', 'LOCAL_REFUGE_BARRIER', 4)],
        }
        client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}'})
        self.start(client)
        client.send(f'R2 ws://127.0.0.1:{server.port}/watch/jk1 ch123')
        self.assertTrue(wait(lambda: chat_line(client.out, 'LOCAL_OFFICIAL') and chat_line(client.out, 'LOCAL_REFUGE_BARRIER')))
        self.assertIsNotNone(chat_line(client.out, 'LOCAL_REFUGE_OWN'))
        self.assertFalse(any('LOCAL_FORWARDED' in line for line in client.out))

    def test_forwarded_comments_carry_no_refuge_attribute(self):
        server = self.mock()
        server.chats = {'jk1': [chat('jk1', 'LOCAL_REFUGE_OWN', 1), chat('jk9_1', 'LOCAL_FORWARDED_NEW', 2),
                                chat('jk1', 'LOCAL_FORWARDED_OLD', 3, 'nicolive:42')]}
        client = self.client({})
        self.start(client)
        # R1 keeps forwarded comments so their attributes can be checked.
        client.send(f'R1 ws://127.0.0.1:{server.port}/watch/jk1')
        self.assertTrue(wait(lambda: chat_line(client.out, 'LOCAL_FORWARDED_OLD')))
        self.assertIn(' x_refuge="1"', chat_line(client.out, 'LOCAL_REFUGE_OWN'))
        self.assertNotIn('x_refuge', chat_line(client.out, 'LOCAL_FORWARDED_NEW'))
        old = chat_line(client.out, 'LOCAL_FORWARDED_OLD')
        self.assertNotIn('x_refuge', old)
        self.assertIn(' user_id="42"', old)

    def test_single_command_exit_codes(self):
        client = self.client({})
        for command, code in (('S', 0), ('X', 2), ('R1 not-a-websocket-url', 1)):
            with self.subTest(command=command):
                result = subprocess.run(EXE + ['-d', str(client.folder), '-c', command],
                    capture_output=True, timeout=15)
                self.assertEqual(result.returncode, code, result.stderr)

    def test_exits_when_the_parent_process_exits(self):
        parent = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])
        self.addCleanup(lambda: parent.poll() is None and parent.kill())
        client = self.client({})
        self.start(client, '-p', str(parent.pid))
        client.send('S')
        self.assertTrue(wait(lambda: '.\n' in client.out, 8))
        self.assertIsNone(client.p.poll())
        parent.kill(); parent.wait(timeout=5)
        self.assertTrue(wait(lambda: client.p.poll() is not None, 8))
        self.assertEqual(client.p.returncode, 1)

    def test_single_intermittent_header_counts_printed_bytes(self):
        server = self.mock()
        server.chats = {'ch123': [chat('jk9_1', f'LOCAL_実況{no}', no) for no in range(1, 4)]}
        server.close_after_chats = True
        client = self.client({'cache_server_url': f'ws://127.0.0.1:{server.port}'})
        result = subprocess.run(EXE + ['-d', str(client.folder), '-i', '-c', 'Lch123'],
            capture_output=True, timeout=30)
        self.assertEqual(result.returncode, 0, result.stderr)
        lines = result.stdout.decode('utf-8').replace('\r\n', '\n').split('\n')
        headers = 0; printed = []
        i = 0
        while i < len(lines):
            m = re.match(r'<!-- L=(\d+);N=(\d+) +-->$', lines[i])
            if m:
                body = lines[i + 1:i + 1 + int(m.group(2))]
                self.assertEqual(len(body), int(m.group(2)))
                self.assertEqual(sum(len(line.encode('utf-8')) for line in body), int(m.group(1)))
                self.assertFalse(any(line.startswith('-') for line in body))
                headers += 1; printed += body
                i += 1 + len(body)
            else:
                i += 1
        self.assertGreater(headers, 0)
        for no in range(1, 4):
            self.assertIsNotNone(chat_line(printed, f'LOCAL_実況{no}'))

    def test_closing_a_stream_waits_for_the_server_close_response(self):
        server = self.mock()
        server.close_reply_delay = 0.5
        client = self.client({})
        self.start(client)
        client.send(f'R1 ws://127.0.0.1:{server.port}/watch/jk1')
        self.assertTrue(wait(lambda: any('<thread ' in line for line in client.out)))
        client.send('c')
        self.assertTrue(wait(lambda: '.\n' in client.out, 8))
        # Both the comment and the watch session completed the close handshake.
        self.assertEqual(server.closed_before_reply, 0)
        self.assertEqual(server.close_replies, 2)

    def test_empty_useragent_value_resets_to_the_default(self):
        client = self.client({'useragent': 'CustomAgent'})
        result = subprocess.run(EXE + ['-d', str(client.folder), '-c', 'Suseragent '], capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertIsNone(json.loads((client.folder / 'jkcnsl.json').read_text()).get('useragent'))

    def test_save_removes_only_stale_temporary_files(self):
        client = self.client({})
        stale = client.folder / ('jkcnsl.json.' + '0' * 32 + '.tmp')
        fresh = client.folder / ('jkcnsl.json.' + '1' * 32 + '.tmp')
        unrelated = client.folder / 'jkcnsl.json.backup.tmp'
        for path in (stale, fresh, unrelated):
            path.write_text('{}')
        old = time.time() - 3600
        os.utime(stale, (old, old)); os.utime(unrelated, (old, old))
        result = subprocess.run(EXE + ['-d', str(client.folder), '-c', 'Suseragent ChangedAgent'], capture_output=True, timeout=15)
        self.assertEqual(result.returncode, 0, result.stderr)
        self.assertFalse(stale.exists())
        self.assertTrue(fresh.exists())
        self.assertTrue(unrelated.exists())

    @unittest.skipUnless(os.name == 'nt', 'Windows denies replacing a file another process has open')
    def test_save_retries_while_another_process_holds_the_file(self):
        client = self.client({'useragent': 'OriginalAgent'})
        config = client.folder / 'jkcnsl.json'
        self.start(client)
        # Make sure startup is over, so the save below begins as soon as the command is sent.
        client.send('S')
        self.assertTrue(wait(lambda: '.\n' in client.out, 8))
        holder = open(config, 'rb')
        try:
            client.send('Suseragent ChangedAgent')
            # Well inside the save's retry window (about 2 seconds).
            time.sleep(0.3)
        finally:
            holder.close()
        self.assertTrue(wait(lambda: client.out.count('.\n') == 2 or '!\n' in client.out, 8))
        self.assertNotIn('!\n', client.out)
        self.assertEqual(json.loads(config.read_text())['useragent'], 'ChangedAgent')

if __name__ == '__main__':
    unittest.main()
