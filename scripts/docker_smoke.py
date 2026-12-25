#!/usr/bin/env python3
"""Installs Runner with runner.sh and runner.ps1 on every database, signs in, runs a job and removes everything again.

Uses the Docker project runner-local, so do not run it beside an installation you want to keep.
"""
import http.cookiejar, json, os, pathlib, re, subprocess, sys, time, urllib.parse, urllib.request
root = pathlib.Path(__file__).resolve().parent.parent
settings = root / 'data/docker/runner.settings'
if settings.exists(): sys.exit(f'{settings} exists: this computer has an installation. Remove it first with ./runner.sh remove')
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
shell = ['./runner.sh']; power = [os.environ.get('PWSH_COMMAND', 'pwsh'), '-NoProfile', '-File', 'runner.ps1']

def call(command, answer=''):
    done = subprocess.run(command, cwd=root, input=answer, text=True, stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    if done.returncode: sys.exit(re.sub(r'(Operator key:\s+)\S+', r'\1***', done.stdout[-6000:]) + f'\nFAILED: {command}')
    return done.stdout

def check():
    values = dict(x.split('=', 1) for x in settings.read_text().splitlines()); base = 'http://localhost:' + values['RUNNER_PORT']; key = values['RUNNER_API_KEY']
    browser = urllib.request.build_opener(urllib.request.ProxyHandler({}), urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    page = browser.open(base + '/login').read().decode(); token = re.search(r'name="__RequestVerificationToken" value="([^"]+)', page)[1]
    portal = browser.open(base + '/login', urllib.parse.urlencode({'__RequestVerificationToken': token, 'key': key}).encode())
    assert portal.url == base + '/' and 'Recurring schedules' in portal.read().decode(), 'Signing in did not open the portal'
    def api(path, body=None):
        request = urllib.request.Request(base + '/api' + path, None if body is None else json.dumps(body).encode(), {'X-Runner-Key': key, 'X-Runner-Request': '1', 'Content-Type': 'application/json'})
        return json.load(opener.open(request))
    job = api('/jobs', {'type': 'sample.echo', 'payload': {'message': 'docker'}})['id']
    for _ in range(60):
        if api('/jobs/' + job)['state'] == 'Succeeded': return len(api('/jobs'))
        time.sleep(.5)
    sys.exit('The job did not succeed')

try:
    call(shell, 'x\n3\n'); assert check() == 1
    call(shell + ['--database', 'postgres']); assert check() == 1
    call(power + ['-Database', 'mssql']); assert check() == 1
    call(power + ['stop']); call(shell, '\n'); assert check() == 2, 'The jobs were lost'
finally:
    if settings.exists() and 'RUNNER_DATABASE=' in settings.read_text(): call(power + ['remove'], 'delete\n')
assert not settings.exists() and 'runner-local' not in subprocess.check_output(['docker', 'volume', 'ls', '-q'], text=True)
print('PASS: Docker installation with SQLite, PostgreSQL and SQL Server, sign-in, jobs, restart with kept data and removal.')
