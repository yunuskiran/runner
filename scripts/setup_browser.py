#!/usr/bin/env python3
"""Exercise the Set up screen with a local mail server and monitoring service; writes documentation screenshots."""
import http.server,json,os,pathlib,socketserver,subprocess,threading
from host_fixture import Hosts,ROOT
seen={'mails':[],'beats':0,'keys':[]}

class Mail(socketserver.StreamRequestHandler):
    def handle(self):
        say=lambda text:self.wfile.write((text+'\r\n').encode());say('220 test');body=None
        for raw in self.rfile:
            line=raw.decode('utf-8','replace').rstrip('\r\n')
            if body is not None:
                if line=='.':seen['mails'].append('\n'.join(body));body=None;say('250 ok')
                else:body.append(line)
            elif line.upper()=='DATA':body=[];say('354 go')
            elif line.upper()=='QUIT':say('221 bye');return
            else:say('250 ok')

class Web(http.server.BaseHTTPRequestHandler):
    def log_message(self,*_):pass
    def do_GET(self):
        body=b'ok'
        if self.path=='/seen':body=json.dumps(seen).encode()
        elif self.path=='/beat':seen['beats']+=1
        elif self.path=='/api':seen['keys'].append(self.headers.get('X-Api-Key'))
        self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)

class Server(socketserver.ThreadingTCPServer):
    allow_reuse_address=True;daemon_threads=True
smtp,web=Server(('127.0.0.1',0),Mail),http.server.ThreadingHTTPServer(('127.0.0.1',0),Web)
for server in (smtp,web):threading.Thread(target=server.serve_forever,daemon=True).start()
with Hosts() as hosts:
    base=hosts.start('setup-worker')
    env=dict(os.environ,RUNNER_SCREENSHOT_URL=base,TEST_SMTP_PORT=str(smtp.server_address[1]),TEST_WEB=f'http://127.0.0.1:{web.server_address[1]}')
    for role in ('Admin','Operator'):
        key=pathlib.Path(hosts.tmp.name)/(role+'.key');key.write_text(hosts.keys[role]);key.chmod(0o600);env[f'RUNNER_{role.upper()}_KEY_FILE']=str(key)
    subprocess.run(['node',str(ROOT/'scripts/setup_browser.cjs')],env=env,cwd=ROOT,check=True)
