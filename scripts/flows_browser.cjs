// Designer check: drag a DbQueue card, switch it to receive, loop over its messages with a dead-letter step, register
// the version through the UI and assert the stored definition. Started by scripts/flows_browser.py.
const {chromium}=require('playwright'),fs=require('fs');
(async()=>{
 const base=process.env.RUNNER_SCREENSHOT_URL,key=fs.readFileSync(process.env.RUNNER_KEY_FILE,'utf8').trim();
 const browser=await chromium.launch({executablePath:process.env.CHROMIUM_PATH||'/opt/pw-browsers/chromium',headless:true,args:['--no-sandbox']});
 try{
  const page=await (await browser.newContext({viewport:{width:1440,height:1080}})).newPage(),errors=[];page.on('pageerror',e=>errors.push(e.message));
  await page.goto(base);await page.locator('input[name=key]').fill(key);await page.getByRole('button',{name:'Sign in'}).click();
  await page.waitForSelector('#fd-palette [data-type=dbqueue]');await page.locator('a[href="#flows"]').click();
  page.once('dialog',d=>d.accept());await page.locator('#flow-template').selectOption('blank');
  await page.locator('#fd-palette [data-type=dbqueue]').dragTo(page.locator('#fd-canvas .fd-slot').first());
  await page.locator('#fd-canvas [data-card]').first().click();
  await page.locator('#fd-props [data-prop=operation]').selectOption('receive');
  const queue=page.locator('#fd-props [data-prop=queue]');
  if(await queue.evaluate(e=>e.tagName==='SELECT'))await queue.selectOption({index:0});else await queue.fill('work');
  await page.locator('#fd-props [data-prop=maxMessages]').fill('25');
  // A loop over the received messages, then a dead-letter step inside it.
  await page.locator('#fd-palette [data-type=foreach]').click();
  await page.locator('#fd-canvas [data-card]').nth(1).click();
  await page.locator('#fd-props [data-prop=items]').fill('{{actions.dbqueue1.messages}}');
  await page.locator('#fd-palette [data-type=dbqueue]').click();
  await page.locator('#fd-canvas [data-card]').nth(2).click();
  await page.locator('#fd-props [data-prop=operation]').selectOption('deadletter');
  if(!await page.locator('#fd-props [data-ref="item.lockToken"]').count())throw Error('item.lockToken reference not offered inside the loop');
  const dlQueue=page.locator('#fd-props [data-prop=queue]');
  if(await dlQueue.evaluate(e=>e.tagName==='SELECT'))await dlQueue.selectOption({index:0});else await dlQueue.fill('work');
  await page.locator('#fd-props [data-prop=reason]').fill('rejected');
  await page.locator('#flow-name').fill('queue.drain');await page.locator('#flow-version').fill('1');
  await page.locator('#flow-register').click();
  await page.waitForFunction(()=>/registered|failed|error|must|unknown|not enabled/i.test(document.getElementById('status').textContent+document.getElementById('flow-diagnostics').textContent));
  const registered=await page.locator('#status').textContent();if(!/registered/i.test(registered))throw Error('Registration failed: '+registered);
  const raw=await page.evaluate(async()=>{const r=await fetch('/api/flows/queue.drain/1',{headers:{'X-Runner-Request':'1'}});return r.status+' '+await r.text();});if(!raw.startsWith('200 '))throw Error('Stored flow not readable: '+raw.slice(0,200));const stored=JSON.parse(raw.slice(4)).definition.actions;
  const [receive,loop]=stored,dl=loop.actions[0];
  const want=(ok,m)=>{if(!ok)throw Error(m+': '+JSON.stringify(stored));};
  want(receive.type==='dbqueue'&&receive.operation==='receive'&&receive.queue&&receive.maxMessages===25&&receive.body===undefined,'receive step');
  want(loop.type==='foreach'&&loop.items==='{{actions.dbqueue1.messages}}','foreach over messages');
  want(dl.type==='dbqueue'&&dl.operation==='deadletter'&&dl.lockToken==='{{item.lockToken}}'&&dl.reason==='rejected'&&dl.maxMessages===undefined,'dead-letter step');
  if(errors.length)throw Error('Page errors: '+errors.join('; '));
  console.log('PASS: designer DbQueue card (drag, receive, foreach over messages, dead-letter with item.lockToken) registered and stored as expected.');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exit(1);});
