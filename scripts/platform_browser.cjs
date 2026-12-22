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
  await page.locator('#process-application').selectOption('report');
  if(await page.locator('#process-arguments').isVisible())throw Error('Arguments offered although the application does not allow them');
  await page.locator('[data-setting="Report:Day"]').fill('2026-12-22');await page.locator('[data-section="Mail:"]').fill('To=team=a\n\nCopy = yes');
  await page.locator('#process-operation').screenshot({path:path.join(output,'application-parameters.png')});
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
  await page.locator('#process-timetable summary').click();await page.locator('#process-schedule-name').fill('Daily application');
  const timetable=page.waitForResponse(r=>r.url().endsWith('/api/schedules')&&r.request().method()==='POST');await page.locator('#process-schedule').click();
  if((await timetable).status()!==201)throw Error('Application schedule refused');
  await page.waitForFunction(()=>document.getElementById('schedule-list').textContent.includes('Daily application'));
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
