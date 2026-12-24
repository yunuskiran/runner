// Operations module screen: queue named database commands and configured applications. Uses app.js helpers.
(() => {
let resources = null;
mountModule('operations', '↗ Ready to run', "<section id=\"operations\" class=\"panel\"><div class=\"section-title\"><div><h2>Ready-to-run operations</h2><p>Named resources · shared execution, logs, retry and alerting</p></div><span class=\"tag\">BUILT IN</span></div><div class=\"function-grid\">\n<form id=\"database-operation\"><h3>Database command</h3><div class=\"form-row\"><label>Provider<select id=\"db-provider\"><option>Postgres</option><option>Mssql</option></select></label><label>Connection<select id=\"db-connection\" required></select></label></div><label>SQL command<textarea id=\"db-command\" rows=\"4\" spellcheck=\"false\" required>SELECT @value AS value</textarea></label><label>JSON parameters<textarea id=\"db-parameters\" rows=\"2\">{\"value\":42}</textarea></label><div class=\"form-row\"><label>Mode<select id=\"db-mode\"><option value=\"query\">Query rows</option><option value=\"execute\">Execute</option><option value=\"scalar\">Scalar</option></select></label><label>Timeout · seconds<input id=\"db-timeout\" type=\"number\" min=\"1\" max=\"300\" value=\"30\" required></label></div><label>Max attempts · use 1 for non-idempotent writes<input id=\"db-attempts\" type=\"number\" min=\"1\" max=\"20\" value=\"1\" required></label><button id=\"db-submit\">Queue database command →</button><p>Connections are added under Set up, never in the job. SQL parameters are bound by the selected provider.</p></form>\n<form id=\"process-operation\" class=\"function-run\"></form></div><p id=\"resource-status\"></p></section>");
$('process-operation').innerHTML=`<div class="section-title"><h3>Run an application</h3><button id="application-setup" class="secondary" type="button" hidden>Set up applications</button></div>
<label>Application<select id="process-application" required></select></label><p id="process-empty" hidden>No application is set up yet. An administrator can choose one with "Set up applications".</p>
<div id="process-parameters" class="parameters"></div>
<div class="form-row"><label>Stop after · minutes<input id="process-timeout" type="number" min="1" max="1440" value="5" required></label><label>Attempts if it fails<input id="process-attempts" type="number" min="1" max="20" value="1" required></label></div>
<p>1 attempt means a failed run is not started again. Use more only when repeating the work does no harm.</p>
<button id="process-submit">Run now →</button>
<details id="process-timetable"><summary>Run it on a schedule</summary><label>Schedule name<input id="process-schedule-name" maxlength="120" placeholder="Nightly report"></label>
<div class="form-row"><label>Repeat<select id="process-repeat"><option value="daily">Every day</option><option value="weekdays">Monday to Friday</option><option value="weekly">Every week</option><option value="monthly">Every month</option><option value="workday">Working day of the month</option><option value="day">Every few days</option><option value="week">Every few weeks</option><option value="hourly">Every hour</option><option value="minutes">Every few minutes</option><option value="cron">Cron expression</option><option value="none">No timetable · started by a file, another schedule or by hand</option></select></label>
<label data-repeat="weekly">Day<select id="process-weekday"><option value="1">Monday</option><option value="2">Tuesday</option><option value="3">Wednesday</option><option value="4">Thursday</option><option value="5">Friday</option><option value="6">Saturday</option><option value="0">Sunday</option></select></label>
<label data-repeat="monthly">Day of the month<input id="process-monthday" type="number" min="1" max="31" value="1"></label>
<label data-repeat="daily weekdays weekly monthly">Time<input id="process-time" type="time" value="09:00"></label>
<label data-repeat="hourly">At minute<input id="process-minute" type="number" min="0" max="59" value="0"></label>
<label data-repeat="minutes">Minutes between runs<select id="process-every"><option>5</option><option>10</option><option selected>15</option><option>20</option><option>30</option></select></label>
<label data-repeat="cron">Cron · five fields<input id="process-cron" maxlength="120" placeholder="0 9 * * 1-5"></label></div>
<div id="process-rule" class="form-row rule-fields"></div>
<div class="form-row"><label>If the previous run has not finished<select id="process-overlap"><option value="Skip">Leave the next run out</option><option value="Wait">Start it when the previous one ends</option><option value="Allow">Start it anyway</option></select></label><label>Holiday calendar<select id="process-calendar" data-calendars><option value="">None</option></select></label></div>
<div class="form-row"><label>When it succeeds, start<select id="process-success" data-schedules><option value="">Nothing</option></select></label><label>When it fails for good, start<select id="process-failure" data-schedules><option value="">Nothing</option></select></label></div>
<p id="process-monthnote" hidden>Months without this day are skipped.</p>
<div class="form-row"><label>Time zone<input id="process-timezone" maxlength="120"></label><label>Alert if not successful within · minutes, optional<input id="process-deadline" type="number" min="1" max="1440" step="any" placeholder="No alert"></label><label>Result needed by · optional, warns before it is late<input id="process-ready" type="time"></label><label>Never at the same time as others with this label · optional<input id="process-resource" list="resource-names" maxlength="64" placeholder="Logo database"></label></div>
<label class="check"><input id="process-unusual" type="checkbox" checked> Warn about unusual runs, for example one that ends much too early</label>
<button id="process-schedule" class="secondary" type="button">Add schedule with these parameters</button></details>
<p>Parameters are stored with the job and visible to everyone who can open it: do not enter passwords here. The output appears in the job log while the application runs.</p>`;
$('operations').insertAdjacentHTML('beforeend',`<dialog id="application-dialog"><div class="section-title"><h2>Applications</h2><button id="application-close" class="secondary" type="button">Close</button></div><p id="application-status" role="status"></p>
<div id="application-overview"><div id="application-list"></div><div class="form-row"><button id="application-add" type="button">Add an application</button><button id="application-import" class="secondary" type="button">Import from Windows Task Scheduler</button></div></div>
<div id="application-picker" hidden><h3>Choose the program</h3><p id="picker-where"></p><div class="picker-path"><input id="picker-path" aria-label="Folder" spellcheck="false"><button id="picker-go" class="secondary" type="button">Open folder</button></div><div id="picker-list"></div><button id="picker-back" class="secondary" type="button">Back</button></div>
<div id="application-trials" hidden><h3>Compare the new version</h3><p id="trials-about"></p><div id="trials-list"></div><div class="form-row"><button id="trials-accept" type="button">Use the new version from now on</button><button id="trials-back" class="secondary" type="button">Back</button></div></div>
<div id="application-tasks" hidden><h3>Import from Windows Task Scheduler</h3><p>In Task Scheduler, right-click a task and choose <strong>Export…</strong>. For all tasks at once, run this in PowerShell on the server and choose the file:</p><pre>schtasks /query /xml ONE | Out-File tasks.xml</pre>
<label>Exported file<input id="import-file" type="file" accept=".xml,text/xml" multiple></label>
<div id="import-found" hidden><p id="import-summary"></p><div id="import-list"></div><label>Time zone of the timetables<input id="import-zone" maxlength="120"></label>
<label class="check"><input id="import-paused" type="checkbox" checked> Create the schedules paused, so that no program runs twice while its old task is still active</label></div><div class="form-row"><button id="import-run" type="button" disabled>Import the ticked tasks</button><button id="import-back" class="secondary" type="button">Back</button></div></div>
<form id="application-form" hidden><label>Program<span class="picker-path"><input id="application-file" readonly><button id="application-change" class="secondary" type="button">Change</button></span></label><p id="application-found"></p>
<label>Name in Runner<input id="application-name" maxlength="64" pattern="[A-Za-z0-9][A-Za-z0-9._\\-]*" title="Letters, digits, dot, minus and underscore" required></label>
<fieldset><legend>Parameters that can be set for each run</legend><input id="application-search" type="search" placeholder="Filter settings" aria-label="Filter settings"><div id="application-settings"></div><div class="picker-path"><input id="application-extra" placeholder="Another setting, for example Report:Day" aria-label="Another setting"><button id="application-extra-add" class="secondary" type="button">Add</button></div></fieldset>
<fieldset><legend>Passwords and connections</legend><p>Runner gives these to the application at every start. They are stored encrypted under "Set up" and never shown in jobs or logs.</p><datalist id="application-setting-names"></datalist><div id="application-secrets"></div><button id="application-secret-add" class="secondary" type="button">Add a stored value</button></fieldset>
<fieldset><legend>When a run counts as failed</legend><p>A run always fails when the program reports an error with its exit code. These rules also catch programs that do not.</p><label>It writes one of these texts · one per line<textarea id="application-fail" rows="2" spellcheck="false" placeholder="ERROR"></textarea></label><label>It does not write one of these files · one per line, * for the part that changes<textarea id="application-files" rows="2" spellcheck="false" placeholder="D:\\Reports\\report-*.xlsx"></textarea></label>
<label>The database does not confirm the result<select id="application-check"></select></label><div id="application-check-box" hidden><label>SQL query · nothing, 0 or an empty value means failed<textarea id="application-check-sql" rows="3" maxlength="2000" spellcheck="false" placeholder="SELECT COUNT(*) FROM Sales WHERE LoadedAt >= @started"></textarea></label><p id="application-check-names"></p></div></fieldset>
<fieldset><legend>Before the start</legend><p>The program is not started when one of these is not in order, and Runner says which.</p><label>Free disk space · GB, optional<input id="application-disk" type="number" min="1" max="100000" placeholder="Not checked"></label><label>Folders that must be reachable · one per line<textarea id="application-before-folders" rows="2" spellcheck="false" placeholder="D:\\Exchange"></textarea></label><div id="application-before-databases"></div></fieldset>
<fieldset><legend>When a new version does not work</legend><label>Keep the last working version<select id="application-keep"><option value="">No</option><option value="Button">Yes · a failed run gets a button to run with it</option><option value="Automatic">Yes · and use it at once when a new version fails</option></select></label><p id="application-keep-note" hidden></p></fieldset>
<fieldset><legend>Try a new version first</legend><p>After every successful run, Runner starts the new version with the same parameters and shows what is different.</p><label>New version<span class="picker-path"><input id="trial-file" readonly placeholder="Not used"><button id="trial-choose" class="secondary" type="button">Choose</button><button id="trial-clear" class="text" type="button">Stop trying</button></span></label>
<div id="trial-box" hidden><p class="missed">The new version really does the work a second time. Give it a test database and another output folder here.</p><label>Other values for the new version · one "Setting=value" per line<textarea id="trial-settings" rows="2" spellcheck="false" placeholder="Report:Output=D:\\Test"></textarea></label><div id="trial-secrets"></div><button id="trial-secret-add" class="secondary" type="button">Add a stored value</button>
<label class="check"><input id="trial-sure" type="checkbox"> The new version may do its work in addition to the real run</label></div></fieldset>
<label>How the application receives them<select id="application-method"></select></label>
<label class="check"><input id="application-attach" type="checkbox"> Collect its log messages and trace (.NET 6 or later)</label>
<details><summary>More options</summary><label class="check"><input id="application-additional" type="checkbox"> Allow extra command-line arguments for each run</label><label>Fixed command-line arguments · one per line<textarea id="application-arguments" rows="3" spellcheck="false"></textarea></label><label>Environment variables · one "NAME=value" per line, not for passwords<textarea id="application-environment" rows="3" spellcheck="false" placeholder="DOTNET_ENVIRONMENT=Production"></textarea></label><label>Working folder · empty uses the program's folder<input id="application-folder" spellcheck="false"></label></details>
<div class="form-row"><button type="submit">Save application</button><button id="application-cancel" class="secondary" type="button">Cancel</button></div></form></dialog>`);
function connectionOptions() {
  const connections=resources?.connections.filter(x=>x.provider===$('db-provider').value)||[];
  $('db-connection').innerHTML=connections.map(c=>`<option value="${esc(c.name)}">${esc(c.name)}</option>`).join('');
  $('db-submit').disabled=!connections.length;
}
$('db-provider').onchange=connectionOptions;
$('database-operation').onsubmit=e=>{e.preventDefault();act(()=>api('/jobs','POST',{type:'runner.database',maxAttempts:Number($('db-attempts').value),payload:{connection:$('db-connection').value,commandText:$('db-command').value,parameters:JSON.parse($('db-parameters').value),mode:$('db-mode').value,timeoutSeconds:Number($('db-timeout').value)}}),'Database command queued.');};
const element=(tag,properties={},...children)=>{const node=Object.assign(document.createElement(tag),properties);node.append(...children);return node;};
const pairs=text=>text.split('\n').filter(x=>x.trim()).map(line=>{const at=line.indexOf('=');if(at<1)throw Error(`Write "Name=value" instead of "${line.trim()}".`);return [line.slice(0,at).trim(),line.slice(at+1).trim()];});
const lines=text=>text.split('\n').map(x=>x.replace(/\r$/,'')).filter(x=>x!=='');

// ---- Dates that change with the day of the run ----
let runDates=null;
const loadRunDates=async()=>{runDates=await api('/run-dates?timeZoneId='+encodeURIComponent(Intl.DateTimeFormat().resolvedOptions().timeZone||'UTC'));};
// The input keeps the stored text, for example {date:yesterday|dd.MM.yyyy}; it is hidden while a date is chosen.
function dateChooser(name,input) {
  if(!runDates)return [];
  const file=/^\{file:([a-z]+)\}$/.exec(input.value)?.[1],files=runDates.files||[];
  const known=/^\{date:([a-z0-9-]+)(?:\|([^{}|]+))?\}$/.exec(input.value),chosen=known&&runDates.dates.some(x=>x.name===known[1])&&runDates.formats.includes(known[2]||runDates.formats[0])?known:null;
  const kind=element('select',{},new Option('Fixed value',''),...runDates.dates.map(x=>new Option(x.title,x.name)),...files.map(x=>new Option(x.title,'file:'+x.name))),format=element('select'),example=element('small');
  kind.dataset.date=name;kind.setAttribute('aria-label',name+': kind of value');format.dataset.format=name;format.setAttribute('aria-label',name+': date format');
  const draw=()=>{const date=runDates.dates.find(x=>x.name===kind.value),at=format.value||runDates.formats[0];const file=kind.value.startsWith('file:');input.hidden=!!date||file;format.hidden=!date;example.hidden=!date&&!file;if(file)example.textContent='For a schedule that a file starts, see Set up';if(!date)return;
    format.replaceChildren(...runDates.formats.map((x,i)=>new Option(`${date.examples[i]} (${x})`,x)));format.value=at;example.textContent=`A run today receives ${date.examples[runDates.formats.indexOf(at)]}`;};
  const write=()=>{const fixed=!kind.value;draw();input.value=fixed?'':kind.value.startsWith('file:')?`{${kind.value}}`:`{date:${kind.value}${format.value===runDates.formats[0]?'':'|'+format.value}}`;};
  kind.value=chosen?chosen[1]:files.some(x=>x.name===file)?'file:'+file:'';if(chosen){format.append(new Option('',chosen[2]||runDates.formats[0]));}draw();
  kind.oninput=format.oninput=write;
  return [kind,format,example];
}
// ---- Parameter fields of one application, used by the run form and the schedule editor ----
// One field per allowed setting; a section (Report:*) gets a box for "Name=value" lines. Returns a function that reads them.
function parameterFields(box,application,payload={}) {
  box.replaceChildren();const values={...payload.settings},fields=[];
  const take=name=>{const key=Object.keys(values).find(x=>x.toLowerCase()===name.toLowerCase());if(key===undefined)return '';const value=values[key];delete values[key];return String(value);};
  for(const name of (application?.settings||[]).filter(x=>!x.endsWith(':*'))) {
    const input=element('input',{maxLength:4096,placeholder:'Unchanged',value:take(name)});input.dataset.setting=name;
    box.append(element('div',{className:'parameter'},element('label',{},name,input),...dateChooser(name,input)));fields.push(()=>input.value===''?[]:[[name,input.value]]);
  }
  for(const name of (application?.settings||[]).filter(x=>x.endsWith(':*'))) {
    const prefix=name.slice(0,-1),own=Object.keys(values).filter(x=>x.toLowerCase().startsWith(prefix.toLowerCase()));
    const input=element('textarea',{rows:3,spellcheck:false,placeholder:'Name=value',value:own.map(x=>x.slice(prefix.length)+'='+take(x)).join('\n')});input.dataset.section=prefix;
    box.append(element('label',{},`${name.slice(0,-2)} settings · one "Name=value" per line`,input));fields.push(()=>pairs(input.value).map(([key,value])=>[prefix+key,value]));
  }
  let extra=null;
  if(application?.acceptsArguments) {
    extra=element('textarea',{rows:2,spellcheck:false,value:(payload.arguments||[]).join('\n')});extra.dataset.arguments='';
    box.append(element('label',{},'Extra command-line arguments · one per line',extra));
  }
  if(extra||box.querySelector('textarea'))box.append(element('p',{textContent:'A date that changes with the day can be written in these boxes too: {date:yesterday} or {date:yesterday|dd.MM.yyyy}. {file:path} is the file that started the schedule.'}));
  return ()=>{const settings=Object.fromEntries(fields.flatMap(read=>read()));
    return {...(extra&&lines(extra.value).length?{arguments:lines(extra.value)}:{}),...(Object.keys(settings).length?{settings}:{})};};
}
const applicationNamed=name=>resources?.applications.find(a=>a.name===name);
let readParameters=()=>({});
const selectApplication=()=>{readParameters=parameterFields($('process-parameters'),applicationNamed($('process-application').value));};
$('process-application').onchange=selectApplication;
const processPayload=()=>({application:$('process-application').value,timeoutSeconds:Math.round(Number($('process-timeout').value)*60),...readParameters()});

// ---- Timetable without cron knowledge ----
const processRule=ruleFields($('process-rule'),true);loadCalendars().catch(()=>{});
const showRepeat=()=>{const kind=$('process-repeat').value;for(const label of $('process-timetable').querySelectorAll('[data-repeat]'))label.hidden=!label.dataset.repeat.split(' ').includes(kind);
  processRule.kind(['day','week','workday'].includes(kind)?kind:'');
  $('process-monthnote').hidden=kind!=='monthly'||Number($('process-monthday').value)<29;};
$('process-repeat').onchange=$('process-monthday').oninput=showRepeat;showRepeat();
function timetable() {
  const kind=$('process-repeat').value,number=(id,min,max)=>{const n=Number($(id).value);if($(id).value===''||!Number.isInteger(n)||n<min||n>max)throw Error(`Enter a whole number from ${min} to ${max}.`);return n;};
  if(kind==='cron'){if(!$('process-cron').value.trim())throw Error('Enter a cron expression.');return $('process-cron').value.trim();}
  if(kind==='minutes')return `*/${$('process-every').value} * * * *`;
  if(kind==='hourly')return `${number('process-minute',0,59)} * * * *`;
  if(!$('process-time').value)throw Error('Choose a time.');
  const [hour,minute]=$('process-time').value.split(':').map(Number);
  return `${minute} ${hour} ${kind==='monthly'?number('process-monthday',1,31):'*'} * ${kind==='weekdays'?'1-5':kind==='weekly'?$('process-weekday').value:'*'}`;
}
$('process-timezone').value=Intl.DateTimeFormat().resolvedOptions().timeZone||'UTC';
$('process-operation').onsubmit=e=>{e.preventDefault();act(()=>api('/jobs','POST',{type:'runner.process',maxAttempts:Number($('process-attempts').value),timeZoneId:Intl.DateTimeFormat().resolvedOptions().timeZone||'UTC',payload:processPayload()}),'Application run queued.');};
$('process-schedule').onclick=()=>act(()=>{
  if(!$('process-timeout').reportValidity()||!$('process-attempts').reportValidity())throw Error('Check the time limit and attempts.');
  return api('/schedules','POST',{type:'runner.process',payload:processPayload(),...(['day','week','workday'].includes($('process-repeat').value)?{rule:processRule.read()}:$('process-repeat').value==='none'?{enabled:false,intervalSeconds:yearly}:{cron:timetable()}),...followUps('process'),overlapPolicy:$('process-overlap').value,holidayCalendar:$('process-calendar').value||null,timeZoneId:$('process-timezone').value,maxAttempts:Number($('process-attempts').value),name:$('process-schedule-name').value||null,deadlineSeconds:minutes('process-deadline'),watchUnusual:$('process-unusual').checked});
},'Application schedule created.');

// The schedule editor shows the same fields; its JSON box stays the value that is saved.
document.addEventListener('runner:schedule-detail',e=>{
  const {schedule,box,json}=e.detail;if(schedule.type!=='runner.process')return;
  const payload=JSON.parse(schedule.payload),application=applicationNamed(payload.application);if(!application)return;
  const fields=element('div'),limit=element('input',{type:'number',min:1,max:1440,step:'any',value:(payload.timeoutSeconds??300)/60,required:true}),problem=element('p',{className:'missed'});
  const read=parameterFields(fields,application,payload);
  box.append(element('p',{},'Application: ',element('strong',{textContent:payload.application})),fields,element('label',{},'Stop after · minutes',limit),problem);
  box.oninput=()=>{try{json.value=JSON.stringify({application:payload.application,timeoutSeconds:Math.round(Number(limit.value)*60),...read()},null,2);problem.textContent='';}catch(error){json.value='';problem.textContent=error.message;}};
  box.hidden=false;json.closest('label').hidden=true;
});

// ---- Setup by an administrator: choose the program, tick its settings ----
const setup={revision:0,settings:new Map(),file:'',secrets:new Set()};
const say=(text,error=false)=>{$('application-status').textContent=text;$('application-status').className=error?'missed':'';};
const attempt=fn=>async e=>{e?.preventDefault();try{say('');await fn(e);}catch(error){say(error.message,true);}};
const view=name=>{for(const id of ['overview','picker','trials','tasks','form'])$('application-'+id).hidden=id!==name;};
const keptText=x=>`${x.version||'version'} (worked ${new Date(x.workedUtc).toLocaleString()})`;
let applications=[],pickerReturn='overview';
async function overview() {
  const all=await api('/applications');applications=all.applications;view('overview');
  $('application-list').innerHTML=applications.map(a=>`<div class="package-item"><div><strong>${esc(a.name)}</strong><small>${esc(a.definition.fileName)}</small>${a.installed?'':'<small class="missed">The program was not found on this server</small>'}${a.kept.length?`<small>Kept on this server: ${esc(a.kept.map(keptText).join(' · '))}</small>`:''}</div><div>${a.definition.trial?`<button class="text" type="button" data-application="${esc(a.name)}" data-trials>Compare</button>`:''}<button class="text" type="button" data-application="${esc(a.name)}">Edit</button><button class="text" type="button" data-application="${esc(a.name)}" data-remove>Delete</button></div></div>`).join('')
    +all.configured.map(name=>`<div class="package-item"><div><strong>${esc(name)}</strong><small>Defined in Runner's configuration</small></div></div>`).join('')||'<p>No applications yet.</p>';
}
// ---- What the new version did differently ----
let compared=null;
async function compare(a) {
  const trials=await api(`/applications/${encodeURIComponent(a.name)}/trials`);compared=a;view('trials');
  const done=trials.filter(x=>x.differences),same=done.filter(x=>!x.differences.length).length;
  $('trials-about').textContent=`${a.name} · new version ${a.definition.trial.fileName}. ${done.length?`Compared ${done.length} ${done.length===1?'run':'runs'}: ${same} the same, ${done.length-same} different.`:'Nothing has been compared yet. It starts after the next successful run.'}`;
  $('trials-list').innerHTML=trials.map(x=>`<div class="package-item"><div><strong>${esc(new Date(x.createdUtc).toLocaleString())}</strong>${!x.differences?`<small${x.problem?' class="missed"':''}>${esc(x.problem?'Could not be compared: '+x.problem:'Not finished yet')}</small>`:x.differences.length?x.differences.map(d=>`<small class="missed">${esc(d)}</small>`).join(''):'<small>✓ No difference</small>'}</div></div>`).join('');
}
$('trials-back').onclick=attempt(overview);
$('trials-accept').onclick=attempt(async()=>{if(!confirm(`Start ${compared.definition.trial.fileName} for ${compared.name} from now on?`))return;
  await api(`/applications/${encodeURIComponent(compared.name)}/trials/accept`,'POST',{revision:compared.revision});await loadResources();await overview();say(`${compared.name} now runs the new version.`);});

async function browse(path) {
  const found=await api('/applications/browse?path='+encodeURIComponent(path));view('picker');
  $('picker-path').value=found.path;$('picker-where').textContent=`Files on the server ${found.server}. On a cluster, the program must be at the same place on every server.`;
  const row=(text,value,kind)=>{const b=element('button',{type:'button',className:'text',textContent:text});b.dataset[kind]=value;return b;};
  $('picker-list').replaceChildren(...(found.parent!=null&&found.path?[row('↑ Up','','folder')]:[]),...found.programs.map(x=>row('▣ '+x.name,x.path,'program')),...found.folders.map(x=>row('▸ '+x.name,x.path,'folder')));
  if(found.parent!=null&&found.path)$('picker-list').firstChild.dataset.folder=found.parent;
  if(!found.programs.length)$('picker-list').append(element('p',{textContent:'No programs in this folder.'}));
  if(found.truncated)$('picker-list').append(element('p',{textContent:'Not everything is shown. Type the folder above.'}));
}
function drawSettings() {
  const wanted=$('application-search').value.toLowerCase();
  $('application-settings').replaceChildren(...[...setup.settings].filter(([name])=>name.toLowerCase().includes(wanted)).map(([name,on])=>{
    const box=element('input',{type:'checkbox',checked:on,value:name});
    return element('label',{className:'check'},box,' '+name,...(setup.secrets.has(name)?[element('small',{className:'missed',textContent:' looks like a password or connection: its value would be visible in jobs. Better choose a stored value below'})]:[]));
  }));
  if(!setup.settings.size)$('application-settings').append(element('p',{textContent:'No settings were found. Add the names below if you know them.'}));
}
// Stored values: which setting receives which secret or database connection.
let stored=[];
function secretRow(name='',reference='',list='application-secrets') {
  const setting=element('input',{value:name,placeholder:'Setting, for example ConnectionStrings:Main'});setting.setAttribute('list','application-setting-names');setting.setAttribute('aria-label','Setting');
  const value=element('select');value.setAttribute('aria-label','Stored value');value.append(new Option('Choose…',''),...stored.map(x=>new Option(x.text,x.reference)));
  if(reference&&!stored.some(x=>x.reference===reference))value.append(new Option(reference+' · missing',reference));value.value=reference;
  const remove=element('button',{type:'button',className:'text',textContent:'Remove'}),row=element('div',{className:'secret-row'},setting,value,remove);remove.onclick=()=>row.remove();
  $(list).append(row);
}
const secretSettings=(list='application-secrets')=>Object.fromEntries([...$(list).children].map(row=>[row.querySelector('input').value.trim(),row.querySelector('select').value]).filter(x=>x[0]||x[1]).map(x=>{if(!x[0]||!x[1])throw Error('Choose both the setting and its stored value.');return x;}));
const addSecret=list=>attempt(()=>{if(!stored.length)throw Error('Nothing is stored yet. Add a secret value or a database connection under "Set up" first.');secretRow('','',list);});
$('application-secret-add').onclick=addSecret('application-secrets');$('trial-secret-add').onclick=addSecret('trial-secrets');
// The names a query of the result check may use for the parameters of the run.
const drawCheck=()=>{$('application-check-box').hidden=!$('application-check').value;
  const names=[...setup.settings].filter(x=>x[1]&&!x[0].endsWith(':*')).map(x=>'@'+x[0].replace(/[^A-Za-z0-9_]/g,'_'));
  $('application-check-names').textContent=`@started is the start of the run in UTC.${names.length?` Parameters of the run: ${names.join(', ')}. Use only those that every run sets.`:''}`;};
$('application-check').onchange=drawCheck;
const drawTrial=()=>{const on=!!setup.trial;$('trial-file').value=setup.trial;$('trial-box').hidden=!on;$('trial-clear').hidden=!on;$('trial-sure').required=on;};
$('trial-choose').onclick=attempt(()=>{pickerReturn='trial';return browse((setup.trial||setup.file).replace(/[\\/][^\\/]*$/,'')||'/');});
$('trial-clear').onclick=()=>{setup.trial='';$('trial-settings').value='';$('trial-secrets').replaceChildren();drawTrial();};
async function edit(file,name='',definition=null,revision=0) {
  const all=await api('/connections'),names=[...all.connections,...all.configured];
  stored=[...names.filter(x=>x.kind==='secret').map(x=>({text:'Secret '+x.name,reference:'secret/'+x.name})),...names.filter(x=>x.kind==='database').map(x=>({text:'Connection '+x.name,reference:'connection/'+x.name}))];
  let found;try{found=await api('/applications/inspect?path='+encodeURIComponent(file));}
  catch(error){if(!definition)throw error;found={settings:[],canAttach:definition.attach,problem:error.message};}
  const allowed=definition?.allowedSettings||[];
  Object.assign(setup,{file,revision,secrets:new Set(found.settings.filter(x=>x.secret).map(x=>x.name))});
  setup.settings=new Map(found.settings.map(x=>[x.name,allowed.some(a=>a.toLowerCase()===x.name.toLowerCase())]));
  for(const other of allowed)if(![...setup.settings.keys()].some(x=>x.toLowerCase()===other.toLowerCase()))setup.settings.set(other,true);
  $('application-file').value=file;$('application-name').value=name||found.name.replace(/[^A-Za-z0-9._-]/g,'-').replace(/^[^A-Za-z0-9]+/,'').slice(0,64);$('application-name').readOnly=revision!==0;
  $('application-found').textContent=[found.runtime?`.NET ${found.runtime} application.`:'.NET version not detected.',found.settingsFile?`Settings read from ${found.settingsFile}.`:'',found.problem||''].filter(Boolean).join(' ');
  const direct='Directly · the usual choice for appsettings.json',files=[...new Set([found.settingsFile,definition?.settingsFile].filter(Boolean))];
  $('application-method').replaceChildren(new Option(direct,''),...files.map(x=>new Option(`Through a temporary copy with an edited ${x}`,x)));
  $('application-method').value=definition?definition.settingsFile:found.settingsFile&&(!found.canAttach||found.settingsFile.endsWith('.config'))?found.settingsFile:'';
  $('application-attach').checked=definition?definition.attach:!!found.canAttach;
  $('application-additional').checked=!!definition?.allowAdditionalArguments;$('application-arguments').value=(definition?.arguments||[]).join('\n');
  $('application-environment').value=Object.entries(definition?.environment||{}).map(x=>x.join('=')).join('\n');$('application-folder').value=definition?.workingDirectory||'';
  $('application-fail').value=(definition?.failOnOutput||[]).join('\n');$('application-files').value=(definition?.requiredFiles||[]).join('\n');
  $('application-check').replaceChildren(new Option('Not used',''),...names.filter(x=>x.kind==='database').map(x=>new Option('Ask the database '+x.name,x.name)));
  const check=definition?.check;if(check&&![...$('application-check').options].some(x=>x.value===check.connection))$('application-check').append(new Option(check.connection+' · missing',check.connection));
  $('application-check').value=check?.connection||'';$('application-check-sql').value=check?.commandText||'';drawCheck();
  const before=definition?.before,asked=before?.databases||[];$('application-disk').value=before?.freeGigabytes??'';$('application-before-folders').value=(before?.folders||[]).join('\n');
  $('application-before-databases').replaceChildren(...[...new Set([...names.filter(x=>x.kind==='database').map(x=>x.name),...asked])].map(x=>{const label=element('label',{className:'check'}),box=element('input',{type:'checkbox',value:x,checked:asked.includes(x)});label.append(box,` The database ${x} must answer`);return label;}));
  $('application-keep').value=definition?.keepVersions||'';const kept=applications.find(x=>x.name===name)?.kept||[];$('application-keep-note').hidden=!kept.length;$('application-keep-note').textContent='Kept on this server: '+kept.map(keptText).join(' · ');
  setup.trial=definition?.trial?.fileName||'';$('trial-settings').value=Object.entries(definition?.trial?.settings||{}).map(x=>x.join('=')).join('\n');$('trial-secrets').replaceChildren();
  for(const [setting,reference] of Object.entries(definition?.trial?.secretSettings||{}))secretRow(setting,reference,'trial-secrets');$('trial-sure').checked=!!setup.trial;drawTrial();
  $('application-search').value='';drawSettings();$('application-setting-names').replaceChildren(...[...setup.settings.keys()].map(x=>element('option',{value:x})));
  $('application-secrets').replaceChildren();for(const [setting,reference] of Object.entries(definition?.secretSettings||{}))secretRow(setting,reference);view('form');
}
const rules=id=>{const all=lines($(id).value).map(x=>x.trim()).filter(Boolean);return all.length?all:null;};
const beforeStart=()=>{const folders=rules('application-before-folders')||[],databases=[...$('application-before-databases').querySelectorAll('input:checked')].map(x=>x.value),freeGigabytes=Number($('application-disk').value)||null;
  return folders.length||databases.length||freeGigabytes?{freeGigabytes,folders,databases}:null;};
const editing=()=>({before:beforeStart(),secretSettings:secretSettings(),fileName:setup.file,workingDirectory:$('application-folder').value.trim(),arguments:lines($('application-arguments').value),allowAdditionalArguments:$('application-additional').checked,
  environment:Object.fromEntries(pairs($('application-environment').value)),allowedSettings:[...setup.settings].filter(x=>x[1]&&!Object.keys(secretSettings()).some(y=>y.toLowerCase()===x[0].toLowerCase())).map(x=>x[0]),attach:$('application-attach').checked,settingsFile:$('application-method').value,
  failOnOutput:rules('application-fail'),requiredFiles:rules('application-files'),keepVersions:$('application-keep').value||null,
  check:$('application-check').value?{connection:$('application-check').value,commandText:$('application-check-sql').value.trim()}:null,
  trial:setup.trial?{fileName:setup.trial,settings:Object.fromEntries(pairs($('trial-settings').value)),secretSettings:secretSettings('trial-secrets')}:null});
$('application-setup').onclick=()=>act(async()=>{say('');await overview();$('application-dialog').showModal();},'Applications loaded.');
$('application-close').onclick=()=>$('application-dialog').close();
$('application-add').onclick=attempt(()=>{Object.assign(setup,{revision:0,file:''});pickerReturn='overview';return browse('');});
// ---- Import: the server reads the exported file, this screen saves the ticked tasks one by one ----
let imported=[];
$('application-import').onclick=attempt(()=>{imported=[];$('import-file').value='';$('import-found').hidden=true;$('import-run').disabled=true;view('tasks');});
$('import-back').onclick=attempt(overview);
$('import-file').onchange=attempt(async()=>{
  imported=[];$('import-found').hidden=true;$('import-run').disabled=true;let zone='',limit=0,server='';
  for(const file of $('import-file').files){
    const r=await fetch('/api/applications/import',{method:'POST',headers:{'Content-Type':'application/octet-stream','X-Runner-Request':'1'},body:file}),found=await r.json().catch(()=>({}));
    if(!r.ok)throw Error(`${file.name}: ${found.error||(r.status===413?'The file is larger than 4 MB. Export fewer tasks.':'Request failed ('+r.status+')')}`);
    for(const task of found.tasks){
      if(!task.name)task.name=file.name.replace(/\.xml$/i,'');
      // Files are read one after the other, so two of them may propose the same new name.
      if(!task.exists){const stem=task.application;for(let i=2;imported.some(x=>x.application.toLowerCase()===task.application.toLowerCase());i++)task.application=`${stem}-${i}`;}
      imported.push(task);
    }
    ({timeZone:zone,jobTimeoutSeconds:limit,server}=found);
  }
  const ready=imported.filter(x=>!x.problem).length;
  $('import-summary').textContent=`${ready} of ${imported.length} tasks can be imported. Programs were looked up on ${server}.`;
  $('import-zone').value=zone==='UTC'?Intl.DateTimeFormat().resolvedOptions().timeZone||zone:zone;
  $('import-list').replaceChildren(...imported.map((task,i)=>{
    const box=element('input',{type:'checkbox',checked:!task.problem&&task.enabled,disabled:!!task.problem});box.dataset.task=i;task.box=box;task.result=element('small');
    const notes=[...task.notes,...(!task.problem&&task.timeoutSeconds>limit?[`Runner stops every job after ${Math.round(limit/60)} minutes. Raise Runner__JobTimeoutSeconds if it needs longer`]:[]),...(task.exists?[`Uses the existing application ${task.application}`]:[])];
    return element('div',{className:'import-task'},element('label',{className:'check'},box,' ',element('strong',{textContent:task.name}),task.enabled?'':' · disabled in Task Scheduler'),element('small',{textContent:task.program}),
      ...(task.problem?[element('small',{className:'missed',textContent:task.problem+'.'})]:[...task.timetables.map(x=>element('small',{textContent:'◷ '+x.text})),...notes.map(x=>element('small',{textContent:'· '+x+'.'}))]),task.result);
  }));
  $('import-run').disabled=!ready;$('import-found').hidden=false;
});
$('import-run').onclick=attempt(async()=>{
  const chosen=imported.filter(x=>x.box.checked&&!x.done);if(!chosen.length)throw Error('Tick at least one task.');
  $('import-run').disabled=true;let done=0;
  try{for(const task of chosen){
    try{
      if(!task.exists){await api('/applications/'+encodeURIComponent(task.application),'PUT',{revision:0,definition:task.definition});task.exists=true;}
      while(task.timetables.length){
        const {cron,intervalSeconds,timeZoneId,misfirePolicy,rule}=task.timetables[0];
        await api('/schedules','POST',{type:'runner.process',name:task.name.slice(0,120),payload:{application:task.application,timeoutSeconds:task.timeoutSeconds},cron,intervalSeconds,misfirePolicy,rule:rule?JSON.parse(rule):null,overlapPolicy:task.overlapPolicy,maxAttempts:task.maxAttempts,
          timeZoneId:timeZoneId==='UTC'?'UTC':$('import-zone').value,watchUnusual:true,enabled:!$('import-paused').checked});
        task.timetables.shift(); // What was saved is not repeated when the rest is tried again.
      }
      task.done=true;done++;task.box.checked=false;task.box.disabled=true;task.result.textContent='✓ Imported as '+task.application;task.result.className='';
    }catch(error){task.result.textContent=error.message;task.result.className='missed';}
  }}finally{$('import-run').disabled=false;}
  await loadResources();await refresh();
  say(`${done} of ${chosen.length} tasks imported.${$('import-paused').checked?' Their schedules are paused: disable the task in Task Scheduler, then press Resume under Schedules.':''}`,done<chosen.length);
});
$('application-change').onclick=attempt(()=>{pickerReturn='form';return browse(setup.file.replace(/[\\/][^\\/]*$/,'')||'/');});
$('picker-go').onclick=attempt(()=>browse($('picker-path').value.trim()));
$('picker-path').onkeydown=e=>{if(e.key==='Enter'){e.preventDefault();$('picker-go').click();}};
$('picker-back').onclick=()=>view(pickerReturn==='trial'?'form':pickerReturn);$('application-cancel').onclick=attempt(overview);
$('picker-list').onclick=attempt(e=>{const b=e.target.closest('button');if(!b)return;
  if('folder' in b.dataset)return browse(b.dataset.folder);
  if(pickerReturn==='trial'){if(b.dataset.program===setup.file)throw Error('This is the installed version. Choose the program in the folder of the new version.');setup.trial=b.dataset.program;$('trial-sure').checked=false;drawTrial();return view('form');}
  return pickerReturn==='form'?edit(b.dataset.program,$('application-name').value,editing(),setup.revision):edit(b.dataset.program);});
$('application-search').oninput=drawSettings;$('application-settings').onchange=e=>{setup.settings.set(e.target.value,e.target.checked);drawCheck();};
$('application-extra-add').onclick=attempt(()=>{const name=$('application-extra').value.trim();if(!/^[A-Za-z0-9_][A-Za-z0-9_.\-]*(:[A-Za-z0-9_][A-Za-z0-9_.\-]*)*(:\*)?$/.test(name))throw Error('Write the setting as Section:Name.');setup.settings.set(name,true);$('application-extra').value='';$('application-search').value='';drawSettings();});
$('application-extra').onkeydown=e=>{if(e.key==='Enter'){e.preventDefault();$('application-extra-add').click();}};
$('application-list').onclick=attempt(async e=>{const b=e.target.closest('[data-application]');if(!b)return;const a=applications.find(x=>x.name===b.dataset.application);
  if('trials' in b.dataset)return compare(a);
  if(!('remove' in b.dataset))return edit(a.definition.fileName,a.name,a.definition,a.revision);
  if(!confirm(`Remove ${a.name} from Runner? The program itself stays on the server.`))return;
  await api('/applications/'+encodeURIComponent(a.name),'DELETE');await loadResources();await overview();});
$('application-form').onsubmit=attempt(async()=>{const name=$('application-name').value;
  await api('/applications/'+encodeURIComponent(name),'PUT',{revision:setup.revision,definition:editing()});
  await loadResources(name);$('application-dialog').close();status(`${name} is ready. Fill in its parameters and run it.`);});

// ---- A failed run of an application: start it again with the version that worked before ----
document.addEventListener('runner:job-detail',async e=>{
  const job=e.detail;if(job.type!=='runner.process'||job.state!=='DeadLetter')return;
  const kept=await api(`/jobs/${job.id}/previous-version`).catch(()=>null);if(!kept?.available||!$('job-detail').open||!$('job-detail-content').textContent.includes(job.id))return;
  const start=element('button',{type:'button',id:'run-previous',textContent:'Run again with the last working version'});
  start.onclick=()=>act(async()=>{await api(`/jobs/${job.id}/previous-version`,'POST');$('job-detail').close();},'The run starts again with the last working version.');
  $('job-extra').replaceChildren(element('p',{textContent:`Runner still has ${kept.version?'version '+kept.version:'an earlier version'}, which last worked ${new Date(kept.workedUtc).toLocaleString()}.`}),start);$('job-extra').hidden=false;applyPermissions();
});

// Without the dates the fields still work, as fixed values.
const loadResources=select=>Promise.all([api('/resources'),loadRunDates().catch(()=>{})]).then(([r])=>{
  const current=select||$('process-application').value;resources=r;connectionOptions();
  $('process-application').innerHTML=r.applications.map(a=>`<option>${esc(a.name)}</option>`).join('');
  if(r.applications.some(a=>a.name===current))$('process-application').value=current;
  $('process-submit').disabled=$('process-schedule').disabled=!r.applications.length;$('process-empty').hidden=r.applications.length>0;
  if(select||!$('process-parameters').childElementCount||current!==$('process-application').value)selectApplication();
  $('resource-status').textContent=`${r.connections.length} database connections · ${r.applications.length} applications.`;applyPermissions();
});
loadResources().catch(e=>status(e.message,true));
document.addEventListener('runner:setup-changed',()=>loadResources().catch(()=>{}));
api('/session').then(s=>{$('application-setup').hidden=!s.roles.includes('Admin');}).catch(()=>{});
})();
