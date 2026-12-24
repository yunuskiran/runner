let sessionRoles = null;
const $ = id => document.getElementById(id);
let page = 0, refreshing = false, refreshAgain = false, alertPage = 0, packagesEnabled = false, packagePage = 0, versionPage = 0, selectedPackage = null, selectedPackageVersion = null, packageFiles = [], packageChannels = [], renderedPolicyKey = null;
const esc = v => String(v ?? '').replace(/[&<>"']/g, x => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[x]));
async function api(path, method='GET', body) {
  const r = await fetch('/api'+path, {method, headers:{'Content-Type':'application/json','X-Runner-Request':'1'}, body:body === undefined ? undefined : JSON.stringify(body)});
  if (r.status === 401) {location.href='/login'; throw Error('Session expired');}
  if (!r.ok) {
    let detail; try { detail = await r.json(); } catch { detail = {}; }
    const diagnostics = detail.diagnostics?.map(d => `${d.id} (${d.line}:${d.column}): ${d.message}`).join('\n');
    throw Error(diagnostics || detail.error || `Request failed (${r.status}). Check input or server logs.`);
  }
  return r.status === 204 || r.status === 202 ? null : r.json();
}
function status(message, error=false) { $('status').textContent=message; $('status').className='notice'+(error?' error':''); }
async function refresh() {
  // A change made while a refresh is running (a new filter) must not be lost: refresh once more afterwards.
  if(refreshing) {refreshAgain=true;return;} refreshing=true;
  try {
    const [stats,jobs,schedules,maintenance] = await Promise.all([api('/stats'),api(`/jobs?${new URLSearchParams({page,...jobFilter()})}`),api('/schedules'),api('/maintenance')]);
    knownSchedules=schedules;fillSchedules();showMaintenance(maintenance);
    $('overview').innerHTML=['Pending','Running','Succeeded','DeadLetter','Cancelled'].map(s=>`<article><span>${s==='DeadLetter'?'Dead letter':s}</span><strong>${stats.find(x=>x.state===s)?.count??0}</strong><small>${s==='Running'?'Leased to a worker':s==='DeadLetter'?'Needs attention':'In retained history'}</small></article>`).join('');
    $('rows').innerHTML=jobs.length?jobs.map(j=>`<tr><td><strong>${esc(j.type)}</strong><small>${esc(j.id)}</small></td><td><span class="badge ${esc(j.state.toLowerCase())}">${esc(j.state)}</span>${j.cancellationRequested?'<small>Cancellation requested</small>':''}${j.errorCode?`<small>${esc(j.errorCode)}</small>`:''}</td><td>${j.attempts} <span class="muted">/ ${j.maxAttempts}</span></td><td>${esc(new Date(j.createdUtc).toLocaleString())}</td><td>${['Pending','Running','Blocked'].includes(j.state)?`<button class="text" data-action="cancel" data-id="${j.id}">Cancel</button>`:['DeadLetter','Cancelled'].includes(j.state)?`<button class="text" data-action="retry" data-id="${j.id}">Retry</button>`:'—'}<button class="text" data-action="details" data-id="${j.id}">Details</button></td></tr>`).join(''):`<tr><td colspan="5" class="empty">${Object.keys(jobFilter()).length?'No jobs match these filters.':'No jobs here yet. Dispatch one to get started.'}</td></tr>`;
    $('page').textContent=`Page ${page+1}`; $('prev').disabled=page===0; $('next').disabled=jobs.length<50;$('jobs-retry').disabled=!['DeadLetter','Cancelled'].includes($('filter').value);
    $('resource-names').replaceChildren(...[...new Set(schedules.map(s=>s.resource).filter(Boolean))].sort().map(x=>new Option(x,x)));
    $('schedule-list').innerHTML=schedules.length?schedules.map(s=>`<div class="schedule-item"><strong>${esc(s.name||s.type)}${s.name?`<small>${esc(s.type)}</small>`:''}</strong><span>${esc(timetableText(s))}${s.enabled?' · next '+esc(new Date(s.nextUtc).toLocaleString()):noTimetable(s)?'':' · paused'}${s.readyBy?' · result needed by '+esc(s.readyBy):''}${s.resource?' · one at a time: '+esc(s.resource):''}${s.deadlineSeconds?' · alert after '+s.deadlineSeconds/60+' min':''} · ${s.maxAttempts===1?'no retry':s.maxAttempts+' attempts'}${s.overlapPolicy==='Allow'?'':s.overlapPolicy==='Wait'?' · waits for the previous run':' · never twice at once'}${s.holidayCalendar?' · not on '+esc(s.holidayCalendar)+' days off':''}${s.watchUnusual?' · warns about unusual runs':''}${s.onSuccessId?` · then starts ${esc(scheduleName(s.onSuccessId))}`:''}${s.onFailureId?` · after a failure starts ${esc(scheduleName(s.onFailureId))}`:''}</span><div><button class="text" data-schedule="${s.id}" data-schedule-action="open">Open</button><button class="text" data-schedule="${s.id}" data-schedule-action="run">Run now</button>${noTimetable(s)?'':`<button class="text" data-schedule="${s.id}" data-schedule-action="${s.enabled?'pause':'resume'}">${s.enabled?'Pause':'Resume'}</button>`}<button class="text" data-schedule="${s.id}" data-schedule-action="delete">Delete</button></div></div>`).join(''):'<p>No recurring schedules.</p>';
    for(const hook of moduleRefreshHooks) await hook();
    await refreshOperations();
    if(packagesEnabled) await refreshPackages();
    await refreshPlatform();
    applyPermissions();
    $('updated').textContent='Updated '+new Date().toLocaleTimeString();
    if($('status').textContent.startsWith('Connecting'))status('Control plane connected · persistent job storage');
  } catch(e) {status(e.message,true);} finally {refreshing=false;}
  if(refreshAgain) {refreshAgain=false;await refresh();}
}
async function act(fn, message) {try{await fn();status(message);await refresh();}catch(e){status(e.message,true);}}
$('dispatch').onsubmit=e=>{e.preventDefault();act(()=>api('/jobs','POST',{type:$('handler').value,payload:JSON.parse($('payload').value),maxAttempts:Number($('attempts').value),delaySeconds:Number($('delay').value),idempotencyKey:$('key').value||null,queue:$('job-queue').value,priority:Number($('job-priority').value),resource:$('job-resource').value.trim()||null}),'Job accepted.');};
$('schedule').onsubmit=e=>{e.preventDefault();act(()=>api('/schedules','POST',{type:$('handler').value,payload:JSON.parse($('payload').value),intervalSeconds:Number($('interval').value),cron:$('cron-expression').value||null,timeZoneId:$('cron-timezone').value,misfirePolicy:$('cron-misfire').value,name:$('schedule-name').value||null,deadlineSeconds:minutes('schedule-deadline'),maxAttempts:Number($('schedule-attempts').value),watchUnusual:$('schedule-unusual').checked,rule:scheduleRule.read(),overlapPolicy:$('schedule-overlap').value,holidayCalendar:$('schedule-calendar').value||null,...followUps('schedule')}),'Schedule created.');};
async function openJob(id) {$('detail-title').textContent='Job details';const [job,attempts,why]=await Promise.all([api(`/jobs/${id}`),api(`/jobs/${id}/attempts`),api(`/jobs/${id}/why`).catch(()=>null)]);showWhy(why);$('job-solution').value='';showHistory(id,why?.history);$('job-detail-content').textContent=JSON.stringify({...job,result:job.resultJson ? JSON.parse(job.resultJson) : null,attempts},null,2);$('job-detail').showModal();followLog(job);document.dispatchEvent(new CustomEvent('runner:job-detail',{detail:job}));}
$('rows').onclick=e=>{const b=e.target.closest('[data-action]');if(!b)return;
  if(b.dataset.action==='details') act(()=>openJob(b.dataset.id),'Job details loaded.');
  else act(()=>api(`/jobs/${b.dataset.id}/${b.dataset.action}`,'POST'),'Operation accepted.');
};
$('schedule-list').onclick=e=>{const b=e.target.closest('[data-schedule]');if(!b)return;const id=b.dataset.schedule,action=b.dataset.scheduleAction;
  if(action==='open')act(()=>openSchedule(id),'Schedule loaded.');
  else if(action==='run')act(()=>api(`/schedules/${id}/run`,'POST'),'Job queued. The regular timetable is unchanged.');
  else if(action==='delete'){if(confirm('Delete this schedule and its run history?'))act(()=>api(`/schedules/${id}`,'DELETE'),'Schedule deleted.');}
  else act(()=>api(`/schedules/${id}/enabled`,'POST',{enabled:action==='resume'}),action==='resume'?'Schedule resumed.':'Schedule paused.');};
// ---- Calendar rules (every few days or weeks, working day of the month), shared with the modules' screens ----
const weekdayNames=['Sunday','Monday','Tuesday','Wednesday','Thursday','Friday','Saturday'];
const workdayText=n=>n===-1?'last':n<0?`${-n}. to last`:n===1?'first':`${n}.`;
function ruleText(rule) {
  return rule.every==='workday'?`On the ${workdayText(rule.count)} working day of the month at ${rule.time}`
    :rule.every==='week'?`${rule.count===1?'Every week':`Every ${rule.count} weeks`} on ${(rule.days||[]).map(x=>weekdayNames[x]).join(', ')} at ${rule.time}, counted from ${rule.from}`
    :`${rule.count===1?'Every day':`Every ${rule.count} days`} at ${rule.time}, counted from ${rule.from}`;
}
// A schedule that only a file, another schedule or a person starts: paused, with the longest interval that is possible.
const yearly=31536000,noTimetable=s=>!s.enabled&&!s.cron&&!s.rule&&s.intervalSeconds===yearly;
const timetableText=s=>noTimetable(s)?'No timetable · started by a file, another schedule or by hand':s.rule?ruleText(JSON.parse(s.rule))+' · '+s.timeZoneId:s.cron?s.cron+' · '+s.timeZoneId:'Every '+s.intervalSeconds+'s';
/** Draws the fields into box. kind() may fix the kind from outside; otherwise a selector is shown. */
function ruleFields(box,fixed) {
  const today=()=>{const d=new Date();return new Date(d-d.getTimezoneOffset()*60000).toISOString().slice(0,10);};
  const nth=[1,2,3,4,5,6,7,8,9,10,-1,-2,-3];
  box.innerHTML=`<label ${fixed?'hidden':''}>Calendar rule<select data-rule="every"><option value="">None · use cron or the interval</option><option value="day">Every few days</option><option value="week">Every few weeks</option><option value="workday">Working day of the month</option></select></label>
    <label data-for="day week"><span data-rule-unit>Days between runs</span><input data-rule="count" type="number" min="1" max="366" value="2"></label>
    <label data-for="workday">Working day<select data-rule="nth">${nth.map(n=>`<option value="${n}">${workdayText(n)}</option>`).join('')}</select></label>
    <label data-for="day week workday">Time<input data-rule="time" type="time" value="09:00"></label>
    <label data-for="day week">Counted from<input data-rule="from" type="date"></label>
    <div data-for="week" class="rule-days">${[1,2,3,4,5,6,0].map(d=>`<label class="check"><input type="checkbox" value="${d}"> ${weekdayNames[d]}</label>`).join('')}</div>`;
  const field=name=>box.querySelector(`[data-rule="${name}"]`),kind=()=>field('every').value;
  const show=()=>{for(const x of box.querySelectorAll('[data-for]'))x.hidden=!x.dataset.for.split(' ').includes(kind());box.querySelector('[data-rule-unit]').textContent=kind()==="week"?"Weeks between runs":"Days between runs";};
  field('every').onchange=show;field('from').value=today();field('nth').value='-1';show();
  return {
    kind(value){field('every').value=value;show();},
    read(){
      if(!kind())return null;
      if(!field('time').value)throw Error('Choose a time.');
      if(kind()==='workday')return {every:'workday',count:Number(field('nth').value),time:field('time').value};
      if(!field('from').value)throw Error('Choose the first day.');
      const count=Number(field('count').value),days=[...box.querySelectorAll('.rule-days input:checked')].map(x=>Number(x.value)).sort();
      if(!Number.isInteger(count)||count<1)throw Error('Enter a whole number of days or weeks.');
      if(kind()==='week'&&!days.length)throw Error('Tick at least one day of the week.');
      return {every:kind(),count,time:field('time').value,from:field('from').value,...(kind()==='week'?{days}:{})};
    },
    write(json){
      const rule=json?JSON.parse(json):{every:''};field('every').value=rule.every;field('time').value=rule.time||'09:00';field('from').value=rule.from||today();
      if(rule.every==='workday'){if(![...field('nth').options].some(x=>Number(x.value)===rule.count))field('nth').add(new Option(workdayText(rule.count),rule.count));field('nth').value=rule.count;}
      else field('count').value=rule.count||2;
      for(const x of box.querySelectorAll('.rule-days input'))x.checked=(rule.days||[]).includes(Number(x.value));
      show();
    }
  };
}
const scheduleRule=ruleFields($('schedule-rule')),editRule=ruleFields($('edit-rule'));
let holidayCalendars=[];
async function loadCalendars() {
  holidayCalendars=await api('/calendars');
  for(const select of document.querySelectorAll('select[data-calendars]')){const value=select.value;select.replaceChildren(new Option('None',''),...holidayCalendars.map(x=>new Option(x.name,x.name)));if(holidayCalendars.some(x=>x.name===value))select.value=value;}
}
loadCalendars().catch(e=>status(e.message,true));
// ---- Follow-up schedules and maintenance ----
let knownSchedules=[];
const scheduleName=id=>{const s=knownSchedules.find(x=>x.id===id);return s?s.name||s.type:'a schedule';};
function fillSchedules() {
  for(const select of document.querySelectorAll('select[data-schedules]')){
    if(select===document.activeElement)continue;const value=select.value;
    select.replaceChildren(new Option('Nothing',''),...knownSchedules.map(x=>new Option(x.name||x.type,x.id)));if(knownSchedules.some(x=>x.id===value))select.value=value;
  }
}
const followUps=form=>({onSuccessId:$(form+'-success').value||null,onFailureId:$(form+'-failure').value||null,readyBy:$(form+'-ready').value||null,resource:$(form+'-resource').value.trim()||null});
function showMaintenance(windows) {
  const time=x=>new Date(x).toLocaleString(),active=windows.find(x=>x.active);
  $('maintenance-now').hidden=!active;if(active)$('maintenance-now').textContent=`Maintenance until ${time(active.toUtc)}${active.note?` (${active.note})`:''}: running jobs finish, nothing new starts.`;
  $('maintenance-list').innerHTML=windows.map(x=>`<div class="package-item"><div><strong>${esc(time(x.fromUtc))} – ${esc(time(x.toUtc))}</strong><small>${x.active?'In progress':'Planned'}${x.note?' · '+esc(x.note):''}</small></div><div><button class="text" type="button" data-maintenance="${x.id}">${x.active?'End now':'Remove'}</button></div></div>`).join('');
}
$('maintenance-form').onsubmit=e=>{e.preventDefault();const time=id=>$(id).value?new Date($(id).value).toISOString():null;
  act(async()=>{await api('/maintenance','POST',{from:time('maintenance-from'),to:time('maintenance-to'),note:$('maintenance-note').value||null});e.target.reset();},'Maintenance is planned.');};
$('maintenance-list').onclick=e=>{const b=e.target.closest('[data-maintenance]');if(b)act(()=>api('/maintenance/'+b.dataset.maintenance,'DELETE'),'Maintenance has ended or was removed.');};
const minutes=id=>$(id).value===''?null:Math.round(Number($(id).value)*60);
// ---- Schedule details: edit form, next occurrences and run history ----
let openedSchedule=null,runPage=0;
const changedTitle=x=>`What changed since the last success (${new Date(x.sinceUtc).toLocaleString()})`;
const dayText=x=>new Date(x+'T00:00').toLocaleDateString();
const measured=m=>Object.entries(m).filter(([name,value])=>name!=='duration'&&(value||name==='sqlCommands')).map(([name,value])=>`${value.toLocaleString()} ${{logLines:'log lines',sqlCommands:'SQL',httpRequests:'HTTP'}[name]||name}`).join(' · ');
$('schedule-runs').onclick=e=>{const b=e.target.closest('[data-normal]');if(b)act(async()=>{await api(`/schedules/${openedSchedule.id}/runs/${b.dataset.normal}/normal`,'POST');await loadRuns();},'Noted. Similar runs no longer raise a warning.');};
async function loadRuns() {
  const {schedule,upcoming,runs,learnedRuns,neededRuns,waitingFor,daysWaiting,expectedUtc}=await api(`/schedules/${openedSchedule.id}?page=${runPage}`);
  $('edit-expected').hidden=!expectedUtc;$('edit-expected').textContent=expectedUtc?`The result is expected at ${new Date(expectedUtc).toLocaleString()}.`:'';
  $('schedule-upcoming').textContent=waitingFor?'The next run is due and starts when the previous one ends.':noTimetable(schedule)?timetableText(schedule)+'.':schedule.enabled?'Next: '+upcoming.map(x=>new Date(x).toLocaleString()).join(' · '):'Paused. No upcoming runs.';
  $('edit-learning').textContent=!schedule.watchUnusual?'Runner learns how long successful runs take and how much they do, then warns when one differs. No rules are needed.'
    :learnedRuns<neededRuns?`Learning: ${learnedRuns} of ${neededRuns} runs seen. No warnings yet.`:`Compared with the last ${learnedRuns} usual runs. Switch this off and on to learn again after the work has changed.`;
  $('days-waiting').hidden=!daysWaiting;$('days-waiting').firstElementChild.textContent=`${daysWaiting} ${daysWaiting===1?'day is':'days are'} still to run.`;
  $('schedule-runs').innerHTML=runs.map(r=>`<tr><td>${esc(new Date(r.dueUtc).toLocaleString())}${r.cause==='file'?`<small>File ${esc(r.file)}</small>`:r.cause==='after'?`<small>After ${esc(r.after||'a deleted schedule')}${r.file?' · file '+esc(r.file):''}</small>`:r.day?`<small>For ${esc(dayText(r.day))}</small>`:r.manual?'<small>Run now</small>':''}</td><td><span class="badge ${esc(r.outcome.toLowerCase())}">${esc({NotStarted:'Not started',Expired:'Job removed by retention',Skipped:'Left out: the previous run had not finished',Waiting:'Waiting for its turn'}[r.outcome]||r.outcome)}</span>${r.missed?'<small class="missed">Missed its deadline</small>':''}${r.errorCode?`<small>${esc(r.errorCode)}</small>`:''}${r.changes?`<small>${esc(changedTitle(r.changes))}:</small>${(r.changes.items.length?r.changes.items:['Nothing that Runner can see']).map(x=>`<small class="missed">${esc(x)}</small>`).join('')}`:''}${(r.unusual||[]).map(x=>`<small class="${r.accepted?'':'missed'}">${esc(x)}</small>`).join('')}${r.unusual?(r.accepted?'<small>Accepted as normal</small>':`<button class="text" type="button" data-normal="${r.jobId}">This was normal</button>`):''}</td><td>${r.finishedUtc?esc(new Date(r.finishedUtc).toLocaleString()):'—'}</td><td>${r.durationMilliseconds==null?'—':Math.round(r.durationMilliseconds)+' ms'}${r.measures?`<small>${esc(measured(r.measures))}</small>`:''}</td></tr>`).join('')||'<tr><td colspan="4" class="empty">No runs recorded yet.</td></tr>';
  $('runs-page').textContent=`Page ${runPage+1}`;$('runs-prev').disabled=runPage===0;$('runs-next').disabled=runs.length<20;
  return schedule;
}
async function openSchedule(id) {
  openedSchedule={id};runPage=0;const s=openedSchedule=await loadRuns();
  $('schedule-detail-title').textContent=s.name||s.type;$('schedule-edit-status').textContent='';
  $('edit-name').value=s.name??'';$('edit-deadline').value=s.deadlineSeconds?s.deadlineSeconds/60:'';$('edit-cron').value=s.cron??'';$('edit-interval').value=s.intervalSeconds;
  $('edit-timezone').value=s.timeZoneId;$('edit-misfire').value=s.misfirePolicy;$('edit-attempts').value=s.maxAttempts;$('edit-unusual').checked=s.watchUnusual;$('edit-payload').value=JSON.stringify(JSON.parse(s.payload),null,2);
  editRule.write(s.rule);$('edit-overlap').value=s.overlapPolicy;await loadCalendars();$('edit-calendar').value=s.holidayCalendar??'';
  fillSchedules();$('edit-success').value=s.onSuccessId??'';$('edit-failure').value=s.onFailureId??'';$('edit-ready').value=s.readyBy??'';$('edit-resource').value=s.resource??'';
  // A module may draw fields for its job type in #edit-fields and keep the JSON box up to date.
  $('edit-fields').hidden=true;$('edit-fields').replaceChildren();$('edit-fields').oninput=null;$('edit-payload').closest('label').hidden=false;
  document.dispatchEvent(new CustomEvent('runner:schedule-detail',{detail:{schedule:s,box:$('edit-fields'),json:$('edit-payload')}}));
  $('days').open=false;$('days-list').replaceChildren();$('days-start').hidden=true;
  if(!$('schedule-detail').open)$('schedule-detail').showModal();
}
// ---- A range of days again: show the runs first, then start exactly those ----
let shownDays=null;
const daysChanged=()=>{shownDays=null;$('days-start').hidden=true;$('days-list').replaceChildren();};
for(const id of ['days-from','days-to','days-every'])$(id).oninput=daysChanged;
const listDays=lines=>$('days-list').replaceChildren(...lines.map(x=>Object.assign(document.createElement('li'),{textContent:x})));
$('days-show').onclick=async()=>{daysChanged();
  try {
    const range={from:$('days-from').value,to:$('days-to').value,every:$('days-every').checked};if(!range.from||!range.to)throw Error('Choose the first and the last day.');
    const days=await api(`/schedules/${openedSchedule.id}/days?`+new URLSearchParams(range));
    listDays(days.map(x=>`${dayText(x.day)}: ${x.values.map(v=>`${v.path.replace(/^(settings|parameters)\./,'').replace(/^arguments\.(\d+)$/,'Argument $1')} = ${v.value}`).join(', ')}`));
    shownDays=range;$('days-start').textContent=days.length===1?'Start this run':`Start these ${days.length} runs`;$('days-start').hidden=false;
  } catch(error){listDays([error.message]);}
};
$('days-start').onclick=async()=>{const range=shownDays;if(!range)return;daysChanged();
  try{const {days}=await api(`/schedules/${openedSchedule.id}/days`,'POST',range);runPage=0;await loadRuns();listDays([`${days} ${days===1?'run was':'runs were'} requested. The results appear below.`]);}catch(error){listDays([error.message]);}};
$('days-stop').onclick=async()=>{try{await api(`/schedules/${openedSchedule.id}/days`,'DELETE');await loadRuns();}catch(error){listDays([error.message]);}};
$('schedule-edit').onsubmit=async e=>{e.preventDefault();const box=$('schedule-edit-status');
  try {
    const s=openedSchedule;
    await api(`/schedules/${s.id}`,'PUT',{revision:s.revision,name:$('edit-name').value||null,payload:JSON.parse($('edit-payload').value),cron:$('edit-cron').value||null,
      intervalSeconds:Number($('edit-interval').value),timeZoneId:$('edit-timezone').value,misfirePolicy:$('edit-misfire').value,deadlineSeconds:minutes('edit-deadline'),maxAttempts:Number($('edit-attempts').value),watchUnusual:$('edit-unusual').checked,rule:editRule.read(),overlapPolicy:$('edit-overlap').value,holidayCalendar:$('edit-calendar').value||null,...followUps('edit')});
    await openSchedule(s.id);box.textContent='Saved.';box.className='';await refresh();
  } catch(error){box.textContent=error.message;box.className='missed';}
};
$('close-schedule').onclick=()=>$('schedule-detail').close();
$('runs-prev').onclick=()=>{runPage=Math.max(0,runPage-1);act(loadRuns,'Run history loaded.');};
$('runs-next').onclick=()=>{runPage++;act(loadRuns,'Run history loaded.');};
// ---- Job filters and bulk retry: both use the same filter ----
function jobFilter() {
  const f={state:$('filter').value,type:$('filter-type').value.trim(),queue:$('filter-queue').value.trim(),errorCode:$('filter-error').value.trim()};
  for(const [key,id] of [['from','filter-from'],['to','filter-to']])if($(id).value)f[key]=new Date($(id).value).toISOString();
  return Object.fromEntries(Object.entries(f).filter(([,v])=>v));
}
$('job-filters').onchange=()=>{page=0;refresh();};
$('filter-clear').onclick=()=>{$('filter').value='';for(const input of $('job-filters').querySelectorAll('input'))input.value='';page=0;refresh();};
$('jobs-retry').onclick=async()=>{const filter=jobFilter();
  const described=Object.entries(filter).map(([k,v])=>`${k}: ${v}`).join('\n');
  if(!confirm(`Retry every job that matches this filter, on all pages (up to 1000 at a time)?\n\n${described}`))return;
  try{const r=await api('/jobs/bulk-retry','POST',filter);await refresh();
    status(`${r.processed} jobs queued again.${r.remaining?` ${r.remaining} still match; retry again when there is capacity.`:''}${r.queueDeliveries?` ${r.queueDeliveries} queue deliveries were left out; requeue them on the Queues screen.`:''}`);
  }catch(e){status(e.message,true);}};
$('filter').onchange=()=>{page=0;refresh();}; $('prev').onclick=()=>{page=Math.max(0,page-1);refresh();}; $('next').onclick=()=>{page++;refresh();};
$('logout').onclick=()=>act(async()=>{await api('/logout','POST');location.href='/login';},'Signed out.');
api('/handlers').then(h=>{$('handler').innerHTML=h.map(x=>`<option>${esc(x)}</option>`).join('');if(h.includes('sample.echo'))$('handler').value='sample.echo';return refresh();}).catch(e=>status(e.message,true));
setInterval(()=>{if(!document.hidden)refresh();},15000);

$('close-detail').onclick=()=>$('job-detail').close();
// The job log as readable lines. While the job runs, new entries are read every two seconds until the dialog closes.
let logRun=0;
async function followLog(job) {
  const run=++logRun,box=$('job-log'),current=()=>run===logRun&&$('job-detail').open;let page=0,done='';
  $('job-log-box').hidden=false;box.textContent='Loading…';
  try {
    for(let state=job.state;;) {
      const rows=await api(`/jobs/${job.id}/logs?page=${page}`);if(!current())return;
      const text=rows.map(x=>`${new Date(x.timestampUtc).toLocaleTimeString()} ${x.level==='Information'?'':x.level.toUpperCase()+' '}${x.message}\n`).join('');
      const atEnd=box.scrollTop+box.clientHeight>=box.scrollHeight-30;
      box.textContent=done+text||'No log entries.';if(atEnd)box.scrollTop=box.scrollHeight;
      if(rows.length===100){done+=text;page++;continue;}
      if(state!=='Running'&&state!=='Pending')return;
      await new Promise(next=>setTimeout(next,2000));if(!current())return;
      state=(await api(`/jobs/${job.id}`)).state;if(!current())return;
    }
  } catch(e) { if(current())box.textContent+=`\nThe log could not be read: ${e.message}`; }
}
// Modules add job-specific controls to #job-extra on 'runner:job-detail'; the box is emptied when the dialog closes.
$('job-detail').addEventListener('close',()=>{logRun++;$('job-log-box').hidden=true;$('job-why').hidden=true;$('job-history').hidden=true;$('job-extra').hidden=true;$('job-extra').replaceChildren();});
$('job-history').onsubmit=e=>{e.preventDefault();const id=$('job-history').dataset.job;act(async()=>{await api(`/jobs/${id}/solution`,'POST',{text:$('job-solution').value});$('job-solution').value='';showHistory(id,(await api(`/jobs/${id}/why`)).history);},'Note saved.');};
function showHistory(id,history){const box=$('job-history'),note=$('job-history-solution');box.hidden=!history;if(!history)return;box.dataset.job=id;$('job-history-text').textContent=history.text+'.';
  note.hidden=!history.solution;note.textContent=history.solution?`What helped: ${history.solution} (${history.solvedBy}, ${new Date(history.solvedUtc).toLocaleString()})`:'';}
// "Why isn't it running?" banner: text only (never innerHTML); extra blockers listed under the first.
function showWhy(why){if(!why){$('job-why').hidden=true;return;}const box=$('job-why'),category={finished:'finished',running:'running',lease_expired:'running',ready:'waiting',not_due:'waiting',waiting_for_dependency:'waiting'}[why.code]||'blocked';
  box.className='why why-'+category;$('job-why-message').textContent=why.message;const list=$('job-why-blockers');list.replaceChildren();
  if(why.blockers.length>1)for(const blocker of why.blockers.slice(1)){const li=document.createElement('li');li.textContent=blocker.message;list.append(li);}
  const changes=$('job-changes');changes.hidden=!why.changes;
  if(why.changes){const items=why.changes.items;changes.querySelector('strong').textContent=changedTitle(why.changes);
    changes.querySelector('ul').replaceChildren(...(items.length?items:['Nothing that Runner can see. Look at the data and the systems the job uses.']).map(x=>Object.assign(document.createElement('li'),{textContent:x})));}
  box.hidden=false;}

async function refreshOperations() {
  const [report,alerts]=await Promise.all([api('/reports/summary?hours=24'),api(`/alerts?page=${alertPage}`)]);
  $('report-rows').innerHTML=report.length?report.map(r=>`<tr><td>${esc(r.jobType)}</td><td>${esc(r.outcome)}</td><td>${r.count}</td><td>${Math.round(r.averageDurationMs)} ms</td></tr>`).join(''):'<tr><td colspan="4" class="empty">Reports appear as jobs execute.</td></tr>';
  $('alert-list').innerHTML=alerts.length?alerts.map(a=>`<div class="alert-item"><div><strong>${esc(a.schedule||a.jobType)}</strong><small>${esc({unusual_run:'Succeeded, but the run was unusual',will_be_late:'The result will probably be late',ran_previous_version:'The new version failed; the last working one did the work'}[a.errorCode]||a.errorCode)} · ${esc(new Date(a.createdUtc).toLocaleString())}</small>${a.detail?`<small>${esc(a.detail)}</small>`:''}<small>${esc(a.deliveryState)} · ${a.deliveryAttempts} delivery attempts${a.acknowledged?' · Acknowledged':''}</small></div><div>${a.acknowledged?'':`<button class="text" data-alert="${a.id}" data-alert-action="acknowledge">Acknowledge</button>`}${a.deliveryState==='Parked'?`<button class="text" data-alert="${a.id}" data-alert-action="redeliver">Retry delivery</button>`:''}</div></div>`).join(''):'<p>No alerts. Terminal failures are recorded here automatically.</p>';
  $('alerts-page').textContent=`Page ${alertPage+1}`;$('alerts-prev').disabled=alertPage===0;$('alerts-next').disabled=alerts.length<50;
}
$('alert-list').onclick=e=>{const b=e.target.closest('[data-alert]');if(b)act(()=>api(`/alerts/${b.dataset.alert}/${b.dataset.alertAction}`,'POST'),'Alert updated.');};
$('alerts-prev').onclick=()=>{alertPage=Math.max(0,alertPage-1);act(refreshOperations,'Alerts updated.');};
$('alerts-next').onclick=()=>{alertPage++;act(refreshOperations,'Alerts updated.');};
api('/resources').then(r=>{
  $('alert-status').textContent=r.webhookConfigured?'Durable alert inbox · webhook delivery configured.':'Durable alert inbox · no webhook configured; alerts remain available here.';
}).catch(e=>status(e.message,true));

async function uploadPackage(form) {
  const response=await fetch('/api/packages/install',{method:'POST',headers:{'X-Runner-Request':'1'},body:form});
  if(response.status===401){location.href='/login';throw Error('Session expired');}
  let result;try{result=await response.json();}catch{result={};}
  if(!response.ok)throw Error(result.error||([429,503].includes(response.status)?'Package install limit reached. Try again in a minute.':`Package upload failed (${response.status})`));
  return result;
}
function choosePackageFiles(files,folder) {
  packageFiles=Array.from(files).map(file=>({file,path:folder?file.webkitRelativePath.split('/').slice(1).join('/'):file.name}));
  const bytes=packageFiles.reduce((sum,x)=>sum+x.file.size,0);
  $('package-file-summary').textContent=`${packageFiles.length} files · ${(bytes/1048576).toFixed(2)} MiB selected. Limit: 512 files / 50 MiB.`;
  const dlls=packageFiles.filter(x=>x.path.toLowerCase().endsWith('.dll')&&!x.path.toLowerCase().endsWith('runner.contracts.dll'));
  $('package-entry').innerHTML=dlls.map(x=>`<option value="${esc(x.path)}">${esc(x.path)}</option>`).join('');
  $('package-install-button').disabled=!dlls.length||packageFiles.length>512||bytes>50*1048576;
}
$('package-files').onchange=e=>{$('package-folder').value='';choosePackageFiles(e.target.files,false);};
$('package-folder').onchange=e=>{$('package-files').value='';choosePackageFiles(e.target.files,true);};
$('package-install').onsubmit=e=>{e.preventDefault();act(async()=>{
  $('package-install-button').disabled=true;$('package-feedback').textContent='Uploading and validating entry point…';
  try {
    const form=new FormData();form.append('packageId',$('package-id').value);form.append('version',$('package-version').value);
    form.append('entryAssembly',$('package-entry').value);form.append('entryType',$('package-entry-type').value);
    for(const entry of packageFiles)form.append('files',entry.file,entry.path);
    const installed=await uploadPackage(form);selectedPackage=installed.packageId;selectedPackageVersion=null;$('package-selected').value='';await loadPayloadForm();versionPage=0;
    $('package-feedback').textContent=`Installed ${installed.packageId} v${installed.version}. Activate a version below to enable execution.`;
  } catch(error){$('package-feedback').textContent=error.message;throw error;}
  finally{$('package-install-button').disabled=false;}
},'Plugin package installed.');};
async function refreshPackages() {
  packageChannels=await api(`/packages?page=${packagePage}`);
  $('package-list').innerHTML=packageChannels.length?packageChannels.map(p=>`<div class="package-item"><div><strong>${esc(p.packageId)}</strong><small>${p.enabled?'Enabled':'Disabled'} · ${esc(p.executionMode)} · active ${esc(p.activeVersion||'none')} · revision ${p.revision}</small></div><div><button class="text" data-package="${esc(p.packageId)}" data-package-action="versions">Versions / rollback</button>${p.enabled?`<button class="text" data-package="${esc(p.packageId)}" data-package-action="disable">Disable</button>`:''}</div></div>`).join(''):'<p>No packages installed. Select a DLL or folder above.</p>';
  $('packages-page').textContent=`Page ${packagePage+1}`;$('packages-prev').disabled=packagePage===0;$('packages-next').disabled=packageChannels.length<50;
  if(selectedPackage){await refreshPackageVersions();}
}
async function currentChannel() {
  // Keep per-package state current even when the selected package is on another list page.
  const current=await api(`/packages/${encodeURIComponent(selectedPackage)}/channel`);
  return current;
}
async function refreshPackageVersions() {
  const versions=await api(`/packages/${encodeURIComponent(selectedPackage)}/versions?page=${versionPage}`);
  const channel=await currentChannel();
  const policyKey=`${selectedPackage}:${channel.revision}`;if(renderedPolicyKey!==policyKey){$('package-mode').value=channel.executionMode;$('package-limit').value=channel.maxConcurrency??'';renderedPolicyKey=policyKey;}
  $('package-version-panel').hidden=false;$('package-version-title').textContent=`${selectedPackage} · installed versions`;
  $('package-version-rows').innerHTML=versions.map(v=>`<tr><td><strong>${esc(v.version)}</strong>${channel.activeVersion===v.version?'<small>Active version</small>':''}</td><td>${esc(v.entryAssembly)}<small>${esc(v.entryType)} · default ${esc(v.defaultExecutionMode)}</small></td><td><small title="${esc(v.digest)}">${esc(v.digest.slice(0,16))}…</small></td><td><button class="text" data-version="${esc(v.version)}" data-version-action="select">Select</button><button class="text" data-version="${esc(v.version)}" data-version-action="activate">${channel.activeVersion===v.version?'Enable / keep active':'Activate / rollback'}</button></td></tr>`).join('');
  $('versions-page').textContent=`Page ${versionPage+1}`;$('versions-prev').disabled=versionPage===0;$('versions-next').disabled=versions.length<50;
  $('package-run').disabled=!channel.enabled||!selectedPackageVersion;$('package-schedule').disabled=$('package-run').disabled;
}
$('package-list').onclick=e=>{const b=e.target.closest('[data-package]');if(!b)return;act(async()=>{
  if(selectedPackage!==b.dataset.package){selectedPackageVersion=null;$('package-selected').value='';await loadPayloadForm();}
  selectedPackage=b.dataset.package;versionPage=0;
  if(b.dataset.packageAction==='disable') {const channel=await currentChannel();await api(`/packages/${encodeURIComponent(selectedPackage)}/activation`,'POST',{version:channel.activeVersion,enabled:false,revision:channel.revision});}
},'Package registry updated.');};
$('package-version-rows').onclick=e=>{const b=e.target.closest('[data-version]');if(!b)return;act(async()=>{
  if(b.dataset.versionAction==='select'){selectedPackageVersion=b.dataset.version;$('package-selected').value=`${selectedPackage} · v${selectedPackageVersion}`;$('package-feedback').textContent=`Active: ${selectedPackage} v${selectedPackageVersion}. New jobs can run immediately.`;}
  else{const channel=await currentChannel();await api(`/packages/${encodeURIComponent(selectedPackage)}/activation`,'POST',{version:b.dataset.version,enabled:true,revision:channel.revision});selectedPackageVersion=b.dataset.version;$('package-selected').value=`${selectedPackage} · v${selectedPackageVersion}`;$('package-feedback').textContent=`Active: ${selectedPackage} v${selectedPackageVersion}. New jobs can run immediately.`;}
  await loadPayloadForm();
},'Package selection updated.');};
// ---- Payload form drawn from the version's payloadSchema; the JSON box stays the value that is sent ----
let payloadFields=[];
const toLocalInput=iso=>{const d=new Date(iso);return isNaN(d)?'':new Date(d-d.getTimezoneOffset()*60000).toISOString().slice(0,16);};
async function loadPayloadForm() {
  const box=$('package-fields');box.replaceChildren();box.hidden=true;payloadFields=[];
  if(!selectedPackage||!selectedPackageVersion)return;
  const {payloadSchema:schema}=await api(`/packages/${encodeURIComponent(selectedPackage)}/versions/${encodeURIComponent(selectedPackageVersion)}/schema`);
  if(!schema?.properties)return;
  const required=new Set(schema.required||[]),start={};
  for(const [name,rule] of Object.entries(schema.properties)) {
    const label=document.createElement('label');label.append((rule.title||name)+(required.has(name)?' · required':''));
    const choices=rule.enum||(rule.type==='boolean'?[true,false]:null),input=document.createElement(choices?'select':'input');
    if(choices){input.append(new Option('—',''));for(const c of choices)input.append(new Option(String(c),JSON.stringify(c)));}
    else {
      input.type=rule.type==='string'?({date:'date','date-time':'datetime-local'}[rule.format]||'text'):'number';
      if(input.type==='number'){input.step=rule.type==='integer'?'1':'any';if(rule.minimum!==undefined)input.min=rule.minimum;if(rule.maximum!==undefined)input.max=rule.maximum;}
      if(rule.maxLength!==undefined&&input.type==='text')input.maxLength=rule.maxLength;
    }
    input.dataset.field=name;label.append(input);
    if(rule.description){const hint=document.createElement('small');hint.textContent=rule.description;label.append(hint);}
    box.append(label);payloadFields.push({name,rule,input,choices});
    if(rule.default!==undefined)start[name]=rule.default;
  }
  box.hidden=false;$('package-payload').value=JSON.stringify(start,null,2);fillPayloadForm();
}
function fillPayloadForm() {
  let payload;try{payload=JSON.parse($('package-payload').value);}catch{return;}
  for(const {name,rule,input,choices} of payloadFields){const v=payload?.[name];
    input.value=v===undefined||v===null?'':choices?JSON.stringify(v):rule.format==='date-time'?toLocalInput(v):v;}
}
$('package-payload').oninput=fillPayloadForm;
$('package-fields').oninput=e=>{const f=payloadFields.find(x=>x.input===e.target);if(!f)return;
  let payload;try{payload=JSON.parse($('package-payload').value)||{};}catch{payload={};}
  const v=f.input.value;
  if(v==='')delete payload[f.name];
  else payload[f.name]=f.choices?JSON.parse(v):f.rule.type!=='string'?Number(v):f.rule.format==='date-time'?new Date(v).toISOString():v;
  $('package-payload').value=JSON.stringify(payload,null,2);};
function packageJobPayload() {
  if(!selectedPackage||!selectedPackageVersion)throw Error('Select an installed version first.');
  return {packageId:selectedPackage,version:selectedPackageVersion,payload:JSON.parse($('package-payload').value)};
}
$('package-run').onclick=()=>act(()=>api('/jobs','POST',{type:'runner.plugin',payload:packageJobPayload()}),'Version-pinned plugin job queued.');
$('package-schedule').onclick=()=>act(()=>api('/schedules','POST',{type:'runner.plugin',payload:packageJobPayload(),intervalSeconds:Number($('package-interval').value)}),'Version-pinned plugin schedule created.');
$('package-history').onclick=()=>act(async()=>{
  $('detail-title').textContent='Package activation history';$('job-detail-content').textContent=JSON.stringify(await api(`/packages/${encodeURIComponent(selectedPackage)}/history`),null,2);$('job-detail').showModal();
},'Package activation history loaded.');
$('packages-refresh').onclick=()=>act(refreshPackages,'Package registry refreshed.');
$('packages-prev').onclick=()=>{packagePage=Math.max(0,packagePage-1);act(refreshPackages,'Package registry refreshed.');};
$('packages-next').onclick=()=>{packagePage++;act(refreshPackages,'Package registry refreshed.');};
$('versions-prev').onclick=()=>{versionPage=Math.max(0,versionPage-1);act(refreshPackageVersions,'Versions refreshed.');};
$('versions-next').onclick=()=>{versionPage++;act(refreshPackageVersions,'Versions refreshed.');};
api('/packages/settings').then(async settings=>{packagesEnabled=settings.enabled;$('package-workspace').hidden=!settings.enabled;
  $('package-status').textContent=settings.enabled?'Trusted packages · upload from anywhere, activate live, and keep older versions for pinned jobs.':'Package management is disabled in host configuration.';
  if(settings.enabled)await refreshPackages();
}).catch(e=>status(e.message,true));

$('package-mode-save').onclick=()=>act(async()=>{
  const desiredMode=$('package-mode').value;const channel=await currentChannel();
  await api(`/packages/${encodeURIComponent(selectedPackage)}/activation`,'POST',{version:channel.activeVersion,enabled:channel.enabled,revision:channel.revision,executionMode:desiredMode,maxConcurrency:$('package-limit').value?Number($('package-limit').value):null,setLimit:true});
},'Cluster execution policy updated.');

function applyPermissions() {
  if(!sessionRoles)return;
  const admin=sessionRoles.includes('Admin'),operator=sessionRoles.includes('Operator');
  for(const form of document.querySelectorAll('form')) {
    const needed=['package-install','register-function','flow-form','integration-form','connection-form','route-form','monitor-form','file-form'].includes(form.id)?admin:operator;
    if(!needed)for(const control of form.querySelectorAll('input,select,textarea,button'))control.disabled=true;
  }
  for(const selector of ['[data-action="cancel"]','[data-action="retry"]','[data-schedule]:not([data-schedule-action="open"])','#jobs-retry','#run-previous','[data-alert]','[data-maintenance]','#package-run','#package-schedule','#run-function'])
    if(!operator)for(const button of document.querySelectorAll(selector))button.disabled=true;
  for(const selector of ['[data-node-drain]','[data-package-action="disable"]','[data-version-action="activate"]','[data-function-action="enable"]','[data-function-action="disable"]','#package-mode-save','#package-mode','#package-limit','#audit-refresh'])
    if(!admin)for(const button of document.querySelectorAll(selector))button.disabled=true;
}
async function refreshPlatform() {
  const [nodes,workflows]=await Promise.all([api('/nodes'),api('/workflows')]);
  $('node-list').innerHTML=nodes.length?nodes.map(n=>`<div class="package-item"><div><strong>${esc(n.name)} · ${esc(n.state)}</strong><small>${esc(n.id)}</small><small>${n.activeJobs} / ${n.concurrency} slots · last seen ${esc(new Date(n.heartbeatUtc).toLocaleString())}</small><small>${esc(JSON.parse(n.capabilitiesJson).os)} / ${esc(JSON.parse(n.capabilitiesJson).architecture)}</small></div><button class="secondary" data-node-drain="${esc(n.id)}" data-enable="${!n.drainRequested}">${n.drainRequested?'Resume claims':'Drain server'}</button></div>`).join(''):'<p>No worker nodes registered. API-only hosts do not register execution capacity.</p>';
  $('workflow-list').innerHTML=workflows.length?workflows.map(w=>`<div class="schedule-item"><strong>${esc(w.name)}</strong><small>${esc(w.id)}</small><button class="text" data-workflow="${esc(w.id)}">Inspect steps</button></div>`).join(''):'<p>No workflows created yet.</p>';
}
$('nodes-refresh').onclick=()=>act(refreshPlatform,'Server inventory refreshed.');
$('node-list').onclick=e=>{const b=e.target.closest('[data-node-drain]');if(b)act(()=>api('/nodes/'+encodeURIComponent(b.dataset.nodeDrain)+'/drain','POST',{enabled:b.dataset.enable==='true',deadlineSeconds:Number($('drain-deadline').value)}),'Server drain request saved.');};
$('workflow-create').onsubmit=e=>{e.preventDefault();act(()=>api('/workflows','POST',{name:$('workflow-name').value,steps:JSON.parse($('workflow-steps').value)}),'Workflow created.');};
$('workflow-list').onclick=e=>{const b=e.target.closest('[data-workflow]');if(b)act(async()=>{$('detail-title').textContent='Workflow steps and dependencies';$('job-detail-content').textContent=JSON.stringify(await api('/workflows/'+b.dataset.workflow),null,2);$('job-detail').showModal();},'Workflow loaded.');};
$('audit-refresh').onclick=()=>act(async()=>{const entries=await api('/audit');$('audit-list').innerHTML=entries.map(a=>`<div class="package-item"><div><strong>${esc(a.actor)}</strong><small>${esc(a.method)} ${esc(a.path)} · ${a.statusCode??'Incomplete'} · ${esc(new Date(a.startedUtc).toLocaleString())}</small></div></div>`).join('')||'<p>No audit entries.</p>';},'Audit trail loaded.');
$('package-placement').onclick=()=>act(async()=>{if(!selectedPackageVersion)throw Error('Select a package version first.');$('detail-title').textContent='Plugin compatibility by server';$('job-detail-content').textContent=JSON.stringify(await api('/packages/'+encodeURIComponent(selectedPackage)+'/versions/'+encodeURIComponent(selectedPackageVersion)+'/placement'),null,2);$('job-detail').showModal();},'Compatibility report loaded.');
// Links in alert messages open the job directly.
const linkedJob=new URLSearchParams(location.search).get('job');
if(linkedJob&&/^[0-9a-f-]{36}$/i.test(linkedJob)){history.replaceState(null,'','/');act(()=>openJob(linkedJob),'Job details loaded.');}
api('/session').then(session=>{sessionRoles=session.roles;$('session-identity').textContent=`${session.name} · ${session.roles.join(', ')}`;applyPermissions();}).catch(e=>{sessionRoles=[];applyPermissions();status(e.message,true);});

// Modules (scripting, operations, flows, integration, ...) ship their own screens as /modules/{name}.js.
const moduleRefreshHooks = [];
function mountModule(id, title, html, onRefresh) {
  const link=document.createElement('a'); link.href='#'+id; link.textContent=title;
  document.querySelector('nav').appendChild(link);
  $('module-panels').insertAdjacentHTML('beforeend', html);
  if(onRefresh) moduleRefreshHooks.push(onRefresh);
  applyPermissions();
}
api('/modules').then(modules=>{for(const m of modules){const s=document.createElement('script');s.src=m.script;s.defer=true;document.body.appendChild(s);}})
  .catch(e=>status(e.message,true));
