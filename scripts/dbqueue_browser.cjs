// Designer check: drag a DbQueue card, switch it to receive, loop over its messages with a dead-letter step, register
// the version through the UI and assert the stored definition; then exercise the Queues screen (create, test send, subscription,
// settings edit, delete)
// and capture docs/images/queues.png. Started by scripts/dbqueue_browser.py.
const {chromium}=require('playwright'),fs=require('fs'),path=require('path');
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
  // Wait for the register request's own outcome in #status (the diagnostics panel can hold live validation text meanwhile).
  await page.waitForFunction(()=>/registered|failed|error|forbidden|conflict/i.test(document.getElementById('status').textContent),null,{timeout:30000})
    .catch(()=>{});
  const registered=await page.locator('#status').textContent();
  if(!/registered/i.test(registered))throw Error('Registration failed: '+registered+' | '+await page.locator('#flow-diagnostics').textContent());
  const raw=await page.evaluate(async()=>{const r=await fetch('/api/flows/queue.drain/1',{headers:{'X-Runner-Request':'1'}});return r.status+' '+await r.text();});if(!raw.startsWith('200 '))throw Error('Stored flow not readable: '+raw.slice(0,200));const stored=JSON.parse(raw.slice(4)).definition.actions;
  const [receive,loop]=stored,dl=loop.actions[0];
  const want=(ok,m)=>{if(!ok)throw Error(m+': '+JSON.stringify(stored));};
  want(receive.type==='dbqueue'&&receive.operation==='receive'&&receive.queue&&receive.maxMessages===25&&receive.body===undefined,'receive step');
  want(loop.type==='foreach'&&loop.items==='{{actions.dbqueue1.messages}}','foreach over messages');
  want(dl.type==='dbqueue'&&dl.operation==='deadletter'&&dl.lockToken==='{{item.lockToken}}'&&dl.reason==='rejected'&&dl.maxMessages===undefined,'dead-letter step');
  // Queues screen: create a queue and a topic, send, add a subscription, requeue a dead letter.
  await page.locator('a[href="#queues"]').click();
  const create=async(name,kind)=>{await page.locator('#queue-name').fill(name);await page.locator('#queue-kind').selectOption(kind);await page.locator('#queue-create').click();
    await page.waitForFunction(n=>document.getElementById('queue-rows').textContent.includes(n),name);};
  // TTL uses one rule in both forms: 0 means no default time to live.
  if(await page.locator('#queue-ttl').inputValue()!=='0')throw Error('Create form TTL should default to 0 (none)');
  await create('work','queue');await create('order-events','topic');
  if((await page.evaluate(async()=>(await (await fetch('/api/queues/work/stats')).json()).defaultTtlSeconds))!==null)throw Error('TTL 0 on create should store no TTL');
  await page.locator('[data-queue-action=select][data-name=work]').click();
  await page.locator('#queue-body').fill('{"order":42}');await page.locator('#queue-message-id').fill('order-42');await page.locator('#queue-send').click();
  await page.waitForFunction(()=>/Sent order-42/.test(document.getElementById('status').textContent));
  // A second message through the Operator API.
  const send=async(body,id)=>page.evaluate(async([b,i])=>(await fetch('/api/queue-ops/work/messages',{method:'POST',headers:{'Content-Type':'application/json','X-Runner-Request':'1'},body:JSON.stringify({body:b,messageId:i})})).status,[body,id]);
  if(await send('{"order":7,"note":"bad address"}','order-7')!==200)throw Error('send failed');
  await page.locator('[data-queue-action=select][data-name="order-events"]').click();
  await page.waitForSelector('#queue-subscription-editor:not([hidden])');
  await page.locator('#subscription-name').fill('audit');await page.locator('#subscription-job').selectOption({label:'sample.echo'});await page.locator('#subscription-add').click();
  await page.waitForFunction(()=>document.getElementById('subscription-rows').textContent.includes('audit'));
  await page.locator('[data-queue-action=select][data-name=work]').click();
  await page.waitForFunction(()=>document.getElementById('queue-rows').textContent.includes('work'));
  const counts=await page.evaluate(async()=>(await (await fetch('/api/queues/work/stats')).json()).counts);
  if(counts.ready!==2)throw Error('Expected two ready messages: '+JSON.stringify(counts));
  await page.locator('#queues').scrollIntoViewIfNeeded();
  const output=path.resolve(__dirname,'../docs/images');fs.mkdirSync(output,{recursive:true});
  await page.screenshot({path:path.join(output,'queues.png'),fullPage:false});
  // Bulk dead-letter actions report what they processed and what remains.
  await page.locator('#deadletters-requeue-all').click();
  await page.waitForFunction(()=>/Requeued 0 dead letters; 0 remaining/.test(document.getElementById('status').textContent));
  page.once('dialog',d=>d.accept());await page.locator('#deadletters-delete-all').click();
  await page.waitForFunction(()=>/Deleted 0 dead letters; 0 remaining/.test(document.getElementById('status').textContent));
  // Settings editor: only changed fields are sent, the rest keep their value; TTL 0 clears the default time to live.
  await page.waitForSelector('#queue-settings-editor:not([hidden])');
  if(await page.locator('#queue-edit-lock').inputValue()!=='60')throw Error('Editor not filled from the selected queue');
  await page.locator('#queue-edit-lock').fill('90');await page.locator('#queue-edit-ttl').fill('0');await page.locator('#queue-settings-save').click();
  await page.waitForFunction(()=>/Queue updated/.test(document.getElementById('status').textContent));
  const edited=await page.evaluate(async()=>(await (await fetch('/api/queues/work/stats')).json()));
  if(edited.lockSeconds!==90||edited.maxDeliveryCount!==10||edited.defaultTtlSeconds!==null||edited.duplicateWindowSeconds!==600)throw Error('Settings update: '+JSON.stringify(edited));
  // Delete a queue (Admin, with confirmation): it leaves the list.
  await page.locator('[data-queue-action=select][data-name="order-events"]').click();
  await page.waitForFunction(()=>document.getElementById('queue-selected').value.startsWith('order-events'));
  page.once('dialog',d=>d.accept());await page.locator('#queue-delete').click();
  await page.waitForFunction(()=>/Queue deleted/.test(document.getElementById('status').textContent));
  if(await page.locator('[data-queue-action=select][data-name="order-events"]').count())throw Error('Deleted queue still listed');
  if(await page.evaluate(async()=>(await fetch('/api/queues/order-events/stats')).status)!==404)throw Error('Deleted queue still readable');
  if(errors.length)throw Error('Page errors: '+errors.join('; '));
  console.log('PASS: designer DbQueue card (drag, receive, foreach over messages, dead-letter with item.lockToken) registered and stored as expected; Queues screen create, test send, duplicate-free counts, subscription editor, partial settings update, bulk dead-letter actions and queue deletion work.');
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exit(1);});
