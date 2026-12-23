#!/usr/bin/env python3
"""Installs a disposable Runner with deploy/setup.ps1 and checks update, controlled stop, rollback and application updates.
On Windows it registers (and removes) a scheduled task and needs administrator rights; elsewhere it uses the background mode."""
import json,os,pathlib,secrets,shutil,subprocess,sys,tempfile,time,zipfile
from host_fixture import DOTNET,ROOT,Hosts,port
WINDOWS=os.name=='nt';PWSH=os.environ.get('PWSH_COMMAND','powershell' if WINDOWS else 'pwsh')
assert shutil.which(PWSH),'PowerShell is required (set PWSH_COMMAND)'
key=secrets.token_hex(32);url=f'http://localhost:{port()}'
def ps(script,*args,ok=True):
    started=time.monotonic()
    done=subprocess.run([PWSH,'-NoProfile','-ExecutionPolicy','Bypass','-File',str(script),*args],env=dict(os.environ,RUNNER_API_KEY=key),stdin=subprocess.DEVNULL,capture_output=True,text=True,errors='replace',timeout=300)
    print(f'{time.monotonic()-started:5.1f}s  {pathlib.Path(script).name} {" ".join(args)[:110]}',flush=True)
    assert (done.returncode==0)==ok,(args,done.returncode,done.stdout[-3000:],done.stderr[-3000:]);return done.stdout
class Api(Hosts):
    def __init__(self):self.keys={'Admin':key};self.nodes={}
    def api(self,path,method='GET',body=None,**_):return super().api(path,method,body,base=url)
    def close(self):pass
api=Api()
def node():
    rows=[n for n in api.api('/api/nodes')[1] if n['state']!='Offline'];return sorted(rows,key=lambda n:n['startedUtc'])[-1]
def running(job):api.wait(lambda:api.api('/api/jobs/'+job)[1]['state']=='Running')
def repack(source,version,change=None):
    target=source.with_name(f'runner-{version}.zip')
    with zipfile.ZipFile(source) as old,zipfile.ZipFile(target,'w',zipfile.ZIP_DEFLATED) as new:
        for name in old.namelist():
            data=old.read(name);key_=name.replace('\\','/')
            if key_=='version.txt':data=version.encode()
            if change:data=change(key_,data)
            new.writestr(name,data)
    return target
def part(name,first):
    """Each part has its own installation, so they can run side by side."""
    tmp=first.parent/name;tmp.mkdir();root=tmp/('smoke-'+secrets.token_hex(3));setup=root/'setup.ps1';unpacked=tmp/'unpacked'
    with zipfile.ZipFile(first) as archive:archive.extractall(unpacked)
    def installed(command,*args,**options):return ps(setup,command,*args,**options)
    try:
        {'update':update,'settings':settings,'control':control}[name](tmp,first,root,setup,unpacked,installed)
    except BaseException:
        for log in (root/'logs').glob('*.log') if (root/'logs').exists() else []:print(log.read_text(errors='replace')[-4000:])
        raise
    finally:
        if setup.exists() and (root/'settings.json').exists():subprocess.run([PWSH,'-NoProfile','-ExecutionPolicy','Bypass','-File',str(setup),'Uninstall','-Force','-DrainMinutes','0'],stdin=subprocess.DEVNULL,capture_output=True)
def update(tmp,first,root,setup,unpacked,installed):
    second=repack(first,'1.1.0')
    broken=repack(first,'1.2.0',lambda name,data:data.replace(b'"Concurrency": 4',b'"Concurrency": 0') if name=='app/appsettings.json' else data) # Passes the database step, then refuses to start.
    foreign=tmp/'foreign';foreign.mkdir();(foreign/'mine.txt').write_text('x');assert 'contains other files' in ps(unpacked/'setup.ps1','Install','-InstallPath',str(foreign),'-Unattended',ok=False)
    out=ps(unpacked/'setup.ps1','Install','-InstallPath',str(root),'-Url',url,'-Unattended','-Set','Runner__NodeHeartbeatSeconds=1')
    assert key not in out and 'is running' in out,out
    assert 'already installed' in ps(unpacked/'setup.ps1','Install','-InstallPath',str(root),'-Unattended',ok=False)
    if not WINDOWS:assert (root/'settings.json').stat().st_mode&0o77==0 and root.stat().st_mode&0o77==0
    job=api.submit({'delayMs':14000},maxAttempts=1);running(job)
    assert job in installed('Status')
    # Too little time: nothing is stopped and the server takes jobs again.
    assert 'Jobs are still running' in installed('Stop','-DrainMinutes','0',ok=False)
    api.wait(lambda:node()['state']=='Online');assert api.api('/api/jobs/'+job)[1]['state']=='Running'
    # Enough time: the update waits for the job, which runs once and to its end.
    before=node()['id'];installed('Update','-Package',str(second),'-Unattended')
    row=api.api('/api/jobs/'+job)[1];assert row['state']=='Succeeded' and row['attempts']==1 and node()['id']!=before,row
    assert (root/'current.txt').read_text()=='1.1.0' and list((root/'backup').rglob('runner.db'))
    out=installed('Update','-Package',str(broken),'-Unattended',ok=False);assert 'version 1.1.0 runs again' in out and node()['state']=='Online',out
    installed('Rollback');assert (root/'current.txt').read_text()=='1.0.0'
