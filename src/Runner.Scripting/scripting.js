// Scripting module screen: database-registered C# functions. Uses app.js helpers ($, esc, api, act, status, mountModule).
(() => {
let functionPage = 0, selectedFunction = null, scriptingEnabled = false;
mountModule('functions', 'ƒ Functions', "<section id=\"functions\" class=\"panel\"><div class=\"section-title\"><div><h2>C# function registry</h2><p>Immutable versions stored in your database · executed by Roslyn</p></div><span class=\"tag\">SCRIPTING</span></div>\n<div id=\"scripting-status\" class=\"notice\">Checking scripting configuration…</div>\n<div id=\"function-workspace\" hidden><div class=\"function-grid\"><form id=\"register-function\"><div class=\"form-row\"><label>Function name<input id=\"function-name\" value=\"orders.total\" pattern=\"[a-zA-Z][a-zA-Z0-9_.\\-]{0,119}\" maxlength=\"120\" required></label><label>New version<input id=\"function-version\" type=\"number\" min=\"1\" max=\"1000000\" value=\"1\" required></label></div><label>C# script source<textarea id=\"function-source\" class=\"code-editor\" rows=\"10\" spellcheck=\"false\" required>var quantity = Arguments.GetProperty(\"quantity\").GetInt32();\nvar price = Arguments.GetProperty(\"price\").GetDecimal();\nCancellationToken.ThrowIfCancellationRequested();\nreturn new { total = quantity * price, jobId = JobId };</textarea></label><button id=\"register-button\">Compile &amp; register version →</button><pre id=\"compile-diagnostics\" role=\"status\"></pre></form>\n<div class=\"function-run\"><h3>Run a registered version</h3><p>Choose a version below. Every run is a durable job with the same lease and retry guarantees.</p><label>Selected function<input id=\"selected-function\" readonly placeholder=\"Register or select a version\"></label><label>JSON arguments<textarea id=\"function-arguments\" rows=\"4\" spellcheck=\"false\">{\"quantity\": 3, \"price\": 19.90}</textarea></label><button id=\"run-function\" type=\"button\" disabled>Queue function run →</button><p>Source is immutable. Register a new version to change code. Disable a version to prevent new executions; running code is not interrupted.</p></div></div>\n<div class=\"table-wrap\"><table><thead><tr><th>FUNCTION</th><th>VERSION</th><th>STATE / SOURCE HASH</th><th>ACTIONS</th></tr></thead><tbody id=\"function-rows\"></tbody></table></div><div class=\"pager\"><button id=\"functions-prev\" class=\"secondary\">← Previous</button><span id=\"functions-page\"></span><button id=\"functions-next\" class=\"secondary\">Next →</button></div></div></section>", async () => { if (scriptingEnabled) await refreshFunctions(); });
async function refreshFunctions() {
  const functions = await api(`/functions?page=${functionPage}`);
  if(selectedFunction && functions.some(f=>f.id===selectedFunction.id)) {
    selectedFunction.enabled=functions.find(f=>f.id===selectedFunction.id).enabled;
    $('run-function').disabled=!selectedFunction.enabled;
  }
  $('function-rows').innerHTML=functions.length ? functions.map(f=>`<tr><td><strong>${esc(f.name)}</strong><small>${esc(f.id)}</small></td><td>v${f.version}</td><td><span class="badge ${f.enabled?'succeeded':'cancelled'}">${f.enabled?'Enabled':'Disabled'}</span><small>${esc(f.sourceHash.slice(0,16))}…</small></td><td><button class="text" data-function="${f.id}" data-function-action="select">Select / source</button><button class="text" data-function="${f.id}" data-function-action="${f.enabled?'disable':'enable'}">${f.enabled?'Disable':'Enable'}</button></td></tr>`).join('') : '<tr><td colspan="4" class="empty">No functions registered. Compile your first version above.</td></tr>';
  $('functions-page').textContent=`Page ${functionPage+1}`; $('functions-prev').disabled=functionPage===0; $('functions-next').disabled=functions.length<50;
}
function selectFunction(f) {
  selectedFunction=f; $('selected-function').value=`${f.name} · v${f.version}`; $('run-function').disabled=!f.enabled;
  $('function-name').value=f.name; $('function-version').value=f.version+1; $('function-source').value=f.source;
}
$('register-function').onsubmit=e=>{e.preventDefault();act(async()=>{
  $('register-button').disabled=true; $('compile-diagnostics').textContent='Compiling…';
  try {const f=await api('/functions','POST',{name:$('function-name').value,version:Number($('function-version').value),source:$('function-source').value});selectFunction(f);$('compile-diagnostics').textContent='Compiled successfully. Immutable version registered.';}
  catch(error){$('compile-diagnostics').textContent=error.message;throw error;}
  finally{$('register-button').disabled=false;}
},'Function version registered.');};
$('run-function').onclick=()=>act(async()=>{
  if(!selectedFunction?.enabled)throw Error('Select an enabled function version first.');
  await api('/jobs','POST',{type:'runner.script',payload:{functionId:selectedFunction.id,arguments:JSON.parse($('function-arguments').value)},maxAttempts:5});
},'Function run queued. Open job details to inspect its JSON result.');
$('function-rows').onclick=e=>{const b=e.target.closest('[data-function]');if(!b)return;act(async()=>{
  if(b.dataset.functionAction==='select')selectFunction(await api(`/functions/${b.dataset.function}`));
  else await api(`/functions/${b.dataset.function}`,'PATCH',{enabled:b.dataset.functionAction==='enable'});
},'Function registry updated.');};
$('functions-prev').onclick=()=>{functionPage=Math.max(0,functionPage-1);act(refreshFunctions,'Function registry updated.');};
$('functions-next').onclick=()=>{functionPage++;act(refreshFunctions,'Function registry updated.');};
api('/scripting').then(async config=>{
  scriptingEnabled=config.enabled; $('function-workspace').hidden=!config.enabled;
  $('scripting-status').textContent=config.enabled?'Trusted operator mode · C# runs with host privileges. Only register reviewed code.':'Scripting is disabled. Set Scripting__Enabled=true on all workers to enable the registry.';
  if(config.enabled)await refreshFunctions();
}).catch(e=>status(e.message,true));
})();
