const {chromium}=require('playwright'),fs=require('fs'),path=require('path');
(async()=>{
 const base=process.env.RUNNER_SCREENSHOT_URL,key=fs.readFileSync(process.env.RUNNER_KEY_FILE,'utf8').trim();
 const output=path.resolve(__dirname,'../docs/images');fs.mkdirSync(output,{recursive:true});
 const browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/usr/bin/chromium',headless:true,args:['--no-sandbox']});
 try{
  const context=await browser.newContext({viewport:{width:1440,height:1080},timezoneId:process.env.RUNNER_BROWSER_TIMEZONE||'Australia/Sydney'}),page=await context.newPage(),errors=[];page.on('pageerror',error=>errors.push(error.message));
  // waitForFunction does not await async predicates (a promise is truthy), so poll with evaluate instead.
  const until=async(check,arg)=>{for(const end=Date.now()+30000;Date.now()<end;await page.waitForTimeout(150))if(await page.evaluate(check,arg))return;throw Error('Timed out: '+check);};
  await page.goto(base);await page.locator('input[name=key]').fill(key);await page.getByRole('button',{name:'Sign in'}).click();
  await page.waitForFunction(()=>document.querySelectorAll('#node-list [data-node-drain]').length===2);
  const node=(await (await page.request.get(base+'/api/nodes')).json()).find(n=>n.name==='dashboard-worker-a');
  await page.locator(`[data-node-drain="${node.id}"]`).click();
  await until(async id=>(await (await fetch('/api/nodes')).json()).some(n=>n.id===id&&n.state==='Drained'),node.id);
  await page.locator('#nodes-refresh').click();await page.waitForFunction(()=>document.getElementById('node-list').textContent.includes('Drained'));
  await page.locator('#nodes').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'worker-servers.png')});
  await page.locator(`[data-node-drain="${node.id}"]`).click();
  await page.locator('#workflow-name').fill('order-fulfilment');
  await page.locator('#workflow-steps').fill(JSON.stringify([{key:'validate',job:{type:'sample.echo',payload:{delayMs:100}}},{key:'invoice',dependsOn:['validate'],job:{type:'sample.echo',payload:{delayMs:100}}},{key:'notify',dependsOn:['invoice'],job:{type:'sample.echo',payload:{}}}],null,2));
  await page.locator('#workflow-create button').click();await page.waitForSelector('[data-workflow]');
  const id=await page.locator('[data-workflow]').first().getAttribute('data-workflow');
  await until(async id=>{const run=await (await fetch('/api/workflows/'+id)).json();return run.jobs.length===3&&run.jobs.every(j=>j.state==='Succeeded');},id);
  await page.locator('#workflows').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'dependency-workflows.png')});
  await page.locator('[data-workflow]').first().click();await page.waitForSelector('#job-detail[open]');
  if(await page.locator('#job-why').isVisible())throw Error('job banner shown on workflow details');
  await page.screenshot({path:path.join(output,'workflow-run.png')});await page.locator('#close-detail').click();
  // "Why isn't it running?" banner on a delayed job.
  const later=await (await page.request.post(base+'/api/jobs',{headers:{'X-Runner-Request':'1'},data:{type:'sample.echo',payload:{},delaySeconds:900}})).json();
  const details=page.locator(`[data-action="details"][data-id="${later.id}"]`);
  await until(async()=>{await refresh();return true;});await details.click();await page.waitForSelector('#job-detail[open]');
  await page.waitForFunction(()=>{const box=document.getElementById('job-why');return !box.hidden&&box.classList.contains('why-waiting')&&box.textContent.startsWith('Scheduled for ');});
  await page.screenshot({path:path.join(output,'job-why.png')});await page.locator('#close-detail').click();
  if(!(await page.locator('#job-why').isHidden()))throw Error('job banner still visible after closing');
  // A failing explainer must not keep the details dialog from opening.
  await page.route('**/why',route=>route.fulfill({status:500,body:'{}'}));
  await details.click();await page.waitForSelector('#job-detail[open]',{timeout:5000});
  if(!(await page.locator('#job-why').isHidden()))throw Error('job banner shown without an explanation');
  await page.locator('#close-detail').click();await page.unroute('**/why');
  await page.locator('#cron-expression').fill('0 9 * * 1-5');await page.locator('#cron-timezone').fill('Australia/Sydney');await page.locator('#cron-misfire').selectOption('CatchUp');await page.locator('#schedule-name').fill('Morning report');await page.locator('#schedule-deadline').fill('30');
  const created=page.waitForResponse(response=>response.url().endsWith('/api/schedules')&&response.request().method()==='POST');
  await page.locator('#schedule button').click();if((await created).status()!==201)throw Error('Calendar UI submission failed');
  await page.waitForFunction(()=>document.getElementById('schedule-list').textContent.includes('Australia/Sydney'));
  await page.locator('#schedules').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'calendar-schedules.png')});
  // An ordinary .NET application: parameters from form fields, log lines while it runs, and a timetable.
  // Set up without a configuration file: choose the program, tick its settings.
  const dialog=page.locator('#application-dialog');
  await page.locator('#application-setup').click();await page.waitForSelector('#application-dialog[open]');
  if(!(await page.locator('#application-list').textContent()).includes('echo'))throw Error('Configured application missing');
  await page.locator('#application-add').click();await page.locator('#picker-list button',{hasText:'▸ usr'}).click();await page.locator('#picker-list button',{hasText:'↑ Up'}).click();
  await page.waitForFunction(()=>document.getElementById('picker-path').value==='/');
  await page.locator('#picker-path').fill('/missing');await page.locator('#picker-go').click();await page.waitForFunction(()=>document.getElementById('application-status').textContent.includes('not available'));
  await page.locator('#picker-path').fill(process.env.TEST_APP_FOLDER);await page.locator('#picker-path').press('Enter');
  const program=page.locator('#picker-list button',{hasText:'▣ Runner.TestApp'});await program.waitFor();
  await dialog.screenshot({path:path.join(output,'application-picker.png')});await program.click();
  await page.waitForFunction(()=>document.getElementById('application-found').textContent==='.NET 11 application. Settings read from appsettings.json.');
  if(!(await page.locator('#application-attach').isChecked()))throw Error('Log collection not preselected');
  await page.locator('#application-name').fill('report');
  await page.locator('#application-search').fill('report');await page.locator('#application-settings input[value="Report:Day"]').check();
  await page.locator('#application-extra').fill('Mail:*');await page.locator('#application-extra-add').click();
  await dialog.screenshot({path:path.join(output,'application-setup.png')});
  await page.locator('#application-form summary').click();await page.locator('#application-arguments').fill('slow-host');await page.locator('#application-environment').fill('DOTNET_ROOT='+process.env.TEST_APP_RUNTIME);
  await page.locator('#application-form button[type=submit]').click();
  await page.waitForFunction(()=>!document.getElementById('application-dialog').open||document.getElementById('application-status').textContent);
  if(await dialog.isVisible())throw Error('Application not saved: '+await page.locator('#application-status').textContent());
  if(await page.locator('#process-application').inputValue()!=='report')throw Error('New application is not selected');
  if(await page.locator('#process-parameters [data-arguments]').count())throw Error('Arguments offered although the application does not allow them');
  // Editing starts from the saved choices.
  await page.locator('#application-setup').click();await page.locator('[data-application=report]:not([data-remove])').click();await page.waitForSelector('#application-form:not([hidden])');
  if(!(await page.locator('#application-settings input[value="Report:Day"]').isChecked())||!(await page.locator('#application-settings input[value="Mail:*"]').isChecked())||await page.locator('#application-arguments').inputValue()!=='slow-host')throw Error('Saved application not shown for editing');
  await page.locator('#application-close').click();
  // Tasks exported from Windows Task Scheduler become applications with paused schedules.
  const exported=(name,command,trigger)=>`<Task xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task"><RegistrationInfo><URI>\\Reports\\${name}</URI></RegistrationInfo><Triggers><CalendarTrigger><StartBoundary>2024-01-15T03:15:00</StartBoundary>${trigger}</CalendarTrigger></Triggers><Settings><ExecutionTimeLimit>PT1H</ExecutionTimeLimit></Settings><Actions><Exec><Command>${command}</Command><Arguments>"%s" "night run"</Arguments></Exec></Actions></Task>`;
  const daily='<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>',tasks='<?xml version="1.0" encoding="UTF-16"?><Tasks>'+exported('Gece raporu','/usr/bin/printf',daily)+exported('Cleanup script','/bin/sh',daily)+'</Tasks>';
  await page.locator('#application-setup').click();await page.locator('#application-import').click();
  await page.locator('#import-file').setInputFiles({name:'tasks.xml',mimeType:'text/xml',buffer:Buffer.concat([Buffer.from([0xff,0xfe]),Buffer.from(tasks,'utf16le')])});
  await page.waitForSelector('#import-found:not([hidden])');if(!(await page.locator('#import-summary').textContent()).startsWith('1 of 2 tasks'))throw Error('Unexpected import summary');
  if(await page.locator('[data-task="1"]').isEnabled()||!(await page.locator('#import-list').textContent()).includes('Command shells cannot'))throw Error('A shell task can be imported');
  await dialog.screenshot({path:path.join(output,'task-import.png')});
  await page.locator('#import-zone').fill('Europe/Istanbul');await page.locator('#import-run').click();await page.getByText('Imported as Gece-raporu').waitFor();
  await page.locator('#application-status',{hasText:'1 of 1 tasks imported. Their schedules are paused'}).waitFor(); // Written after the lists are reloaded.
  await page.locator('#application-close').click();
  const moved=(await (await page.request.get(base+'/api/schedules')).json()).find(x=>x.name==='Gece raporu');
  if(moved.enabled||moved.cron!=='15 3 * * *'||moved.timeZoneId!=='Europe/Istanbul'||moved.maxAttempts!==1||!moved.watchUnusual||moved.payload!=='{"application":"Gece-raporu","timeoutSeconds":3600}')throw Error('Unexpected import '+JSON.stringify(moved));
  await page.locator('#process-application').selectOption('report');
  await page.locator('[data-setting="Report:Day"]').fill('2026-12-22');await page.locator('[data-section="Mail:"]').fill('To=team=a\n\nCopy = yes');
  const run=page.waitForResponse(r=>r.url().endsWith('/api/jobs')&&r.request().method()==='POST');await page.locator('#process-submit').click();
  const queued=await run;if(queued.status()!==201)throw Error('Application run refused: '+await queued.text());
  const sent=JSON.stringify(queued.request().postDataJSON().payload.settings);
  if(sent!=='{"Report:Day":"2026-12-22","Mail:To":"team=a","Mail:Copy":"yes"}')throw Error('Unexpected settings '+sent);
  const app=await queued.json();await until(async id=>(await (await fetch('/api/jobs/'+id)).json()).state==='Running',app.id);
  await until(async()=>{await refresh();return true;});await page.locator(`[data-action="details"][data-id="${app.id}"]`).click();
  await page.waitForFunction(()=>document.getElementById('job-log').textContent.includes('started day=2026-12-22'),null,{timeout:8000});
  if((await page.locator('#job-log').textContent()).includes('finished'))throw Error('Log appeared only after the application ended');
  await page.waitForFunction(()=>document.getElementById('job-log').textContent.includes('finished'),null,{timeout:20000});
  await page.locator('#job-detail').screenshot({path:path.join(output,'application-log.png')});await page.locator('#close-detail').click();
  await page.locator('#process-timetable summary').click();await page.locator('#process-schedule-name').fill('Weekly application');await page.locator('#process-repeat').selectOption('weekly');await page.locator('#process-weekday').selectOption('5');await page.locator('#process-time').fill('18:30');
  await page.locator('#process-operation').screenshot({path:path.join(output,'application-parameters.png')});
  const timetable=page.waitForResponse(r=>r.url().endsWith('/api/schedules')&&r.request().method()==='POST');await page.locator('#process-schedule').click();
  const planned=await timetable;if(planned.status()!==201)throw Error('Application schedule refused');
  const plan=planned.request().postDataJSON();if(plan.cron!=='30 18 * * 5'||plan.maxAttempts!==1||plan.payload.timeoutSeconds!==300)throw Error('Unexpected schedule '+JSON.stringify(plan));
  await page.waitForFunction(()=>document.getElementById('schedule-list').textContent.includes('Weekly application'));
  if(!(await page.locator('.schedule-item',{hasText:'Weekly application'}).textContent()).includes('no retry'))throw Error('Attempt limit not shown');
  await page.locator('.schedule-item',{hasText:'Weekly application'}).locator('[data-schedule-action=open]').click();await page.waitForSelector('#schedule-detail[open]');
  if(await page.locator('#edit-payload').isVisible())throw Error('JSON shown for an application schedule');
  if(await page.locator('#edit-fields [data-setting="Report:Day"]').inputValue()!=='2026-12-22')throw Error('Schedule parameters not shown');
  await page.locator('#edit-fields [data-setting="Report:Day"]').fill('2027-01-01');await page.locator('#edit-attempts').fill('2');
  await page.locator('#schedule-edit button').first().click();await page.waitForFunction(()=>document.getElementById('schedule-edit-status').textContent==='Saved.');
  await page.locator('#schedule-detail').screenshot({path:path.join(output,'application-schedule.png')});
  const saved=(await (await page.request.get(base+'/api/schedules')).json()).find(x=>x.name==='Weekly application');
  if(saved.maxAttempts!==2||JSON.parse(saved.payload).settings['Report:Day']!=='2027-01-01'||JSON.parse(saved.payload).settings['Mail:To']!=='team=a')throw Error('Schedule edit lost data '+JSON.stringify(saved));
  await page.locator('#close-schedule').click();
  // Unusual runs: ten runs print three lines, the next one succeeds without printing anything.
  const call=async(method,url,data)=>{const r=await page.request[method](base+url,{headers:{'X-Runner-Request':'1'},data});if(!r.ok())throw Error(url+' '+r.status()+' '+await r.text());return r;};
  const get=async url=>(await page.request.get(base+url)).json();
  const watched=await (await call('post','/api/schedules',{type:'runner.process',name:'Watched application',cron:'0 3 1 1 *',maxAttempts:1,watchUnusual:true,payload:{application:'echo',arguments:['%s\\n','one','two','three']}})).json();
  for(let i=0;i<10;i++)await call('post',`/api/schedules/${watched.id}/run`);
  const measuredRuns=n=>until(async([id,n])=>(await (await fetch('/api/schedules/'+id)).json()).runs.filter(r=>r.measures).length===n,[watched.id,n]);
  await measuredRuns(10);await until(async()=>{await refresh();return true;});
  await page.locator('.schedule-item',{hasText:'Watched application'}).getByRole('button',{name:'Open'}).click();await page.waitForSelector('#schedule-detail[open]');
  if(!await page.locator('#edit-unusual').isChecked()||!(await page.locator('#edit-learning').textContent()).includes('last 10 usual runs'))throw Error('Learning state not shown');
  await page.locator('#edit-fields [data-arguments]').fill('\\c');await page.locator('#schedule-edit button').first().click();await page.waitForFunction(()=>document.getElementById('schedule-edit-status').textContent==='Saved.');
  await call('post',`/api/schedules/${watched.id}/run`);await measuredRuns(11);await page.evaluate(id=>openSchedule(id),watched.id);
  await page.getByText('usually 3').waitFor();await page.locator('#schedule-runs').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'unusual-run.png')});
  if(!(await page.evaluate(async()=>(await (await fetch('/api/alerts')).json()).some(a=>a.errorCode==='unusual_run'&&!a.acknowledged))))throw Error('No alert for the unusual run');
  await page.getByRole('button',{name:'This was normal'}).click();await page.getByText('Accepted as normal').waitFor();await page.locator('#close-schedule').click();
  if(!(await page.evaluate(async()=>(await (await fetch('/api/alerts')).json()).every(a=>a.errorCode!=='unusual_run'||a.acknowledged))))throw Error('Accepted run still alerts');
  // Changing dates: chosen on the screen, one run per day of a range, and what changed before a failure.
  const folder=fs.mkdtempSync(path.join(require('os').tmpdir(),'runner-dates-')),dailyProgram=path.join(folder,'DailyReport');
  try {
    fs.writeFileSync(dailyProgram,'#!/bin/sh\necho "day=$Report__Day"\n',{mode:0o755});fs.writeFileSync(path.join(folder,'appsettings.json'),'{"Report":{"Day":""}}');
    await call('put','/api/applications/daily-report',{revision:0,definition:{fileName:dailyProgram,allowedSettings:['Report:Day','Report:Branch']}});
    await page.evaluate(()=>document.dispatchEvent(new CustomEvent('runner:setup-changed')));await page.waitForFunction(()=>[...document.getElementById('process-application').options].some(x=>x.value==='daily-report'));
    await page.locator('#process-application').selectOption('daily-report');await page.locator('#process-parameters [data-date="Report:Day"]').selectOption('yesterday');await page.locator('#process-parameters [data-format="Report:Day"]').selectOption('dd.MM.yyyy');
    if(await page.locator('#process-parameters [data-setting="Report:Day"]').isVisible())throw Error('The stored text of a date is shown');
    const dayBefore=new Date(Date.now()-864e5),expected=new Intl.DateTimeFormat('de-DE',{day:'2-digit',month:'2-digit',year:'numeric',timeZone:await page.evaluate(()=>Intl.DateTimeFormat().resolvedOptions().timeZone)}).format(dayBefore);
    if(!(await page.locator('#process-parameters').textContent()).includes('receives '+expected))throw Error('Wrong example, expected '+expected);
    await page.locator('#process-operation').screenshot({path:path.join(output,'date-parameter.png')});
    const once=page.waitForResponse(r=>r.url().endsWith('/api/jobs')&&r.request().method()==='POST');await page.locator('#process-submit').click();
    if(JSON.parse((await (await once).json()).payload).settings['Report:Day']!==expected)throw Error('The job did not receive the date');
    await page.locator('#process-schedule-name').fill('Daily report');await page.locator('#process-repeat').selectOption('daily');await page.locator('#process-time').fill('03:00');
    const added=page.waitForResponse(r=>r.url().endsWith('/api/schedules')&&r.request().method()==='POST');await page.locator('#process-schedule').click();const daily=await (await added).json();
    if(JSON.parse(daily.payload).settings['Report:Day']!=='{date:yesterday|dd.MM.yyyy}')throw Error('Unexpected payload '+daily.payload);
    await until(async()=>{await refresh();return true;});await page.locator('.schedule-item',{hasText:'Daily report'}).getByRole('button',{name:'Open'}).click();await page.waitForSelector('#schedule-detail[open]');
    if(await page.locator('#edit-fields [data-date="Report:Day"]').inputValue()!=='yesterday'||await page.locator('#edit-fields [data-format="Report:Day"]').inputValue()!=='dd.MM.yyyy')throw Error('The chosen date is not shown again');
    await page.locator('#days summary').click();await page.locator('#days-from').fill('2025-12-01');await page.locator('#days-to').fill('2025-12-03');await page.locator('#days-show').click();
    await page.getByText('Start these 3 runs').waitFor();if(!(await page.locator('#days-list').textContent()).includes('Report:Day = 30.11.2025'))throw Error('Preview does not show the values');
    await page.locator('#days').scrollIntoViewIfNeeded();await page.locator('#schedule-detail').screenshot({path:path.join(output,'run-days.png')});await page.locator('#days-start').click();await page.getByText('3 runs were requested').waitFor();
    const finished=n=>until(async([id,n])=>(await (await fetch('/api/schedules/'+id)).json()).runs.filter(r=>r.finishedUtc).length===n,[daily.id,n]);await finished(3);
    const days=(await get('/api/schedules/'+daily.id)).runs;if(days.map(x=>x.day+x.outcome).join()!=='2025-12-03Succeeded,2025-12-02Succeeded,2025-12-01Succeeded')throw Error('Unexpected days '+JSON.stringify(days));
    if(JSON.parse((await get('/api/jobs/'+days[2].jobId)).payload).settings['Report:Day']!=='30.11.2025')throw Error('A day received another date');
    // A new version of the program and its settings file, then a failure.
    fs.writeFileSync(dailyProgram,'#!/bin/sh\necho "cannot read the input"\nexit 3\n',{mode:0o755});fs.writeFileSync(path.join(folder,'appsettings.json'),'{"Report":{"Day":"","Password":"never-shown"}}');
    await page.locator('#edit-fields [data-setting="Report:Branch"]').fill('34');await page.locator('#schedule-edit button').first().click();await page.waitForFunction(()=>document.getElementById('schedule-edit-status').textContent==='Saved.');
    const failed=await (await call('post',`/api/schedules/${daily.id}/run`)).json();await finished(4);await page.evaluate(id=>openSchedule(id),daily.id);
    await page.locator('#schedule-runs').getByText('DailyReport changed').waitFor();const why=await get(`/api/jobs/${failed.id}/why`);
    if(why.changes.items.join()!=='DailyReport changed,appsettings.json changed,Parameter Report:Branch changed')throw Error('Unexpected changes '+JSON.stringify(why));
    await page.locator('#close-schedule').click();await until(async()=>{await refresh();return true;});await page.locator(`[data-action="details"][data-id="${failed.id}"]`).click();
    await page.locator('#job-changes').getByText('Parameter Report:Branch changed').waitFor();await page.locator('#job-detail').screenshot({path:path.join(output,'what-changed.png')});await page.locator('#close-detail').click();
    const refused=await page.request.post(base+'/api/jobs',{headers:{'X-Runner-Request':'1'},data:{type:'runner.process',payload:{application:'daily-report',settings:{'Report:Day':'{date:someday}'}}}});if(refused.status()!==400||!(await refused.text()).includes('someday'))throw Error('An unknown date was accepted');
  } finally { fs.rmSync(folder,{recursive:true,force:true}); }
  // Schedule operations: run now, history, edit, pause and resume.
  const item=page.locator('.schedule-item',{hasText:'Morning report'});
  await item.getByRole('button',{name:'Run now'}).click();
  const schedule=(await (await page.request.get(base+'/api/schedules')).json()).find(s=>s.name==='Morning report');
  if(schedule.deadlineSeconds!==1800)throw Error('Deadline not saved');
  await until(async id=>(await (await fetch('/api/schedules/'+id)).json()).runs.some(r=>r.manual&&r.outcome==='Succeeded'),schedule.id);
  await item.getByRole('button',{name:'Open'}).click();await page.waitForSelector('#schedule-detail[open]');
  if(!(await page.locator('#schedule-runs').textContent()).includes('Run now'))throw Error('Manual run missing from history');
  await page.screenshot({path:path.join(output,'schedule-detail.png')});
  await page.locator('#edit-name').fill('Morning summary');await page.locator('#schedule-edit button').click();
  await page.waitForFunction(()=>document.getElementById('schedule-edit-status').textContent==='Saved.');await page.locator('#close-schedule').click();
  const renamed=page.locator('.schedule-item',{hasText:'Morning summary'});
  await renamed.getByRole('button',{name:'Pause'}).click();await renamed.getByText('paused').waitFor();
  await renamed.getByRole('button',{name:'Resume'}).click();await renamed.getByRole('button',{name:'Pause'}).waitFor();
  // Filtered bulk retry: only the job matching the filter runs again.
  const dead=await (await page.request.post(base+'/api/jobs',{headers:{'X-Runner-Request':'1'},data:{type:'runner.flow',payload:{flow:'x',version:1}}})).status();if(dead!==400)throw Error('Invalid flow accepted');
  const held=await (await page.request.post(base+'/api/jobs',{headers:{'X-Runner-Request':'1'},data:{type:'sample.echo',payload:{},queue:'bulk-check',delaySeconds:900}})).json();
  await page.request.post(base+`/api/jobs/${held.id}/cancel`,{headers:{'X-Runner-Request':'1'}});
  await until(async id=>(await (await fetch('/api/jobs/'+id)).json()).state==='Cancelled',held.id);
  await page.locator('#filter').selectOption('Cancelled');await page.locator('#filter-queue').fill('bulk-check');await page.locator('#filter-queue').press('Enter');await page.locator('#filter-queue').blur();
  await page.waitForFunction(()=>document.querySelectorAll('#rows [data-action=retry]').length===1&&!document.getElementById('jobs-retry').disabled);
  await page.locator('#jobs').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'job-filters.png')});
  page.once('dialog',d=>d.accept());await page.locator('#jobs-retry').click();
  await page.waitForFunction(()=>document.getElementById('status').textContent.startsWith('1 jobs queued again'));
  await page.locator('#filter-clear').click();
  await page.locator('#audit-refresh').click();await page.waitForFunction(()=>document.getElementById('audit-list').textContent.includes('/drain'));
  await page.locator('#audit').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'audit-trail.png')});
  await page.setViewportSize({width:390,height:844});await page.locator('#nodes').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'worker-servers-mobile.png')});
  const overflow=()=>page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+1);
  if(await overflow())throw Error('Mobile overflow');
  // Fonts differ per machine: the layout must also hold with wider text.
  await page.evaluate(()=>{for(const e of document.querySelectorAll('main *'))e.style.letterSpacing='.06em';});
  if(await overflow())throw Error('Mobile overflow with wide text');
  if(errors.length)throw Error(errors.join('\n'));
  console.log('PASS: browser server drain/resume, dependency workflow creation/results, job why banner (and its failure), cron/timezone submission, audit UI and mobile layout; screenshots captured.');
 }finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