def settings(tmp,first,root,setup,unpacked,installed):
    ps(unpacked/'setup.ps1','Install','-InstallPath',str(root),'-Url',url,'-Unattended','-Set','Runner__NodeHeartbeatSeconds=1')
    assert 'settings were not changed' in installed('Configure','-Set','Runner__Concurrency=0',ok=False)
    installed('Configure','-Set','Runner__Concurrency=2');assert node()['concurrency']==2
def control(tmp,first,root,setup,unpacked,installed):
    out=ps(unpacked/'setup.ps1','Install','-InstallPath',str(root),'-Url',url,'-Unattended','-Set','Runner__NodeHeartbeatSeconds=1')
    assert key not in out and 'is running' in out,out
    # An application is replaced only while it is not running, and one job in the way does not stop the others.
    source=tmp/'source';subprocess.run([DOTNET,'publish',str(ROOT/'samples/applications/DailyReport'),'-c','Release','-v','q','--nologo','-o',str(source)],check=True)
    app=tmp/'apps'/'DailyReport';shutil.copytree(source,app);(app/'appsettings.json').write_text('{"Report":{"Customers":2000}}');(source/'new.txt').write_text('new')
    if WINDOWS:subprocess.run(['icacls',str(app),'/grant','*S-1-5-20:(OI)(CI)RX'],check=True,stdout=subprocess.DEVNULL) # Runner's account may start it; the update must keep that.
    code,row=api.api('/api/applications/DailyReport','PUT',{'revision':0,'definition':{'fileName':str(app/('DailyReport.exe' if WINDOWS else 'DailyReport')),'allowedSettings':['Report:Customers']}});assert code<300,(code,row)
    change=['UpdateApplication','-Name','DailyReport','-Package',str(source),'-Folder',str(app),'-Keep','appsettings.json']
    other=api.submit({'delayMs':60000});job=api.submit({'application':'DailyReport','timeoutSeconds':60},type='runner.process',maxAttempts=1);running(job);time.sleep(1)
    assert 'nothing was changed' in installed(*change,'-DrainMinutes','0',ok=False) and not (app/'new.txt').exists() and not (tmp/'apps/DailyReport.new').exists()
    installed(*change);assert (app/'new.txt').exists() and '2000' in (app/'appsettings.json').read_text() and (tmp/'apps/DailyReport.previous').exists()
    assert api.api('/api/jobs/'+job)[1]['state']=='Succeeded' and api.api('/api/jobs/'+other)[1]['state']=='Running'
    api.wait(lambda:node()['state']=='Online');api.job(api.submit({'application':'DailyReport','timeoutSeconds':60,'settings':{'Report:Customers':'3'}},type='runner.process',maxAttempts=1))
    # Force cancels what is still running.
    installed('Stop','-DrainMinutes','0','-Force');assert 'stopped' in installed('Status')
    time.sleep(12);assert 'stopped' in installed('Status'),'the launcher restarted a stopped host'
    installed('Start');assert node()['state']=='Online'
    # A host that ends by itself comes back.
    if not WINDOWS:
        pid=[p for p in pathlib.Path('/proc').glob('[0-9]*') if str(root/'releases') in (p/'cmdline').read_bytes().decode(errors='replace') and b'Runner.Host.dll' in (p/'cmdline').read_bytes() and b'pwsh' not in (p/'cmdline').read_bytes()] if pathlib.Path('/proc').exists() else []
        before=node()['id'];os.kill(int(pid[0].name),9)
        def back():
            try:return node()['id']!=before
            except OSError:return False
        api.wait(back,60)
    else:
        task=subprocess.run(['schtasks','/query','/tn','Runner '+root.name],capture_output=True);assert task.returncode==0
    installed('Uninstall');assert (root/'data/runner.db').exists()
    if WINDOWS:assert subprocess.run(['schtasks','/query','/tn','Runner '+root.name],capture_output=True).returncode!=0
if len(sys.argv)==3:part(sys.argv[1],pathlib.Path(sys.argv[2]))
else:
    with tempfile.TemporaryDirectory(ignore_cleanup_errors=True) as tmp:
        tmp=pathlib.Path(tmp).resolve();ps(ROOT/'deploy/package.ps1','-Version','1.0.0','-Output',str(tmp),'-NoRestore')
        parts=[subprocess.Popen([sys.executable,__file__,name,str(tmp/'runner-1.0.0.zip')]) for name in ['update','settings','control']]
        assert [p.wait() for p in parts]==[0,0,0],'a part failed, see above'
    print('PASS: install, controlled stop, update, failed update, rollback, settings, application update, forced stop, restart and uninstall.')
