// Operations module screen: queue named database commands and configured applications. Uses app.js helpers.
(() => {
let resources = null;
mountModule('operations', '↗ Ready to run', "<section id=\"operations\" class=\"panel\"><div class=\"section-title\"><div><h2>Ready-to-run operations</h2><p>Named resources · shared execution, logs, retry and alerting</p></div><span class=\"tag\">BUILT IN</span></div><div class=\"function-grid\">\n<form id=\"database-operation\"><h3>Database command</h3><div class=\"form-row\"><label>Provider<select id=\"db-provider\"><option>Postgres</option><option>Mssql</option></select></label><label>Connection<select id=\"db-connection\" required></select></label></div><label>SQL command<textarea id=\"db-command\" rows=\"4\" spellcheck=\"false\" required>SELECT @value AS value</textarea></label><label>JSON parameters<textarea id=\"db-parameters\" rows=\"2\">{\"value\":42}</textarea></label><div class=\"form-row\"><label>Mode<select id=\"db-mode\"><option value=\"query\">Query rows</option><option value=\"execute\">Execute</option><option value=\"scalar\">Scalar</option></select></label><label>Timeout · seconds<input id=\"db-timeout\" type=\"number\" min=\"1\" max=\"300\" value=\"30\" required></label></div><label>Max attempts · use 1 for non-idempotent writes<input id=\"db-attempts\" type=\"number\" min=\"1\" max=\"20\" value=\"1\" required></label><button id=\"db-submit\">Queue database command →</button><p>Connection strings are configured outside job payloads. SQL parameters are bound by the selected provider.</p></form>\n<form id=\"process-operation\" class=\"function-run\"><h3>Run an application</h3><label>Configured application<select id=\"process-application\" required></select></label><div id=\"process-settings\"></div><label id=\"process-arguments-label\">Additional arguments · JSON array<textarea id=\"process-arguments\" rows=\"2\" spellcheck=\"false\">[]</textarea></label><label>Timeout · seconds<input id=\"process-timeout\" type=\"number\" min=\"1\" max=\"86400\" value=\"300\" required></label><label>Max attempts<input id=\"process-attempts\" type=\"number\" min=\"1\" max=\"20\" value=\"1\" required></label><button id=\"process-submit\">Queue application run →</button><details id=\"process-timetable\"><summary>Run it on a schedule</summary><label>Schedule name<input id=\"process-schedule-name\" maxlength=\"120\" placeholder=\"Nightly report\"></label><div class=\"form-row\"><label>Cron · five fields<input id=\"process-cron\" maxlength=\"120\" value=\"0 9 * * *\"></label><label>Time zone<input id=\"process-timezone\" maxlength=\"120\"></label></div><label>Alert if not successful within · minutes, optional<input id=\"process-deadline\" type=\"number\" min=\"1\" max=\"1440\" step=\"any\" placeholder=\"No alert\"></label><button id=\"process-schedule\" class=\"secondary\" type=\"button\">Add schedule with these parameters</button><p>A scheduled run that fails is started again, up to 5 attempts in total. Max attempts above applies to single runs only.</p></details><p>Only configured applications can run, without a shell. Parameters are stored with the job and visible to everyone who can open it, so keep secrets in the application's own configuration. Output appears in the job log while the application runs.</p></form></div><p id=\"resource-status\"></p></section>");
function connectionOptions() {
  const connections=resources?.connections.filter(x=>x.provider===$('db-provider').value)||[];
  $('db-connection').innerHTML=connections.map(c=>`<option value="${esc(c.name)}">${esc(c.name)}</option>`).join('');
  $('db-submit').disabled=!connections.length;
}
$('db-provider').onchange=connectionOptions;
$('database-operation').onsubmit=e=>{e.preventDefault();act(()=>api('/jobs','POST',{type:'runner.database',maxAttempts:Number($('db-attempts').value),payload:{connection:$('db-connection').value,commandText:$('db-command').value,parameters:JSON.parse($('db-parameters').value),mode:$('db-mode').value,timeoutSeconds:Number($('db-timeout').value)}}),'Database command queued.');};
// One field per setting the administrator allowed; a section (Report:*) gets a box for "Key=value" lines.
function applicationSettings() {
  const application=resources?.applications.find(a=>a.name===$('process-application').value),box=$('process-settings');box.replaceChildren();
  $('process-arguments-label').hidden=!application?.acceptsArguments;$('process-arguments').value='[]';
  for(const name of application?.settings||[]) {
    const section=name.endsWith(':*'),label=document.createElement('label'),input=document.createElement(section?'textarea':'input');
    label.append(section?`${name.slice(0,-2)} settings · one "Key=value" per line`:name);
    input.placeholder=section?'Day=2026-12-22':'Unchanged';input.dataset[section?'section':'setting']=section?name.slice(0,-1):name;
    if(section){input.rows=3;input.spellcheck=false;}else input.maxLength=4096;
    label.append(input);box.append(label);
  }
}
$('process-application').onchange=applicationSettings;
function processPayload() {
  const settings={};
  for(const input of $('process-settings').querySelectorAll('[data-setting]'))if(input.value!=='')settings[input.dataset.setting]=input.value;
  for(const input of $('process-settings').querySelectorAll('[data-section]'))for(const line of input.value.split('\n')) {
    if(!line.trim())continue;
    const at=line.indexOf('=');if(at<1)throw Error(`Write "Key=value" instead of "${line.trim()}".`);
    settings[input.dataset.section+line.slice(0,at).trim()]=line.slice(at+1).trim();
  }
  return {application:$('process-application').value,arguments:JSON.parse($('process-arguments').value),timeoutSeconds:Number($('process-timeout').value),...(Object.keys(settings).length?{settings}:{})};
}
$('process-timezone').value=Intl.DateTimeFormat().resolvedOptions().timeZone||'UTC';
$('process-operation').onsubmit=e=>{e.preventDefault();act(()=>api('/jobs','POST',{type:'runner.process',maxAttempts:Number($('process-attempts').value),payload:processPayload()}),'Application run queued.');};
$('process-schedule').onclick=()=>act(()=>{
  if(!$('process-cron').value.trim())throw Error('Enter a cron expression.');
  return api('/schedules','POST',{type:'runner.process',payload:processPayload(),cron:$('process-cron').value,timeZoneId:$('process-timezone').value,name:$('process-schedule-name').value||null,deadlineSeconds:minutes('process-deadline')});
},'Application schedule created.');
api('/resources').then(r=>{
  resources=r;connectionOptions();
  $('process-application').innerHTML=r.applications.map(a=>`<option value="${esc(a.name)}">${esc(a.name)}${a.acceptsArguments?' · arguments allowed':''}</option>`).join('');
  $('process-submit').disabled=$('process-schedule').disabled=!r.applications.length;applicationSettings();
  $('resource-status').textContent=`${r.connections.length} database connections · ${r.applications.length} applications configured. Configure named resources securely in Operations settings.`;
}).catch(e=>status(e.message,true));
})();
