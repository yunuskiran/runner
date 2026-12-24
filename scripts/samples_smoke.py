#!/usr/bin/env python3
"""Builds the samples, registers them with samples/load.ps1 on a disposable host and runs them. Needs PowerShell (PWSH_COMMAND)."""
import json,os,pathlib,secrets,shutil,subprocess
import host_fixture
from host_fixture import DOTNET,ROOT,Hosts
PWSH=os.environ.get('PWSH_COMMAND','pwsh')
assert shutil.which(PWSH),'PowerShell is required (set PWSH_COMMAND)'
out=ROOT/'artifacts/samples'
for project in ['applications/DailyReport','applications/FileOnlyReport','plugins/CustomerImport']:
    subprocess.run([DOTNET,'publish',str(ROOT/'samples'/project),'-c','Release','-v','q','--nologo','-o',str(out/project.split('/')[1])],check=True)
assert not (out/'CustomerImport/Runner.Contracts.dll').exists()
secret=secrets.token_hex(32)
connections={f'Operations__Connections__{n}__{k}':v for n in ['erp','reporting'] for k,v in [('Provider','Postgres'),('ConnectionString','Host=unused.invalid;Database=x')]}
def script(path,*args,**env):return subprocess.run([PWSH,'-NoProfile','-File',str(ROOT/'samples'/path),*args],env=dict(os.environ,**env),text=True,capture_output=True)
with Hosts() as hosts:
    url=hosts.start('samples',Flows__Http__shop__BaseUrl='http://localhost:9/',Flows__Smtp__smtp__Host='localhost',Flows__Smtp__smtp__From='runner@example.com',Flows__Triggers__batch__Flow='sample.batch-with-errors',
        Flows__Triggers__batch__Version='1',Flows__Triggers__batch__SecretEnv='BATCH_SECRET',BATCH_SECRET=secret,**connections)
    for word in ['added','exists']: # The second time nothing is added twice.
        done=script('load.ps1','-Url',url,'-WithConnections',RUNNER_API_KEY=hosts.keys['Admin'])
        assert done.returncode==0 and done.stdout.count('  '+word)==9 and 'FAILED' not in done.stdout,done.stdout+done.stderr
    code,rows=hosts.api('/api/schedules');assert code==200 and len(rows)==2 and not any(x['enabled'] for x in rows),rows
    def result(job):return json.loads(hosts.job(job)['resultJson'])
    def flow(name,value):
        code,row=hosts.api(f'/api/flow-runs/{name}/1','POST',value);assert code in (200,201,202),(code,row);return row['id']
    batch={'orders':[{'id':1,'total':5},{'id':2,'total':0}]}
    assert result(flow('sample.batch-with-errors',batch))['output']=={'orders':2,'failed':[2]}
    sent=script('webhooks/send.ps1','-Url',url,'-Trigger','batch','-Body',json.dumps(batch),RUNNER_WEBHOOK_SECRET=secret);assert sent.returncode==0,sent.stderr
    large=flow('sample.purchase-approval',{'amount':5000})
    hosts.wait(lambda:hosts.api(f'/api/flow-runs/{large}/waits')[1])
    code,row=hosts.api(f'/api/flow-runs/{large}/signals/approve','POST',{});assert code in (200,202,204),(code,row)
    hosts.job(large);hosts.job(flow('sample.purchase-approval',{'amount':5}))
    for body in ['{"id":1,"lines":0}','{"id":2,"lines":3}']:
        code,row=hosts.api('/api/queue-ops/sample-orders/messages','POST',{'body':body});assert code<300,(code,row)
    assert result(flow('sample.order-messages',{}))['output']=={'received':2}
    dead=hosts.api('/api/queues/sample-orders/deadletters')[1];assert 'order without lines' in json.dumps(dead),dead
    functions=hosts.api('/api/functions')[1];functions=functions if isinstance(functions,list) else functions['items']
    assert result(hosts.submit({'functionId':functions[0]['id'],'arguments':{'quantity':6,'price':12.5}},type='runner.script'))['total']==75
    code,row=hosts.api('/api/workflows','POST',json.loads((ROOT/'samples/workflows/sample.nightly.json').read_text()));assert code==201,(code,row);hosts.job(row['jobs']['report'])
    # Applications: settings from the job, ILogger in the job log, a failure and the file that is only read.
    exe='.exe' if os.name=='nt' else ''
    for name,extra in [('DailyReport',{'attach':True,'allowedSettings':['Report:Day','Report:Customers','Report:Fail']}),('FileOnlyReport',{'settingsFile':'appsettings.json','allowedSettings':['Report:Day']})]:
        code,row=hosts.api('/api/applications/'+name,'PUT',{'revision':0,'definition':{'fileName':str(out/name/(name+exe)),**extra}});assert code<300,(code,row)
    def run(name,settings,**options):return hosts.submit({'application':name,'timeoutSeconds':30,'settings':settings},type='runner.process',maxAttempts=1,**options)
    def log(job):return json.dumps(hosts.api(f'/api/jobs/{job}/logs')[1])
    job=run('DailyReport',{'Report:Day':'2026-12-22','Report:Customers':'3'});hosts.job(job);assert 'Report for 2026-12-22' in log(job) and 'Customer 3 done' in log(job) and 'Customer 4' not in log(job),log(job)
    job=run('DailyReport',{'Report:Customers':'1','Report:Fail':'true'});hosts.job(job,'DeadLetter');assert 'The report failed' in log(job),log(job)
    job=run('FileOnlyReport',{'Report:Day':'2026-12-23'});hosts.job(job);assert 'Report for 2026-12-23' in log(job),log(job)
    # The import sample: two tasks with timetables, and a shell which is refused. The programs exist only on Windows servers.
    code,found=hosts.api('/api/applications/import','POST',(ROOT/'samples/task-scheduler/tasks.xml').read_bytes(),content='application/octet-stream');assert code==200,found
    assert [t['timetables'][0]['cron'] for t in found['tasks']]==['30 6 * * 1-5','0,15,30,45 * * * *','0 3 * * *'] or [t['timetables'][0]['cron'] for t in found['tasks']]==['30 6 * * 1-5','0-45/15 * * * *','0 3 * * *'],found
    assert found['tasks'][0]['definition']['arguments']==['--Report:Customers','40'] and found['tasks'][2]['problem'],found
    # The plugin, and the warning about an unusual run promised in the README.
    boundary='samples'+secrets.token_hex(12);parts=[f'--{boundary}\r\nContent-Disposition: form-data; name="{k}"\r\n\r\n{v}\r\n'.encode() for k,v in {'packageId':'sample.import','version':'1.0.0','entryAssembly':'CustomerImport.dll'}.items()]
    parts+=[f'--{boundary}\r\nContent-Disposition: form-data; name="files"; filename="{p.name}"\r\n\r\n'.encode()+p.read_bytes()+b'\r\n' for p in (out/'CustomerImport').iterdir()]
    code,row=hosts.api('/api/packages/install','POST',b''.join(parts)+f'--{boundary}--\r\n'.encode(),content='multipart/form-data; boundary='+boundary);assert code==201,(code,row);hosts.activate('sample.import')
    watched={}
    for name,type,payload in [('app','runner.process',lambda n:{'application':'DailyReport','timeoutSeconds':30,'settings':{'Report:Customers':str(40 if n else 0)}}),
                              ('plugin','runner.plugin',lambda n:{'packageId':'sample.import','version':'1.0.0','payload':{'rows':1200 if n else 0}})]:
        code,row=hosts.api('/api/schedules','POST',{'type':type,'name':name,'payload':payload(1),'intervalSeconds':86400,'maxAttempts':1,'watchUnusual':True,'enabled':False});assert code==201,(code,row)
        watched[name]=(row['id'],payload)
    def run_all(count):
        jobs=[hosts.api(f'/api/schedules/{id}/run','POST')[1]['id'] for id,_ in watched.values() for _ in range(count)];[hosts.job(j) for j in jobs]
    run_all(10)
    for id,payload in watched.values():
        schedule=hosts.api('/api/schedules/'+id)[1];schedule=schedule.get('schedule',schedule)
        code,row=hosts.api('/api/schedules/'+id,'PUT',{'payload':payload(0),'revision':schedule['revision'],'intervalSeconds':86400,'maxAttempts':1});assert code==204,(code,row)
    run_all(1)
    unusual=[a for a in hosts.api('/api/alerts')[1] if 'unusual_run' in json.dumps(a)];assert len(unusual)==2,unusual
print('PASS: samples built, registered twice without duplicates, and run: flows, approval, webhook, queue, function, workflow, applications, import, plugin and both unusual-run warnings.')
