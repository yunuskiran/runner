const {chromium}=require('playwright'),fs=require('fs'),path=require('path');
(async()=>{
 const base=process.env.RUNNER_SCREENSHOT_URL,web=process.env.TEST_WEB,read=name=>fs.readFileSync(process.env[name],'utf8').trim();
 const output=path.resolve(__dirname,'../docs/images'),secret='s3cret-value-42';
 const browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/usr/bin/chromium',headless:true,args:['--no-sandbox']});
 try{
  const errors=[],open=async key=>{const context=await browser.newContext({viewport:{width:1440,height:1080},timezoneId:'Europe/Istanbul'}),page=await context.newPage();page.setDefaultTimeout(15000);page.on('pageerror',e=>errors.push(e.message));
    await page.goto(base);await page.locator('input[name=key]').fill(key);await page.getByRole('button',{name:'Sign in'}).click();await page.waitForSelector('#setup',{state:'attached'});return page;};
  const page=await open(read('RUNNER_ADMIN_KEY_FILE')),$=x=>page.locator(x),headers={'X-Runner-Request':'1'};
  const get=async x=>(await page.request.get(base+'/api'+x)).json(),seen=async()=>(await page.request.get(web+'/seen')).json(),check=(ok,text)=>{if(!ok)throw Error(text);};
  const saidBy=(id,text)=>page.waitForFunction(([id,text])=>document.getElementById(id).textContent.includes(text),[id,text]);
  const until=async(fn,text)=>{for(const end=Date.now()+30000;Date.now()<end;await page.waitForTimeout(200))if(await fn())return;throw Error('Timed out: '+text);};
  const item=(list,text)=>page.locator(`#${list} .package-item`,{hasText:text});
  const save=async(dialog,form)=>{await $(`#${form} button:not([type=button])`).click();await page.waitForFunction(id=>!document.getElementById(id).open,dialog);};

  // Connections: mail server, web address with a secret header, secret value, database with a wrong server.
  await $('[data-new=mail]').click();await $('#connection-name').fill('office-mail');await $('#connection-server').fill('127.0.0.1');await $('#connection-port').fill(process.env.TEST_SMTP_PORT);
  await $('#connection-from').fill('runner@example.com');await $('#connection-user').fill('someone');await $('#connection-password').fill(secret);await $('#connection-encrypted').uncheck();
  await $('#connection-form button:not([type=button])').click();await saidBy('connection-status','encrypted connection');
  await $('#connection-user').fill('');await $('#connection-password').fill('');await save('connection-dialog','connection-form');
  page.once('dialog',d=>d.accept('ops@example.com'));await item('connection-list','office-mail').getByRole('button',{name:'Test'}).click();await saidBy('status','accepted the message');
  await $('[data-new=http]').click();await $('#connection-name').fill('orders-api');await $('#connection-url').fill(web+'/api');await $('#connection-header-add').click();
  await $('#connection-headers [data-header]').fill('X-Api-Key');await $('#connection-headers [data-value]').fill(secret);await save('connection-dialog','connection-form');
  await item('connection-list','orders-api').getByRole('button',{name:'Test'}).click();await saidBy('status','status 200');
  await item('connection-list','orders-api').getByRole('button',{name:'Edit'}).click();check(await $('#connection-headers [data-value]').inputValue()==='','A stored value came back to the browser');
  await $('#connection-timeout').fill('20');await save('connection-dialog','connection-form');await item('connection-list','orders-api').getByRole('button',{name:'Test'}).click();
  await until(async()=>(await seen()).keys.length===2,'second test');check((await seen()).keys.every(x=>x===secret),'The stored header was lost');
  await $('[data-new=secret]').click();await $('#connection-name').fill('report-key');await $('#connection-value').fill(secret);await save('connection-dialog','connection-form');
  await $('[data-new=database]').click();await $('#connection-name').fill('sales');await $('#connection-provider').selectOption('Postgres');await $('#connection-server').fill('127.0.0.1');await $('#connection-port').fill('1');await $('#connection-database').fill('sales');await $('#connection-user').fill('app');await $('#connection-password').fill(secret);
  await page.waitForTimeout(100);await $('#connection-dialog').screenshot({path:path.join(output,'setup-connection.png')});await save('connection-dialog','connection-form');
  await item('connection-list','sales').getByRole('button',{name:'Test'}).click();await page.waitForFunction(()=>document.getElementById('status').className.includes('error'));
  check(!JSON.stringify(await get('/connections')).includes(secret),'The API returned a secret');

  // Recipients, the outside monitor and a calendar.
  await $('[data-route-new=Mail]').click();await $('#route-name').fill('Operations team');await $('#route-recipients').fill('ops@example.com\nnight@example.com');await save('route-dialog','route-form');
  await item('route-list','Operations team').getByRole('button',{name:'Send a test'}).click();await saidBy('status','message was sent');
  await $('[data-route-new=Teams]').click();await $('#route-name').fill('Channel');await $('#route-address').fill('https://127.0.0.1:1/?sig='+secret);await $('#route-scope').selectOption('all');await save('route-dialog','route-form');
  await item('route-list','Channel').getByRole('button',{name:'Send a test'}).click();await page.waitForFunction(()=>document.getElementById('status').className.includes('error'));check(!(await $('#status').textContent()).includes(secret),'The address was shown');
  page.once('dialog',d=>d.accept());await item('route-list','Channel').getByRole('button',{name:'Delete'}).click();await page.waitForFunction(()=>!document.getElementById('route-list').textContent.includes('Channel'));
  await $('#monitor-url').fill(web+'/beat');await $('#monitor-minutes').fill('1');await $('#monitor-form button:not([type=button])').click();await saidBy('monitor-status','every 1 minutes');
  await $('#monitor-test').click();await saidBy('monitor-status','received the signal');
  await $('#calendar-new').click();await $('#calendar-name').fill('Office');await $('#calendar-dates').fill('2027-13-01');await $('#calendar-form button:not([type=button])').click();await saidBy('calendar-status','year-month-day');
  await $('#calendar-dates').fill('2027-01-01 New Year');
  await $('#calendar-file').setInputFiles({name:'h.ics',mimeType:'text/calendar',buffer:Buffer.from('BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nDTSTART;VALUE=DATE:20270408\r\nDTEND;VALUE=DATE:20270410\r\nSUMMARY:Spring\r\n  break\r\nEND:VEVENT\r\nBEGIN:VEVENT\r\nDTSTART:20270501T100000Z\r\nSUMMARY:Lunch\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n')});
  await saidBy('calendar-status','2 days added');check(await $('#calendar-dates').inputValue()==='2027-01-01 New Year\n2027-04-08 Spring break\n2027-04-09 Spring break','Unexpected days '+await $('#calendar-dates').inputValue());
  await $('#calendar-dialog').screenshot({path:path.join(output,'setup-calendar.png')});await save('calendar-dialog','calendar-form');await item('calendar-list','Office').getByText('3 days off').waitFor();
  await $('#setup').scrollIntoViewIfNeeded();await $('#setup').screenshot({path:path.join(output,'setup.png')});

  // An application receives the stored value; neither its log nor its job shows it.
  let r=await page.request.put(base+'/api/applications/env',{headers,data:{revision:0,definition:{fileName:'/usr/bin/printenv',allowAdditionalArguments:true}}});check(r.ok(),'Application refused '+await r.text());
  await $('#application-setup').click();await page.locator('[data-application=env]').first().click();await $('#application-secret-add').click();
  await $('#application-secrets input').fill('Api:Key');await $('#application-secrets select').selectOption('secret/report-key');await $('#application-form').screenshot({path:path.join(output,'application-secrets.png')});
  await $('#application-form button[type=submit]').click();await page.waitForFunction(()=>!document.getElementById('application-dialog').open);
  check((await get('/applications')).applications[0].definition.secretSettings['Api:Key']==='secret/report-key','Secret setting was not saved');
  r=await page.request.post(base+'/api/jobs',{headers,data:{type:'runner.process',payload:{application:'env',arguments:['Api__Key']},maxAttempts:1}});const env=(await r.json()).id;
  await until(async()=>(await get('/jobs/'+env)).state==='Succeeded','application run');
  await page.goto(base+'/?job='+env);await page.waitForSelector('#job-detail[open]');await saidBy('job-log','***');check(!(await $('#job-detail').textContent()).includes(secret),'The secret was shown');
  if(page.url().includes('job='))throw Error('The link stayed in the address');await $('#close-detail').click();await page.waitForSelector('#setup');

  // Schedules: every few days, last working day with the calendar, no second run.
  await page.waitForFunction(()=>document.querySelectorAll('#process-calendar option').length===2&&document.querySelectorAll('#process-application option').length===1);
  await $('#process-timetable summary').click();await $('#process-schedule-name').fill('Month end');await $('#process-repeat').selectOption('workday');await $('#process-rule [data-rule=time]').fill('18:00');await $('#process-calendar').selectOption('Office');
  check(!await $('#process-time').isVisible()&&!await $('#process-rule [data-rule=from]').isVisible(),'Fields of another timetable are shown');
  await $('#process-operation').screenshot({path:path.join(output,'application-timetable.png')});
  await $('#process-schedule').click();await saidBy('status','Application schedule created');
  const monthly=(await get('/schedules')).find(x=>x.name==='Month end');check(monthly.overlapPolicy==='Skip'&&monthly.holidayCalendar==='Office'&&JSON.parse(monthly.rule).count===-1,'Unexpected schedule '+JSON.stringify(monthly));
  await page.locator(`[data-schedule="${monthly.id}"][data-schedule-action=open]`).click();await page.waitForSelector('#schedule-detail[open]');
  check(await $('#edit-rule [data-rule=nth]').inputValue()==='-1'&&await $('#edit-calendar').inputValue()==='Office','The editor lost the timetable');
  await $('#edit-rule [data-rule=every]').selectOption('week');await $('#edit-rule [data-rule=count]').fill('2');await $('#edit-rule [data-rule=from]').fill('2027-01-04');await $('#schedule-edit button').first().click();await saidBy('schedule-edit-status','at least one day');
  await $('#edit-rule .rule-days input[value="1"]').check();await $('#edit-overlap').selectOption('Wait');await $('#schedule-edit button').first().click();await saidBy('schedule-edit-status','Saved.');
  await $('#schedule-detail').screenshot({path:path.join(output,'schedule-rule.png')});await $('#close-schedule').click();
  await page.locator('.schedule-item',{hasText:'Every 2 weeks on Monday at 18:00'}).getByText('waits for the previous run').waitFor();
  page.once('dialog',d=>d.accept());await item('calendar-list','Office').getByRole('button',{name:'Delete'}).click();await saidBy('status','still uses this calendar');
  await $('#schedule-name').fill('Plain interval');await $('#interval').fill('3600');await $('#schedule button').last().click();await saidBy('status','Schedule created');check((await get('/schedules')).some(x=>x.name==='Plain interval'&&x.rule===null&&x.overlapPolicy==='Skip'),'Interval schedule');

  // A failed job reaches the mailbox by itself, and Runner calls the monitor by itself.
  r=await page.request.post(base+'/api/jobs',{headers,data:{type:'runner.process',payload:{application:'env',arguments:['MISSING']},maxAttempts:1}});const failed=(await r.json()).id;
  const mail=async()=>(await seen()).mails.map(x=>x.replace(/=\r?\n/g,'').replace(/=3D/g,'=')).find(x=>x.includes(failed)||Buffer.from(x.split('\n\n').slice(1).join('').replace(/\s/g,''),'base64').toString().includes(failed));
  await until(mail,'alert by mail');check((await seen()).mails.some(x=>x.includes('failed')||x.includes('Runner')),'Unexpected mail');
  await until(async()=>(await seen()).beats>=2,'own signal to the monitor');

  // An arriving file starts a schedule; what follows depends on the result, and a rule on the output decides what a failure is.
  const folder=fs.mkdtempSync(path.join(require('os').tmpdir(),'runner-arrivals-'));
  try{
    r=await page.request.put(base+'/api/applications/import',{headers,data:{revision:0,definition:{fileName:'/bin/cat',allowAdditionalArguments:true}}});check(r.ok(),'Application refused '+await r.text());
    await $('#application-setup').click();await page.locator('[data-application=import]').first().click();await $('#application-fail').fill('ERROR\nmissing column');await $('#application-files').fill('/tmp/*/x');
    await $('#application-form button[type=submit]').click();await saidBy('application-status','work in the name only');await $('#application-files').fill('');
    await $('#application-fail').scrollIntoViewIfNeeded();await $('#application-dialog').screenshot({path:path.join(output,'application-rules.png')});
    await $('#application-form button[type=submit]').click();await page.waitForFunction(()=>!document.getElementById('application-dialog').open);
    check((await get('/applications')).applications.find(x=>x.name==='import').definition.failOnOutput.join()==='ERROR,missing column','Rules were not saved');
    const plan=async(application,name,fields)=>{if(!await $('#process-schedule-name').isVisible())await $('#process-timetable summary').click();await $('#process-application').selectOption(application);await $('#process-schedule-name').fill(name);await $('#process-repeat').selectOption('none');await fields?.();await $('#process-schedule').click();
      await page.waitForFunction(name=>document.getElementById('schedule-list').textContent.includes(name),name);return (await get('/schedules')).find(x=>x.name===name);};
    const good=await plan('env','Send the result'),bad=await plan('env','Tell the support team');check(!good.enabled,'A schedule without a timetable is active');
    const files=await plan('import','Import orders',async()=>{await $('#process-parameters [data-arguments]').fill('{file:path}');await $('#process-success').selectOption(good.id);await $('#process-failure').selectOption(bad.id);await $('#process-operation').screenshot({path:path.join(output,'schedule-followup.png')});});
    check(files.onSuccessId===good.id&&files.onFailureId===bad.id,'Follow-ups were not saved');await page.locator('.schedule-item',{hasText:'Import orders'}).getByText('No timetable · started by a file').waitFor();
    fs.mkdirSync(path.join(folder,'orders'));fs.writeFileSync(path.join(folder,'orders','old.csv'),'old');
    await page.reload();await page.waitForFunction(()=>document.getElementById('file-list').textContent.includes('No folder'));await $('#file-new').click();check(await $('#file-schedule').inputValue()===files.id&&!await $('#file-hint').isVisible(),'The schedule with the file is not offered first');
    await $('#file-folder').fill(folder);await $('#file-browse').click();await $('#file-picker').getByText('orders').click();await page.waitForFunction(x=>document.getElementById('file-folder').value===x,path.join(folder,'orders'));
    await $('#file-pattern').fill('*.csv');await $('#file-settle').fill('1');await save('file-dialog','file-form');
    await until(async()=>(await get('/file-triggers')).triggers[0].ready,'first look at the folder');
    const history=async id=>(await get('/schedules/'+id)).runs,ended=(id,n)=>until(async()=>(await history(id)).filter(x=>x.finishedUtc).length===n,'run of '+id);
    fs.writeFileSync(path.join(folder,'orders','monday.csv'),'a;b');fs.writeFileSync(path.join(folder,'orders','notes.txt'),'x');await ended(files.id,1);await ended(good.id,1);
    fs.writeFileSync(path.join(folder,'orders','tuesday.csv'),'ERROR: no data');await ended(files.id,2);await ended(bad.id,1);
    const runs=await history(files.id);check(runs.map(x=>x.file+x.outcome+x.errorCode).join()==='tuesday.csvDeadLetteroutput_shows_failure,monday.csvSucceedednull','Unexpected runs '+JSON.stringify(runs));check((await history(good.id)).length===1,'The wrong schedule followed');
    await page.evaluate(id=>openSchedule(id),files.id);await page.locator('#schedule-runs').getByText('File tuesday.csv').waitFor();check(await $('#edit-failure').inputValue()===bad.id,'The editor lost the follow-up');await $('#schedule-runs').scrollIntoViewIfNeeded();await $('#schedule-detail').screenshot({path:path.join(output,'file-runs.png')});
    await $('#edit-success').selectOption(files.id);await $('#schedule-edit button').first().click();await saidBy('schedule-edit-status','in a circle');await $('#close-schedule').click();
    r=await page.request.post(`${base}/api/schedules/${files.id}/run`,{headers});check(r.status()===409,'A schedule was started without its file');r=await page.request.delete(`${base}/api/schedules/${bad.id}`,{headers});check(r.status()===409&&(await r.text()).includes('Import orders'),'A linked schedule was deleted');

    // Maintenance: nothing starts until it ends.
    await $('#maintenance summary').click();const local=await page.evaluate(()=>{const d=new Date(Date.now()+36e5);return new Date(d-d.getTimezoneOffset()*6e4).toISOString().slice(0,16);});
    await $('#maintenance-to').fill(local);await $('#maintenance-note').fill('Server updates');await $('#maintenance-form button').click();await page.locator('#maintenance-now',{hasText:'Server updates'}).waitFor();
    await $('#maintenance').screenshot({path:path.join(output,'maintenance.png')});r=await page.request.post(base+'/api/jobs',{headers,data:{type:'runner.process',payload:{application:'env',arguments:[]},maxAttempts:1}});const held=(await r.json()).id;
    await page.waitForTimeout(3000);check((await get('/jobs/'+held)).state==='Pending'&&(await get(`/jobs/${held}/why`)).code==='maintenance','A job started during maintenance');
    await page.locator('[data-maintenance]').click();await until(async()=>(await get('/jobs/'+held)).state==='Succeeded','job after maintenance');await page.waitForFunction(()=>document.getElementById('maintenance-now').hidden);

    // Daily summary: sent at once for a look.
    await item('route-list','Operations team').getByRole('button',{name:'Edit'}).click();await $('#route-summary').check();await $('#route-time').fill('07:30');await $('#route-dialog').screenshot({path:path.join(output,'setup-alerts.png')});await save('route-dialog','route-form');
    await item('route-list','Operations team').getByText('daily summary at 07:30').waitFor();await item('route-list','Operations team').getByRole('button',{name:'Send the summary now'}).click();await saidBy('status','summary was sent');
    check((await seen()).mails.some(x=>x.includes('Daily summary')),'No summary mail');

    // Several files: one run when the set is complete.
    const batch=await plan('import','Import a set',async()=>{await $('#process-parameters [data-arguments]').fill('{file:path}');await $('#process-ready').fill('23:59');});check(batch.readyBy==='23:59','The time of the result was not saved');
    await page.locator('.schedule-item',{hasText:'Import a set'}).getByText('result needed by 23:59').waitFor();fs.mkdirSync(path.join(folder,'sets'));await page.reload();await page.waitForFunction(()=>document.getElementById('file-list').textContent.includes('orders'));
    await $('#file-new').click();await $('#file-schedule').selectOption(batch.id);await $('#file-folder').fill(path.join(folder,'sets'));await $('#file-mode').selectOption('Complete');await $('#file-pattern').fill('*.csv');await $('#file-settle').fill('1');
    await $('#file-form button:not([type=button])').click();await saidBy('file-status','every file that belongs together');await $('#file-pattern').fill('orders-*.csv;prices.csv');await page.evaluate(()=>{document.getElementById('file-status').textContent='';});await $('#file-dialog').screenshot({path:path.join(output,'setup-files.png')});await save('file-dialog','file-form');
    await item('file-list','sets').getByText('when all files are there').waitFor();await until(async()=>(await get('/file-triggers')).triggers.every(x=>x.ready),'look at the second folder');
    fs.writeFileSync(path.join(folder,'sets','orders-1.csv'),'a');await page.waitForTimeout(4000);check((await history(batch.id)).length===0,'An incomplete set started');fs.writeFileSync(path.join(folder,'sets','prices.csv'),'b');await ended(batch.id,1);
    check((await history(batch.id))[0].file==='orders-1.csv, prices.csv','Unexpected files '+JSON.stringify(await history(batch.id)));
    await page.evaluate(id=>openSchedule(id),batch.id);check(await $('#edit-ready').inputValue()==='23:59','The editor lost the time of the result');await $('#edit-ready').fill('');await $('#schedule-edit button').first().click();await saidBy('schedule-edit-status','Saved');check((await get('/schedules')).find(x=>x.id===batch.id).readyBy===null,'The time of the result stayed');await $('#close-schedule').click();

    // A program with a kept version, a check of its result and a new version beside it.
    const install=(place,script)=>{fs.mkdirSync(path.join(folder,place),{recursive:true});fs.writeFileSync(path.join(folder,place,'nightly'),'#!/bin/sh\n'+script+'\n');fs.chmodSync(path.join(folder,place,'nightly'),0o755);};
    install('v1','echo "rows 10"');install('v2','echo "rows 11"; echo "warning: slow"');
    r=await page.request.put(base+'/api/applications/nightly',{headers,data:{revision:0,definition:{fileName:path.join(folder,'v1','nightly'),arguments:[]}}});check(r.ok(),'Application refused '+await r.text());
    const setUp=async()=>{await $('#application-setup').click();await page.locator('[data-application=nightly]').first().click();await page.waitForSelector('#application-form:not([hidden])');},saved=async()=>{await $('#application-form button[type=submit]').click();await page.waitForFunction(()=>!document.getElementById('application-dialog').open);return (await get('/applications')).applications.find(x=>x.name==='nightly').definition;};
    const runIt=async()=>{const id=(await (await page.request.post(base+'/api/jobs',{headers,data:{type:'runner.process',payload:{application:'nightly'},maxAttempts:1}})).json()).id;await until(async()=>['Succeeded','DeadLetter'].includes((await get('/jobs/'+id)).state),'run of nightly');return get('/jobs/'+id);};
    await setUp();await $('#application-check').selectOption('sales');await $('#application-check-sql').fill('SELECT COUNT(*) FROM sales WHERE loaded_at >= @started');await $('#application-keep').selectOption('Button');await $('#application-disk').fill('1');await $('#application-before-folders').fill(folder);await $('#application-before-databases input').first().check();
    await $('#application-disk').scrollIntoViewIfNeeded();await $('#application-dialog').screenshot({path:path.join(output,'application-before.png')});
    await $('#application-check').scrollIntoViewIfNeeded();await $('#application-dialog').screenshot({path:path.join(output,'application-check.png')});let kept=await saved();check(kept.check.connection==='sales'&&kept.keepVersions==='Button'&&!kept.trial,'The check or the kept version was not saved');check(kept.before.freeGigabytes===1&&kept.before.folders[0]===folder&&kept.before.databases.includes('sales'),'What to check before the start was not saved');
    r=await page.request.delete(base+'/api/connections/database/sales',{headers});check(r.status()===409,'A connection that a check needs was deleted');
    await setUp();check((await $('#application-check-sql').inputValue()).includes('@started'),'The form lost the query');check(await $('#application-before-folders').inputValue()===folder,'The form lost what to check before the start');await $('#application-before-folders').fill('');await $('#application-disk').fill('');for(const box of await $('#application-before-databases input:checked').all())await box.uncheck();await $('#application-check').selectOption('');await $('#trial-choose').click();await page.locator('[data-program]',{hasText:'nightly'}).waitFor();
    await $('#picker-path').fill(path.join(folder,'v2'));await $('#picker-go').click();await page.waitForFunction(x=>document.getElementById('picker-path').value===x,path.join(folder,'v2'));await page.locator('[data-program]',{hasText:'nightly'}).click();await page.waitForSelector('#trial-box:not([hidden])');
    await $('#trial-settings').fill('Report:Output=/tmp/test');await $('#trial-sure').check();await $('#trial-choose').scrollIntoViewIfNeeded();await $('#application-dialog').screenshot({path:path.join(output,'application-trial.png')});kept=await saved();check(kept.trial.fileName===path.join(folder,'v2','nightly')&&!kept.check&&!kept.before,'The new version was not saved');
    check((await runIt()).state==='Succeeded','The real run failed');await until(async()=>(await get('/applications/nightly/trials')).some(x=>x.differences),'comparison');
    await $('#application-setup').click();await page.locator('[data-application=nightly][data-trials]').click();await $('#trials-list').getByText('rows 11').waitFor();await $('#application-dialog').screenshot({path:path.join(output,'application-compare.png')});
    page.once('dialog',d=>d.accept());await $('#trials-accept').click();await saidBy('application-status','now runs the new version');await $('#application-close').click();check((await runIt()).resultJson.includes('rows 11'),'The new version was not installed');
    // The next version is broken: an operator runs the job again with the one before.
    install('v2','echo broken; exit 3');const broken=await runIt();check(broken.errorCode==='process_exit_3','The broken version did not fail');const operator=await open(read('RUNNER_OPERATOR_KEY_FILE'));await operator.evaluate(id=>openJob(id),broken.id);
    await operator.locator('#run-previous').waitFor();await operator.locator('#job-detail').screenshot({path:path.join(output,'previous-version.png')});await operator.locator('#run-previous').click();await until(async()=>(await get('/jobs/'+broken.id)).state==='Succeeded','run with the previous version');
    check((await get('/jobs/'+broken.id)).resultJson.includes('rows 11'),'Another version ran');await operator.context().close();check(!JSON.stringify(await get('/audit')).includes(folder),'The audit trail holds a path');

    // A schedule with a label fails twice the same way; the note about the first failure is shown at the second.
    install('v2','echo "Exception: disk 7 is full" >&2; exit 3');r=await page.request.post(base+'/api/schedules',{headers,data:{name:'labelled',type:'runner.process',payload:{application:'nightly'},enabled:false,intervalSeconds:3600,maxAttempts:1}});check(r.ok(),'Schedule refused '+await r.text());const labelled=await r.json();
    await page.evaluate(()=>refresh());await page.evaluate(id=>openSchedule(id),labelled.id);await $('#edit-resource').fill('Logo database');await $('#schedule-edit button').first().click();await saidBy('schedule-edit-status','Saved');await $('#close-schedule').click();check((await get('/schedules')).find(x=>x.id===labelled.id).resource==='Logo database','The label was not saved');
    const failOnce=async()=>{const id=(await (await page.request.post(base+`/api/schedules/${labelled.id}/run`,{headers})).json()).id;await until(async()=>(await get('/jobs/'+id)).state==='DeadLetter','failure');return id;};
    const once=await failOnce();check((await get('/jobs/'+once)).resource==='Logo database','The job has no label');await page.evaluate(id=>openJob(id),once);await $('#job-history').getByText('No, this error is new').waitFor();await $('#job-solution').fill('Emptied the temp folder');await $('#job-history button').click();await $('#job-history-solution').getByText('Emptied the temp folder').waitFor();await $('#job-detail .secondary').first().click();
    const again=await failOnce();await page.evaluate(id=>openJob(id),again);await $('#job-history').getByText('2 times in the last').waitFor();await $('#job-history-solution').getByText('Emptied the temp folder').waitFor();await $('#job-detail').screenshot({path:path.join(output,'job-history.png')});check(!JSON.stringify(await get('/audit')).includes('Emptied'),'The audit trail holds the note');await $('#close-detail').click();
  }finally{fs.rmSync(folder,{recursive:true,force:true});}

  // Operators plan with calendars but never see the set-up of connections and recipients.
  const other=await open(read('RUNNER_OPERATOR_KEY_FILE'));await other.waitForFunction(()=>document.getElementById('calendar-list').textContent.includes('Office'));
  check(!await other.locator('#setup-admin').isVisible(),'Operator sees the administrator set-up');
  for(const x of ['/connections','/alert-routes','/file-triggers'])check((await other.request.get(base+'/api'+x)).status()===403,x+' was readable for an operator');
  check(!JSON.stringify(await get('/audit')).includes(secret),'The audit trail holds a secret');

  await page.setViewportSize({width:390,height:844});check(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+1),'Mobile overflow');
  if(errors.length)throw Error(errors.join('\n'));
  console.log('PASS: connections, tests, recipients, monitor, calendars, stored application values, calendar rules, overlap choice, alert mail, arriving files, follow-ups, output rules, maintenance, daily summary, sets of files, result checks, kept and compared versions, roles and mobile layout; screenshots captured.');
 }catch(error){try{const p=browser.contexts()[0].pages()[0];console.error('Status: '+await p.locator('#status').textContent());await p.screenshot({path:process.env.FAILURE_SCREENSHOT||path.join(require('os').tmpdir(),'setup-failure.png')});}catch{}throw error;}finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
