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
  await $('[data-route-new=Mail]').click();await $('#route-name').fill('Operations team');await $('#route-recipients').fill('ops@example.com\nnight@example.com');await $('#route-dialog').screenshot({path:path.join(output,'setup-alerts.png')});await save('route-dialog','route-form');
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

  // Operators plan with calendars but never see the set-up of connections and recipients.
  const other=await open(read('RUNNER_OPERATOR_KEY_FILE'));await other.waitForFunction(()=>document.getElementById('calendar-list').textContent.includes('Office'));
  check(!await other.locator('#setup-admin').isVisible(),'Operator sees the administrator set-up');
  for(const x of ['/connections','/alert-routes'])check((await other.request.get(base+'/api'+x)).status()===403,x+' was readable for an operator');
  check(!JSON.stringify(await get('/audit')).includes(secret),'The audit trail holds a secret');

  await page.setViewportSize({width:390,height:844});check(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+1),'Mobile overflow');
  if(errors.length)throw Error(errors.join('\n'));
  console.log('PASS: connections, tests, recipients, monitor, calendars, stored application values, calendar rules, overlap choice, alert mail, roles and mobile layout; screenshots captured.');
 }catch(error){try{const p=browser.contexts()[0].pages()[0];console.error('Status: '+await p.locator('#status').textContent());await p.screenshot({path:process.env.FAILURE_SCREENSHOT||path.join(require('os').tmpdir(),'setup-failure.png')});}catch{}throw error;}finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
