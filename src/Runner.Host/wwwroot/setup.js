// Set up without configuration files: connections and secret values, alert recipients, an outside monitor and holiday calendars. Uses app.js helpers.
(() => {
mountModule('setup','⚙ Set up',`<section id="setup" class="panel"><div class="section-title"><div><h2>Set up</h2><p>Connections · alert recipients · arriving files · outside monitor · holidays</p></div><span class="tag">NO FILES NEEDED</span></div>
<div id="setup-admin" hidden>
<p id="setup-keys" class="missed" hidden>Passwords can only be read on this server and with this user account. For several servers, or before moving Runner, set Security:KeyDirectory to a shared folder first.</p>
<h3>Connections and secret values</h3><p>Passwords are stored encrypted and never shown again.</p><div id="connection-list"></div>
<div class="form-row"><button type="button" data-new="database">Add a database</button><button type="button" class="secondary" data-new="mail">Add a mail server</button><button type="button" class="secondary" data-new="http">Add a web address</button><button type="button" class="secondary" data-new="secret">Add a secret value</button></div>
<h3>Who is told when something goes wrong</h3><p id="route-note" class="missed" hidden>Alert delivery is switched off in Runner's configuration (Alerts:DeliveryEnabled).</p><div id="route-list"></div>
<div class="form-row"><button type="button" data-route-new="Mail">Send alerts by e-mail</button><button type="button" class="secondary" data-route-new="Teams">Send alerts to Teams</button></div>
<h3>Start when a file arrives</h3><p>Runner watches a folder and starts a schedule when a new file is complete: once for every file, once for all of them, or when every expected file is there. To give the file to the application, choose "Arrived file" for one of its parameters in the schedule.</p><div id="file-list"></div><button id="file-new" type="button">Watch a folder</button>
<h3>Notice when Runner itself stops</h3><p>Runner cannot report its own failure. A monitoring service outside does: it gives you an address, Runner calls it regularly, and the service tells you when the calls stop.</p>
<form id="monitor-form"><div class="form-row"><label>Address from the monitoring service<input id="monitor-url" type="password" autocomplete="off" maxlength="2000" placeholder="https://…"></label><label>Call it every · minutes<input id="monitor-minutes" type="number" min="1" max="1440" value="5" required></label></div>
<div class="form-row"><button>Save</button><button id="monitor-test" type="button" class="secondary">Test</button><button id="monitor-remove" type="button" class="secondary">Switch off</button></div><p id="monitor-status" role="status"></p></form>
</div>
<h3>Holidays and days off</h3><p>A schedule with a calendar does not run on these days. "Last working day" counts with it too.</p><div id="calendar-list"></div><button id="calendar-new" type="button" class="secondary">Add a calendar</button>

<dialog id="connection-dialog"><div class="section-title"><h2 id="connection-title"></h2><button class="secondary" type="button" data-close>Close</button></div><form id="connection-form">
<label>Name<input id="connection-name" maxlength="64" pattern="[A-Za-z0-9][A-Za-z0-9._\\-]*" title="Letters, digits, dot, minus and underscore" required></label>
<div data-kind="database"><div class="form-row"><label>Database system<select id="connection-provider"><option value="Mssql">SQL Server</option><option value="Postgres">PostgreSQL</option></select></label><label>Database<input id="connection-database" maxlength="200"></label></div></div>
<div data-kind="database mail" class="form-row"><label>Server<input id="connection-server" maxlength="300"></label><label>Port · empty uses the usual one<input id="connection-port" type="number" min="1" max="65535"></label></div>
<div data-kind="mail"><label>Sender address<input id="connection-from" type="email" maxlength="300" placeholder="runner@example.com"></label><label class="check"><input id="connection-encrypted" type="checkbox" checked> Encrypted connection (STARTTLS, usually port 587)</label></div>
<div data-kind="database mail" class="form-row"><label>User name · empty for none<input id="connection-user" maxlength="200" autocomplete="off"></label><label>Password<input id="connection-password" type="password" autocomplete="new-password" maxlength="4000"></label></div>
<div data-kind="database"><label class="check"><input id="connection-trust" type="checkbox"> Accept the server's own certificate, for example inside the company network</label><label>Further settings · optional<input id="connection-options" maxlength="1000" placeholder="Command Timeout=60"></label></div>
<div data-kind="http"><div class="form-row"><label>Address<input id="connection-url" maxlength="1000" placeholder="https://api.example.com/v1"></label><label>Time limit · seconds<input id="connection-timeout" type="number" min="1" max="300" value="30"></label></div><fieldset><legend>Secret headers, for example an API key</legend><div id="connection-headers"></div><button id="connection-header-add" type="button" class="secondary">Add a header</button></fieldset></div>
<div data-kind="secret"><label>Value<input id="connection-value" type="password" autocomplete="new-password" maxlength="4000"></label></div>
<button>Save</button><p id="connection-status" role="status"></p></form></dialog>

<dialog id="route-dialog"><div class="section-title"><h2 id="route-title"></h2><button class="secondary" type="button" data-close>Close</button></div><form id="route-form">
<label>Name<input id="route-name" maxlength="120" required placeholder="Operations team"></label>
<div data-kind="Mail"><label>Mail server<select id="route-connection"></select></label><label>Send to · one address per line<textarea id="route-recipients" rows="3" spellcheck="false"></textarea></label></div>
<div data-kind="Teams"><label>Webhook address of the channel<input id="route-address" type="password" autocomplete="off" maxlength="2000"></label><p>In Teams, open the channel's menu, choose <strong>Workflows</strong>, then the template that posts to a channel when a webhook request is received. Copy the address it shows.</p></div>
<fieldset><legend>Tell about</legend><label class="check"><input id="route-failed" type="checkbox"> Jobs that failed for good</label><label class="check"><input id="route-missed" type="checkbox"> Schedules that missed their deadline</label><label class="check"><input id="route-unusual" type="checkbox"> Unusual runs</label></fieldset>
<fieldset><legend>Daily summary</legend><label class="check"><input id="route-summary" type="checkbox"> Send one message a day: what ran yesterday, what failed, what runs today</label><div class="form-row" id="route-summary-time"><label>Time<input id="route-time" type="time" value="07:00"></label><label>Time zone<input id="route-zone" maxlength="120"></label></div></fieldset>
<label>For<select id="route-scope"><option value="all">Every job and schedule</option><option value="some">Only these schedules</option></select></label><div id="route-schedules"></div>
<label>After a message, only count repeats for · minutes<input id="route-quiet" type="number" min="0" max="1440" required></label>
<label class="check"><input id="route-enabled" type="checkbox"> Switched on</label><button>Save</button><p id="route-status" role="status"></p></form></dialog>

<dialog id="file-dialog"><div class="section-title"><h2>Start when a file arrives</h2><button class="secondary" type="button" data-close>Close</button></div><form id="file-form">
<label>Schedule to start<select id="file-schedule" required></select></label><p id="file-hint" hidden>This schedule does not use the file yet. Open it under Schedules and choose "Arrived file" for a parameter, if the application needs it.</p>
<label>Folder<span class="picker-path"><input id="file-folder" maxlength="1000" spellcheck="false" required><button id="file-browse" class="secondary" type="button">Choose</button></span></label><div id="file-picker" hidden></div>
<label>Start<select id="file-mode"><option value="Each">Once for every file</option><option value="Together">Once for all files, when no more arrive</option><option value="Complete">When all of these files are there</option></select></label><p id="file-mode-hint"></p>
<div class="form-row"><label>File names · several with ;<input id="file-pattern" maxlength="1000" required placeholder="*.csv;*.txt"></label><label>Complete when unchanged for · seconds<input id="file-settle" type="number" min="1" max="3600" required></label></div>
<label class="check"><input id="file-existing" type="checkbox"> Also start for files that are already there</label><label class="check"><input id="file-enabled" type="checkbox"> Switched on</label><button>Save</button><p id="file-status" role="status"></p></form></dialog>

<dialog id="calendar-dialog"><div class="section-title"><h2>Holidays and days off</h2><button class="secondary" type="button" data-close>Close</button></div><form id="calendar-form">
<label>Name<input id="calendar-name" maxlength="64" required placeholder="Office"></label><fieldset><legend>Never work on</legend><div id="calendar-days" class="rule-days"></div></fieldset>
<label>Days off · one per line, the name is optional<textarea id="calendar-dates" rows="10" spellcheck="false" placeholder="2027-01-01 New Year"></textarea></label>
<label>Or read a calendar file (.ics) from your computer<input id="calendar-file" type="file" accept=".ics,text/calendar"></label><button>Save</button><p id="calendar-status" role="status"></p></form></dialog></section>`);

const say=(id,text,error=false)=>{$(id).textContent=text;$(id).className=error?'missed':'';};
const attempt=(id,fn)=>async e=>{e?.preventDefault?.();try{say(id,'');await fn(e);}catch(error){say(id,error.message,true);}};
const show=(dialog,kind)=>{for(const x of $(dialog).querySelectorAll('[data-kind]'))x.hidden=!x.dataset.kind.split(' ').includes(kind);};
const row=(title,details,buttons,warning='')=>`<div class="package-item"><div><strong>${esc(title)}</strong><small>${esc(details)}</small>${warning?`<small class="missed">${esc(warning)}</small>`:''}</div><div>${buttons}</div></div>`;
const button=(text,action,key)=>`<button class="text" type="button" data-do="${action}" data-key="${esc(key)}">${text}</button>`;
for(const dialog of $('setup').querySelectorAll('dialog'))dialog.querySelector('[data-close]').onclick=()=>dialog.close();

// ---- Connections and secret values ----
const kinds={database:'Database',mail:'Mail server',http:'Web address',secret:'Secret value'};
let connections=[],routes=[],mailServers=[],schedules=[],monitor=null,editing=null;
const summary=x=>({database:()=>`${x.definition.provider==='Mssql'?'SQL Server':'PostgreSQL'} · ${x.definition.server} · ${x.definition.database}`,mail:()=>`${x.definition.server} · from ${x.definition.from}`,http:()=>x.definition.baseUrl,secret:()=>'Value is stored'}[x.kind]());
const path=x=>`/connections/${x.kind}/${encodeURIComponent(x.name)}`;
async function loadConnections() {
  const all=await api('/connections');$('setup-keys').hidden=all.keysKept;monitor=all.connections.find(x=>x.kind==='heartbeat')||null;connections=all.connections.filter(x=>x.kind!=='heartbeat');
  $('connection-list').innerHTML=connections.map((x,i)=>row(`${x.name}`,`${kinds[x.kind]} · ${summary(x)}`,(x.kind==='secret'?'':button('Test','test',i))+button('Edit','edit',i)+button('Delete','delete',i),x.readable?'':'The password cannot be read on this server. Enter it again')).join('')
    +all.configured.map(x=>row(x.name,`${kinds[x.kind]} · defined in Runner's configuration`,'')).join('')||'<p>Nothing is stored yet.</p>';
  if(monitor)$('monitor-minutes').value=monitor.definition.minutes;$('monitor-url').placeholder=monitor?'Stored · leave empty to keep it':'https://…';$('monitor-test').hidden=$('monitor-remove').hidden=!monitor;
  if(!$('monitor-status').textContent)say('monitor-status',monitor?`On: called every ${monitor.definition.minutes} minutes.`:'Off.');
}
function header(name='',stored=false) {
  const box=document.createElement('div');box.className='secret-row';box.innerHTML='<input data-header maxlength="100" placeholder="X-Api-Key" aria-label="Header"><input data-value type="password" autocomplete="new-password" maxlength="4000" aria-label="Value"><button class="text" type="button">Remove</button>';
  box.querySelector('[data-header]').value=name;box.querySelector('[data-header]').readOnly=stored;box.querySelector('[data-value]').placeholder=stored?'Stored · leave empty to keep it':'Value';box.querySelector('button').onclick=()=>box.remove();$('connection-headers').append(box);
}
function editConnection(kind,x=null) {
  editing={kind,revision:x?.revision??0,secrets:x?.secrets??[]};const d=x?.definition||{encrypted:true},keep=x?.secrets.length?'Stored · leave empty to keep it':'';
  $('connection-title').textContent=(x?'Edit: ':'Add: ')+kinds[kind].toLowerCase();$('connection-name').value=x?.name||'';$('connection-name').readOnly=!!x;show('connection-dialog',kind);
  for(const [id,value] of Object.entries({provider:d.provider||'Mssql',database:d.database,server:d.server,port:d.port,from:d.from,user:d.userName,options:d.options,url:d.baseUrl,timeout:d.timeoutSeconds??30,password:'',value:''}))$('connection-'+id).value=value??'';
  $('connection-encrypted').checked=!!d.encrypted;$('connection-trust').checked=!!d.trustCertificate;$('connection-password').placeholder=$('connection-value').placeholder=keep;
  $('connection-headers').replaceChildren();if(kind==='http')for(const name of editing.secrets)header(name,true);
  say('connection-status','');if(!$('connection-dialog').open)$('connection-dialog').showModal();
}
const text=id=>$(id).value.trim()||null,number=id=>$(id).value===''?null:Number($(id).value);
$('connection-header-add').onclick=()=>header();
$('connection-form').onsubmit=attempt('connection-status',async()=>{
  const {kind,revision,secrets:stored}=editing,secrets={};let definition={};
  // An empty box keeps the stored value: null asks for that.
  const secret=(key,id)=>{const value=$(id).value;if(value!==''||stored.includes(key))secrets[key]=value===''?null:value;};
  if(kind==='database'){definition={provider:$('connection-provider').value,server:text('connection-server'),port:number('connection-port'),database:text('connection-database'),userName:text('connection-user'),options:text('connection-options'),trustCertificate:$('connection-trust').checked};}
  if(kind==='mail'){definition={server:text('connection-server'),port:number('connection-port'),userName:text('connection-user'),from:text('connection-from'),encrypted:$('connection-encrypted').checked};}
  if(kind==='database'||kind==='mail'){if(definition.userName||$('connection-password').value)secret('password','connection-password');}
  if(kind==='secret')secret('value','connection-value');
  if(kind==='http'){definition={baseUrl:text('connection-url'),timeoutSeconds:number('connection-timeout')};
    for(const box of $('connection-headers').children){const name=box.querySelector('[data-header]').value.trim(),value=box.querySelector('[data-value]').value;if(name)secrets[name]=value===''&&stored.includes(name)?null:value;}}
  const name=$('connection-name').value;await api(path({kind,name}),'PUT',{definition,secrets,revision});
  $('connection-dialog').close();await reload();status(`${name} was saved.${kind==='secret'?'':' Press Test to try it.'}`);
});
$('setup-admin').onclick=e=>{
  const b=e.target.closest('button');if(!b||b.closest('#file-list'))return;
  if(b.dataset.new)return editConnection(b.dataset.new);
  if(b.dataset.routeNew)return editRoute(b.dataset.routeNew);
  if(!b.dataset.do)return;
  if(b.closest('#connection-list')){
    const x=connections[b.dataset.key];
    if(b.dataset.do==='edit')return editConnection(x.kind,x);
    if(b.dataset.do==='delete'){if(confirm(`Delete ${x.name}? Its password is removed too.`))act(async()=>{await api(path(x),'DELETE');await reload();},`${x.name} was deleted.`);return;}
    let to;if(x.kind==='mail'&&!(to=prompt('Send the test message to:','')))return;
    return test(path(x)+'/test',{to});
  }
  const x=routes[b.dataset.key];
  if(b.dataset.do==='edit')return editRoute(x.definition.kind,x);
  if(b.dataset.do==='delete'){if(confirm(`Stop sending alerts to ${x.name}?`))act(async()=>{await api('/alert-routes/'+x.id,'DELETE');await reload();},`${x.name} was deleted.`);return;}
  test(`/alert-routes/${x.id}/${b.dataset.do==='summary'?'summary':'test'}`,{});
};
async function test(target,body) {status('Testing…');try{const r=await api(target,'POST',body);status((r.ok?'✓ ':'')+r.message+'.',!r.ok);}catch(e){status(e.message,true);}}

// ---- Alert recipients ----
async function loadRoutes() {
  const all=await api('/alert-routes');({routes,schedules}=all);mailServers=all.mailConnections;$('route-note').hidden=all.deliveryEnabled;
  const what=d=>[d.failed&&'failures',d.missed&&'missed deadlines',d.unusual&&'unusual runs',d.summary&&`daily summary at ${d.summary}`].filter(Boolean).join(', ');
  $('route-list').innerHTML=routes.map((x,i)=>{const d=x.definition,last=x.lastState==='Delivered'?` · last sent ${new Date(x.lastUtc).toLocaleString()}`:'';
    return row(x.name,`${d.kind==='Mail'?'E-mail to '+d.recipients.join(', '):'Teams'} · ${what(d)} · ${d.schedules?.length?d.schedules.length+' schedules':'everything'}${x.enabled?'':' · switched off'}${last}`,button('Send a test','test',i)+(d.summary?button('Send the summary now','summary',i):'')+button('Edit','edit',i)+button('Delete','delete',i),
      !x.readable?'The address cannot be read on this server. Enter it again':x.lastError?'The last message was not sent: '+x.lastError:'');}).join('')||'<p>Nobody is told yet. Alerts are only listed under Reports &amp; alerts.</p>';
}
const scope=()=>{$('route-schedules').hidden=$('route-scope').value==='all';};$('route-scope').onchange=scope;
const daily=()=>{$('route-summary-time').hidden=!$('route-summary').checked;};$('route-summary').onchange=daily;
function editRoute(kind,x=null) {
  if(kind==='Mail'&&!mailServers.length)return status('Add a mail server first, then choose it here.',true);
  const d=x?.definition||{failed:true,missed:true,unusual:true,quietMinutes:15};editing={kind,id:x?.id??crypto.randomUUID(),revision:x?.revision??0};
  $('route-title').textContent=kind==='Mail'?'Alerts by e-mail':'Alerts to Teams';show('route-dialog',kind);$('route-name').value=x?.name||'';
  $('route-connection').replaceChildren(...mailServers.map(n=>new Option(n,n)));if(d.connection)$('route-connection').value=d.connection;$('route-recipients').value=(d.recipients||[]).join('\n');
  $('route-address').value='';$('route-address').placeholder=x?.hasAddress?'Stored · leave empty to keep it':'https://…';
  for(const key of ['failed','missed','unusual'])$('route-'+key).checked=d[key];$('route-quiet').value=d.quietMinutes;$('route-enabled').checked=x?.enabled??true;
  $('route-summary').checked=!!d.summary;$('route-time').value=d.summary||'07:00';$('route-zone').value=d.timeZoneId||Intl.DateTimeFormat().resolvedOptions().timeZone||'UTC';daily();
  $('route-scope').value=d.schedules?.length?'some':'all';scope();
  $('route-schedules').innerHTML=schedules.map(s=>`<label class="check"><input type="checkbox" value="${esc(s.id)}" ${d.schedules?.includes(s.id)?'checked':''}> ${esc(s.name)}</label>`).join('')||'<p>No schedules yet.</p>';
  say('route-status','');if(!$('route-dialog').open)$('route-dialog').showModal();
}
$('route-form').onsubmit=attempt('route-status',async()=>{
  const {kind,id,revision}=editing,chosen=$('route-scope').value==='all'?null:[...$('route-schedules').querySelectorAll('input:checked')].map(x=>x.value);
  if(chosen&&!chosen.length)throw Error('Tick at least one schedule.');
  const definition={kind,schedules:chosen,failed:$('route-failed').checked,missed:$('route-missed').checked,unusual:$('route-unusual').checked,quietMinutes:number('route-quiet'),dashboardUrl:location.origin,...($('route-summary').checked?{summary:$('route-time').value,timeZoneId:$('route-zone').value.trim()}:{}),
    ...(kind==='Mail'?{connection:$('route-connection').value,recipients:$('route-recipients').value.split(/[\n,;]/).map(x=>x.trim()).filter(Boolean)}:{})};
  await api('/alert-routes/'+id,'PUT',{name:$('route-name').value,definition,address:kind==='Teams'?text('route-address'):null,enabled:$('route-enabled').checked,revision});
  $('route-dialog').close();await reload();status('Saved. Press "Send a test" to try it.');
});

// ---- Folders that start a schedule ----
let triggers=[],targets=[],watched=null;
async function loadFiles() {
  ({triggers,schedules:targets}=await api('/file-triggers'));
  $('file-list').innerHTML=triggers.map((x,i)=>row(`${x.folder} · ${x.pattern}`,`Starts ${targets.find(t=>t.id===x.scheduleId)?.name||'a deleted schedule'}${{Together:' once for all files',Complete:' when all files are there'}[x.mode]||' for every file'}${x.enabled?'':' · switched off'}${x.lastFileUtc?` · last file ${new Date(x.lastFileUtc).toLocaleString()}`:x.enabled?' · no file yet':''}`,button('Edit','edit',i)+button('Delete','delete',i),x.problem||'')).join('')||'<p>No folder is watched yet.</p>';
}
const fileHint=()=>{$('file-hint').hidden=targets.find(x=>x.id===$('file-schedule').value)?.usesFile??true;};$('file-schedule').onchange=fileHint;
const modeHint=()=>{const mode=$('file-mode').value;$('file-mode-hint').textContent={Each:'',Together:'The schedule gets all files in one run. For its parameter choose "Arrived files: all names" or "all full paths".',Complete:'Write one name for each file, with ; between them. Use * for the part that changes, for example orders-*.csv;customers-*.csv;prices.xml. If one is missing, nothing starts.'}[mode];$('file-pattern').placeholder=mode==='Complete'?'orders-*.csv;customers-*.csv':'*.csv;*.txt';};$('file-mode').onchange=modeHint;
function editFile(x=null) {
  if(!targets.length)return status('Add the schedule first. For "Repeat", choose "No timetable" if only the file should start it.',true);
  watched={id:x?.id??crypto.randomUUID(),revision:x?.revision??0};$('file-schedule').replaceChildren(...targets.map(t=>new Option(t.name,t.id)));$('file-schedule').value=x?.scheduleId??(targets.find(t=>t.usesFile)||targets[0]).id;fileHint();
  $('file-folder').value=x?.folder||'';$('file-pattern').value=x?.pattern||'*';$('file-settle').value=x?.settleSeconds??10;$('file-mode').value=x?.mode||'Each';modeHint();$('file-existing').checked=!!x?.includeExisting;$('file-enabled').checked=x?.enabled??true;
  $('file-picker').hidden=true;say('file-status','');$('file-dialog').showModal();
}
async function browseFolder(at) {
  const x=await api('/file-triggers/browse?path='+encodeURIComponent(at));if(x.path)$('file-folder').value=x.path;$('file-picker').hidden=false;
  const link=(text,to)=>`<button class="text" type="button" data-folder="${esc(to)}">${text}</button>`;
  $('file-picker').innerHTML=`<small>Folders on ${esc(x.server)}${x.path?' in '+esc(x.path):''}</small>${x.parent===null?'':link('↑ Up',x.parent)}${x.folders.map(f=>link('▸ '+esc(f.name),f.path)).join('')||'<small>No folders inside.</small>'}${x.truncated?'<small>More folders exist. Type the path.</small>':''}`;
}
$('file-new').onclick=()=>editFile();$('file-browse').onclick=attempt('file-status',()=>browseFolder($('file-folder').value.trim()));
$('file-picker').onclick=attempt('file-status',async e=>{const b=e.target.closest('[data-folder]');if(b)await browseFolder(b.dataset.folder);});
$('file-list').onclick=e=>{const b=e.target.closest('[data-do]');if(!b)return;const x=triggers[b.dataset.key];if(b.dataset.do==='edit')return editFile(x);
  if(confirm(`Stop watching ${x.folder}?`))act(async()=>{await api('/file-triggers/'+x.id,'DELETE');await reload();},'The folder is no longer watched.');};
$('file-form').onsubmit=attempt('file-status',async()=>{
  await api('/file-triggers/'+watched.id,'PUT',{definition:{scheduleId:$('file-schedule').value,folder:$('file-folder').value.trim(),pattern:$('file-pattern').value.trim(),mode:$('file-mode').value,settleSeconds:number('file-settle'),includeExisting:$('file-existing').checked,enabled:$('file-enabled').checked},revision:watched.revision});
  $('file-dialog').close();await reload();status('Saved. New files in this folder start the schedule.');
});

// ---- Outside monitor ----
$('monitor-form').onsubmit=attempt('monitor-status',async()=>{
  await api('/connections/heartbeat/monitor','PUT',{definition:{minutes:number('monitor-minutes')},secrets:{url:text('monitor-url')},revision:monitor?.revision??0});$('monitor-url').value='';await loadConnections();
});
$('monitor-test').onclick=attempt('monitor-status',async()=>{const r=await api('/connections/heartbeat/monitor/test','POST',{});say('monitor-status',(r.ok?'✓ ':'')+r.message+'.',!r.ok);});
$('monitor-remove').onclick=attempt('monitor-status',async()=>{if(!confirm('Stop calling the monitoring service? It will report Runner as down unless you switch it off there too.'))return;await api('/connections/heartbeat/monitor','DELETE');await loadConnections();});

// ---- Holiday calendars ----
$('calendar-days').innerHTML=[1,2,3,4,5,6,0].map(d=>`<label class="check"><input type="checkbox" value="${d}"> ${weekdayNames[d]}</label>`).join('');
function drawCalendars() {
  const today=new Date().toISOString().slice(0,10);
  $('calendar-list').innerHTML=holidayCalendars.map((x,i)=>{const dates=Object.keys(x.dates).sort(),next=dates.find(d=>d>=today);
    return row(x.name,`Off on ${x.daysOff.map(d=>weekdayNames[d]).join(', ')||'no weekday'} · ${dates.length} days off${next?` · next ${next} ${x.dates[next]}`:''}`,button('Edit','edit',i)+button('Delete','delete',i),dates.length&&!next?'All its days off are in the past. Add those of the next year':'');}).join('')||'<p>No calendar yet.</p>';
  if(sessionRoles&&!sessionRoles.includes('Operator'))for(const b of $('calendar-list').querySelectorAll('button'))b.disabled=true;
}
const dateLines=dates=>Object.entries(dates).sort().map(([d,name])=>name?`${d} ${name}`:d).join('\n');
function readDates() {
  return Object.fromEntries($('calendar-dates').value.split('\n').map(x=>x.trim()).filter(Boolean).map(line=>{const m=/^(\d{4}-\d{2}-\d{2})(?:\s+(.*))?$/.exec(line);
    if(!m||isNaN(new Date(m[1]+'T00:00:00Z'))||new Date(m[1]+'T00:00:00Z').toISOString().slice(0,10)!==m[1])throw Error(`Write the day as year-month-day instead of "${line}".`);return [m[1],(m[2]||'').slice(0,120)];}));
}
function editCalendar(x=null) {
  $('calendar-name').value=x?.name||'';$('calendar-name').readOnly=!!x;$('calendar-dates').value=x?dateLines(x.dates):'';$('calendar-file').value='';
  for(const box of $('calendar-days').querySelectorAll('input'))box.checked=(x?.daysOff??[6,0]).includes(Number(box.value));say('calendar-status','');$('calendar-dialog').showModal();
}
$('calendar-new').onclick=()=>editCalendar();
$('calendar-list').onclick=e=>{const b=e.target.closest('[data-do]');if(!b)return;const x=holidayCalendars[b.dataset.key];if(b.dataset.do==='edit')return editCalendar(x);
  if(confirm(`Delete the calendar ${x.name}?`))act(async()=>{await api('/calendars/'+encodeURIComponent(x.name),'DELETE');await loadCalendars();drawCalendars();},`${x.name} was deleted.`);};
// Whole-day events only; repeating rules are not expanded, the holiday files of calendars list every date.
$('calendar-file').onchange=attempt('calendar-status',async()=>{
  const file=$('calendar-file').files[0];if(!file)return;if(file.size>2e6)throw Error('The file is larger than 2 MB.');
  const found={},repeats=[];let left=0;
  for(const event of (await file.text()).replace(/\r?\n[ \t]/g,'').split('BEGIN:VEVENT').slice(1)){
    const value=name=>new RegExp(`^${name}(?:;[^:\\r\\n]*)?:(.*)$`,'m').exec(event)?.[1].trim(),day=v=>/^\d{8}$/.test(v||'')?Date.UTC(v.slice(0,4),v.slice(4,6)-1,v.slice(6,8)):null;
    const start=day(value('DTSTART')),end=day(value('DTEND'))??start+864e5;if(start===null){left++;continue;}if(value('RRULE'))repeats.push(value('SUMMARY')||'');
    const name=(value('SUMMARY')||'').replace(/\\([,;\\])/g,'$1').replace(/\\n/gi,' ').slice(0,120);for(let at=start,n=0;at<end&&n<60;at+=864e5,n++)found[new Date(at).toISOString().slice(0,10)]=name;
  }
  if(!Object.keys(found).length)throw Error('The file has no whole-day events.');
  $('calendar-dates').value=dateLines({...found,...readDates()});
  say('calendar-status',`${Object.keys(found).length} days added. Check the list, then save.${left?` ${left} events with a time were left out.`:''}${repeats.length?` ${repeats.length} repeating events were added only once: ${repeats.slice(0,3).join(', ')}.`:''}`);
});
$('calendar-form').onsubmit=attempt('calendar-status',async()=>{
  const name=$('calendar-name').value.trim();if(!$('calendar-name').readOnly&&holidayCalendars.some(x=>x.name===name))throw Error('A calendar with this name exists. Edit it instead.');
  await api('/calendars/'+encodeURIComponent(name),'PUT',{daysOff:[...$('calendar-days').querySelectorAll('input:checked')].map(x=>Number(x.value)),dates:readDates()});
  $('calendar-dialog').close();await loadCalendars();drawCalendars();status(`${name} was saved. The next runs were planned again.`);await refresh();
});

let admin=false;
async function reload(){if(admin)await Promise.all([loadConnections(),loadRoutes(),loadFiles()]);applyPermissions();document.dispatchEvent(new CustomEvent('runner:setup-changed'));}
api('/session').then(async s=>{admin=s.roles.includes('Admin');$('setup-admin').hidden=!admin;$('calendar-new').disabled=!s.roles.includes('Operator');await loadCalendars();drawCalendars();await reload();}).catch(e=>status(e.message,true));
})();
