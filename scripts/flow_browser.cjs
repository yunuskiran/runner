// Playwright validation and documentation screenshots for the flow designer's durable steps.
const {chromium}=require('playwright');
const fs=require('node:fs');const path=require('node:path');
(async()=>{
 const root=path.resolve(__dirname,'..'),output=path.join(root,'docs/images'),base=process.env.RUNNER_SCREENSHOT_URL;
 const key=fs.readFileSync(process.env.RUNNER_KEY_FILE,'utf8').trim();
 const browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/usr/bin/chromium',headless:true,args:['--no-sandbox']});
 try {
  const page=await browser.newPage({viewport:{width:1440,height:1080}});const errors=[];page.on('pageerror',e=>errors.push(e.message));
  const until=async(check,arg)=>{for(const end=Date.now()+30000;Date.now()<end;await page.waitForTimeout(150))if(await page.evaluate(check,arg))return;throw Error('Timed out: '+check);};
  const assert=(ok,message)=>{if(!ok)throw Error(message);};
  await page.goto(base);await page.locator('input[name=key]').fill(key);await page.getByRole('button',{name:'Sign in'}).click();
  await page.waitForSelector('#fd-palette [data-type=delay]');await page.waitForFunction(()=>!document.getElementById('flow-register').disabled);
  page.setDefaultTimeout(8000);page.on('dialog',d=>d.accept());
  const definition=async()=>{await page.locator('#flow-mode-json').click();const d=JSON.parse(await page.locator('#flow-definition').inputValue());await page.locator('#flow-mode-designer').click();return d;};
  const tile=type=>page.locator(`#fd-palette [data-type=${type}]`).click();
  const prop=name=>page.locator(`#fd-props [data-prop="${name}"]`);
  const pick=name=>page.locator('.fd-card-head',{has:page.locator('strong',{hasText:new RegExp('^'+name+'$')})}).click();
  // Slots grow when a drag starts, so aim after the start, as a person does, and check that the step landed.
  const cards=()=>page.locator('#fd-canvas [data-card]').count();
  const drag=async(type,target)=>{const before=await cards();await page.locator(`#fd-palette [data-type=${type}]`).hover();await page.mouse.down();
    await target.hover({force:true});await page.waitForTimeout(200);await target.hover({force:true});await page.mouse.up();
    assert(await cards()===before+1,`Dragging ${type} did not add a step`);};
  const drop=async(type,title)=>drag(type,page.locator('.fd-branch',{has:page.locator('.fd-branch-title',{hasText:title})}).last().locator('.fd-empty').first());
  const register=async(name)=>{await page.locator('#flow-name').fill(name);await page.locator('#flow-version').fill('1');await page.locator('#flow-register').click();
    await page.waitForFunction(n=>document.getElementById('flow-diagnostics').textContent.startsWith('Registered '+n),name);};

  // Child flow with a result.
  await page.locator('#flow-template').selectOption('blank');
  await tile('compose');await prop('value').fill('done');
  await page.locator('#flow-mode-json').click();await page.locator('#flow-mode-designer').click(); // reload clears the selection
  await prop('output').fill('{{actions.compose1}}');
  assert((await definition()).output==='{{actions.compose1}}','Flow result not stored');await register('ui.child');

  // One flow with every durable card.
  await page.locator('#flow-template').selectOption('blank');
  await tile('variable');await prop('variable').fill('count');await prop('value').fill('1');
  await tile('delay');await prop('seconds').fill('1');
  await tile('scope');await drop('fail','Try');await prop('code').fill('demo');
  await drop('compose','Catch');await prop('name').fill('caught');
  await prop('value').fill('');await page.locator('#fd-props [data-ref="error.code"]').click();
  await drop('variable','Finally');await prop('op').selectOption('increment');await prop('variable').fill('count');await prop('value').fill('');
  // Added after the scope: select the last top-level slot by dragging onto it.
  const last=()=>page.locator('#fd-canvas > .fd-slot').last();
  await drag('parallel',last());
  await drop('compose','Branch 1');await drop('compose','Branch 2');
  await drag('flow',last());await prop('flow').fill('ui.child');
  await drag('wait',last());await prop('name').fill('approval');
  await drag('switch',last());await prop('on').fill('{{actions.approval.signal}}');await page.locator('#fd-props [data-kind=case]').fill('approve');
  await page.locator('#fd-props [data-part-add]').click();await page.locator('#fd-props [data-part-remove="1"]').click();
  await drop('compose','approve');await prop('value').fill('ok by {{actions.approval.by}}');await prop('name').fill('answer');
  await drop('fail','Default');await prop('code').fill('refused');
  // Renaming rewrites references inside a switch and keeps nested steps.
  await pick('approval');await prop('name').fill('review');
  let d=await definition();
  assert(d.actions.map(a=>a.type).join()==='variable,delay,scope,parallel,flow,wait,switch','Unexpected steps: '+JSON.stringify(d.actions));
  assert(d.actions[2].actions[0].code==='demo'&&d.actions[2].catch[0].value.includes('{{error.code}}')&&d.actions[2].finally[0].op==='increment'&&!('value' in d.actions[2].finally[0]),'Scope lists wrong: '+JSON.stringify(d.actions[2]));
  assert(d.actions[6].on==='{{actions.review.signal}}'&&d.actions[6].cases.length===1&&d.actions[6].cases[0].actions[0].value==='ok by {{actions.review.by}}'&&d.actions[6].default[0].code==='refused','Switch wrong: '+JSON.stringify(d.actions[6]));
  // Retry panel appears on steps that support it.
  await tile('http');
  await page.locator('#fd-props [data-prop=retry]').check();await prop('retry.count').fill('5');await prop('retry.type').selectOption('exponential');await prop('retry.maxInterval').fill('600');
  d=await definition();assert(JSON.stringify([...JSON.stringify(d).matchAll(/"retry":(\{.*?\})/g)].map(m=>JSON.parse(m[1])))==='[{"count":5,"interval":10,"type":"exponential","maxInterval":600}]','Retry wrong');
  await page.locator('.fd-card',{hasText:'http1'}).last().locator('[data-fd=remove]').first().click();
  await page.locator('#flow-validate').click();await page.waitForFunction(()=>document.getElementById('flow-diagnostics').textContent==='Valid.');
  await register('ui.durable');
  await page.locator('#flow-designer').scrollIntoViewIfNeeded();await page.screenshot({path:path.join(output,'flow-durable-steps.png')});

  // Run it, wait for the approval step, approve from the job dialog.
  await page.locator('#flow-run').click();
  await until(async()=>{const j=(await (await fetch('/api/jobs?page=0')).json()).filter(x=>x.type==='runner.flow').at(-1);if(!j)return false;window.runId=j.id;return (await (await fetch(`/api/flow-runs/${j.id}/waits`)).json()).length===1;});
  const id=await page.evaluate(()=>window.runId);await page.evaluate(()=>refresh());
  await page.locator(`#rows [data-action=details][data-id="${id}"]`).click();
  await page.waitForSelector('#job-extra [data-signal=approve]');await page.locator('[data-signal-note]').fill('looks good');
  await page.screenshot({path:path.join(output,'flow-approval.png')});
  await page.locator('#job-extra [data-signal=approve]').click();await page.waitForFunction(()=>!document.getElementById('job-detail').open);
  assert(await page.locator('#job-extra').isHidden(),'Approval box stayed after closing');
  await until(async id=>(await (await fetch('/api/jobs/'+id)).json()).state==='Succeeded',id);
  const job=await page.evaluate(async id=>(await fetch('/api/jobs/'+id)).json(),id);assert(job.attempts===1,'Suspends must not use attempts: '+job.attempts);
  await page.locator('#flow-template').selectOption('approval');assert((await definition()).actions[1].default[0].code==='not_approved','Approval template wrong');
  await page.setViewportSize({width:390,height:844});
  assert(!await page.evaluate(()=>document.documentElement.scrollWidth>innerWidth+1),'Mobile overflow');
  if(errors.length)throw Error(errors.join('\n'));
  console.log('PASS: flow designer durable cards, retry panel, rename, child flow, approval from the job dialog and mobile layout; screenshots captured.');
 }finally{await browser.close();}
})().catch(error=>{console.error(error);process.exitCode=1;});
