// Designer check: build one flow from the Delay, Variable, Switch, Parallel, Try/catch, Child flow, Wait and retry cards by
// drag and drop, register it through the UI and compare the stored definition; then run an approval flow and approve it from
// the job dialog. Started by scripts/flows_browser.py.
const {chromium}=require('playwright'),fs=require('fs'),path=require('path');
(async()=>{
 const base=process.env.RUNNER_SCREENSHOT_URL,key=fs.readFileSync(process.env.RUNNER_KEY_FILE,'utf8').trim();
 const browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/opt/pw-browsers/chromium',headless:true,args:['--no-sandbox']});
 try{
  const page=await (await browser.newContext({viewport:{width:1440,height:1080}})).newPage(),errors=[];page.on('pageerror',e=>errors.push(e.message));
  page.setDefaultTimeout(15000);
  await page.goto(base);await page.locator('input[name=key]').fill(key);await page.getByRole('button',{name:'Sign in'}).click();
  await page.waitForSelector('#fd-palette [data-type=delay]');await page.evaluate(()=>{document.documentElement.style.scrollBehavior='auto';});await page.locator('a[href="#flows"]').click();
  const post=(url,body)=>page.evaluate(async([u,b])=>{const r=await fetch('/api'+u,{method:'POST',headers:{'Content-Type':'application/json','X-Runner-Request':'1'},body:JSON.stringify(b)});const t=await r.text();return {status:r.status,body:t?JSON.parse(t):null};},[url,body]);
  if((await post('/flows',{name:'browser.child',version:1,definition:{actions:[{name:'a',type:'compose',value:1}]}})).status!==201)throw Error('child flow');
  const register=async(name)=>{
    await page.locator('#flow-name').fill(name);await page.locator('#flow-version').fill('1');
    await page.evaluate(()=>{document.getElementById('status').textContent='';});await page.locator('#flow-register').click();
    await page.waitForFunction(()=>document.getElementById('status').textContent!=='');
    const s=await page.locator('#status').textContent();if(!/registered/i.test(s))throw Error('Registration failed: '+s);
    return page.evaluate(async n=>(await (await fetch('/api/flows/'+n+'/1')).json()).definition.actions,name);};
  page.on('dialog',d=>d.accept());
  // The first change replaces the steps on the canvas; selecting the already selected template would not fire.
  const blank=async()=>{await page.locator('#flow-template').selectOption('check-and-alert');await page.locator('#flow-template').selectOption('blank');};
  const tile=t=>page.locator(`#fd-palette [data-type=${t}]`),card=n=>page.locator(`#fd-canvas [data-card][data-name="${n}"]`);
  const prop=p=>page.locator(`#fd-props [data-prop="${p}"]`);
  // Drop slots grow once a drag starts, so the target is located after the layout moved, as a person would aim.
  const drag=async(from,to)=>{const before=await page.locator('#fd-canvas [data-card]').count();
    await page.evaluate(()=>document.getElementById('flow-designer').scrollIntoView({block:'start',behavior:'instant'}));await from.hover();await page.mouse.down();await page.locator('#fd-canvas').hover();
    await page.waitForSelector('body.fd-dragging');await to.hover();await to.hover();await page.mouse.up();
    await page.waitForFunction(n=>document.querySelectorAll('#fd-canvas [data-card]').length===n+1,before);};
  const root=t=>drag(tile(t),page.locator('#fd-canvas > .fd-slot').last());
  const into=(t,parent,branch)=>drag(tile(t),card(parent).locator(`:scope > .fd-branches > [data-branch-key="${branch}"] > .fd-slot`).last());
  const pick=n=>card(n).locator('> .fd-card-head').click();
  await blank();
  await root('variable');await prop('op').selectOption('increment');
  if(await prop('value').inputValue()!=='1')throw Error('increase by must start with a number');
  await prop('op').selectOption('init');await prop('variable').fill('total');await prop('value').fill('0');
  await root('delay');await prop('seconds').fill('5');
  await root('delay');await page.locator('#fd-props [data-mode=delay]').selectOption('until');await prop('until').fill('{{input.at}}');
  await root('dbqueue');await prop('queue').fill('work');await prop('body').fill('hi');
  await page.locator('#fd-props [data-retry]').check();await prop('retry.count').fill('4');await prop('retry.interval').fill('60');await prop('retry.maxInterval').fill('600');
  await root('switch');await prop('on').fill('{{input.kind}}');await page.locator('#fd-props [data-branch-add]').click();
  await page.locator('#fd-props [data-branch-value="0"]').fill('a');await page.locator('#fd-props [data-branch-value="1"]').fill('2');
  await into('compose','switch1','0');await into('compose','switch1','1');await into('fail','switch1','default');
  await root('parallel');await page.locator('#fd-props [data-branch-value="0"]').fill('left');
  await into('compose','parallel1','0');await into('compose','parallel1','1');
  await root('scope');await into('flow','scope1','actions');
  await prop('flow').fill('browser.child');await prop('version').fill('1');
  await into('compose','scope1','catch');
  if(!await page.locator('#fd-props [data-ref="actions.scope1.error.code"]').count())throw Error('error reference not offered inside catch');
  if(!await page.locator('#fd-props [data-ref="variables.total"]').count())throw Error('variable reference not offered');
  await into('compose','scope1','finally');
  await root('wait');await prop('signal').fill('approve');await prop('timeoutSeconds').fill('600');await prop('onTimeout').selectOption('continue');
  // Renaming a container keeps its nested steps and rewrites references to it.
  await pick('parallel1');await prop('name').fill('both');
  await page.locator('#fd-canvas').scrollIntoViewIfNeeded();await pick('switch1');
  const output=path.resolve(__dirname,'../docs/images');fs.mkdirSync(output,{recursive:true});
  await page.locator('#fd-canvas').evaluate(e=>{e.style.maxHeight='none';});await page.locator('#flow-designer').screenshot({path:path.join(output,'flow-designer-steps.png')});
  const s=await register('browser.steps'),want=(ok,m)=>{if(!ok)throw Error(m+': '+JSON.stringify(s,null,1));};
  want(s.map(x=>x.type).join()==='variable,delay,delay,dbqueue,switch,parallel,scope,wait','step order');
  want(s[0].op==='init'&&s[0].variable==='total'&&s[0].value===0,'variable');
  want(s[1].seconds===5&&s[2].until==='{{input.at}}'&&!('seconds' in s[2]),'delays');
  want(JSON.stringify(s[3].retry)==='{"count":4,"interval":60,"type":"exponential","maxInterval":600}','retry');
  want(s[4].cases.length===2&&s[4].cases[0].value==='a'&&s[4].cases[1].value===2&&s[4].cases[1].actions[0].type==='compose'&&s[4].default[0].type==='fail','switch');
  want(s[5].name==='both'&&s[5].branches.map(b=>b.name).join()==='left,branch2'&&s[5].branches.every(b=>b.actions.length===1),'parallel');
  want(s[6].actions[0].flow==='browser.child'&&s[6].actions[0].version===1&&s[6].catch.length===1&&s[6].finally.length===1,'scope and child flow');
  want(s[7].signal==='approve'&&s[7].timeoutSeconds===600&&s[7].onTimeout==='continue','wait');
  // The stored version opens again with every nested step.
  await page.locator('[data-flow-action=view][data-name="browser.steps"]').click();
  await page.waitForFunction(()=>document.querySelectorAll('#fd-canvas [data-card]').length===16);
  // Approval from the job dialog: the wait names its step, Approve resumes the run.
  await blank();await tile('wait').click();await prop('signal').fill('go');await register('browser.approval');
  const run=async()=>{const r=await post('/flow-runs/browser.approval/1',{});if(r.status!==201)throw Error('run '+r.status);
    await page.waitForFunction(async id=>(await (await fetch('/api/flow-runs/'+id+'/waits')).json()).length===1,r.body.id);
    await page.evaluate(()=>refresh());await page.locator(`#rows [data-action=details][data-id="${r.body.id}"]`).click();await page.waitForSelector('#job-waits:not([hidden])');return r.body.id;};
  const decided=async id=>{await page.waitForSelector('#job-detail',{state:'hidden'});await page.waitForFunction(async i=>(await (await fetch('/api/jobs/'+i)).json()).state==='Succeeded',id);};
  const approved=await run();
  if(!/wait1/.test(await page.locator('#job-waits').textContent()))throw Error('wait step not named');
  await page.locator('#job-detail').screenshot({path:path.join(output,'flow-approval.png')});
  await page.locator('#job-waits button',{hasText:'Approve'}).click();await decided(approved);
  const rejected=await run();await page.locator('#job-waits button',{hasText:'Reject'}).click();await decided(rejected);
  if(errors.length)throw Error('Page errors: '+errors.join('; '));
  console.log('PASS: designer builds variable, delay, retry, switch, parallel, try/catch/finally, child flow and wait cards by drag and drop and stores them as expected; a waiting run is approved and rejected from the job dialog.');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exit(1);});
