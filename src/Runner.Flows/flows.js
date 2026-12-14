// Automation flows screen. Loaded after app.js and reuses its $, esc, api, act, status and sessionRoles.
(() => {
  mountModule('flows', '⟴ Flows', "<section id=\"flows\" class=\"panel\"><div class=\"section-title\"><div><h2>Automation flows</h2><p>Chain HTTP calls, loops, conditions, database commands and mail · each run is a durable, checkpointed job</p></div><button id=\"flows-refresh\" class=\"secondary\" type=\"button\">Refresh</button></div>\n<p>Connections this server can use: <span id=\"flow-connections\">Loading…</span></p>\n<div class=\"function-grid\"><form id=\"flow-form\"><div class=\"form-row\"><label>Flow name<input id=\"flow-name\" value=\"orders.sync\" pattern=\"[a-zA-Z][a-zA-Z0-9_.\\-]{0,119}\" maxlength=\"120\" required></label><label>New version<input id=\"flow-version\" type=\"number\" min=\"1\" max=\"1000000\" value=\"1\" required></label></div><label>Start from a template<select id=\"flow-template\"></select></label><label>Definition · JSON<textarea id=\"flow-definition\" class=\"code-editor\" rows=\"18\" spellcheck=\"false\" required></textarea></label><div class=\"form-row\"><button id=\"flow-validate\" type=\"button\" class=\"secondary\">Validate</button><button id=\"flow-register\">Register version →</button></div><pre id=\"flow-diagnostics\" role=\"status\"></pre></form>\n<div class=\"function-run\"><h3>Run or schedule a version</h3><p>Action types: http, database, mail, compose, condition, foreach, fail. Use <code>{{input.x}}</code>, <code>{{item}}</code>, <code>{{index}}</code> and <code>{{actions.name.body}}</code> in settings. SQL text is static; pass values through <code>parameters</code>.</p><label>Selected flow<input id=\"selected-flow\" readonly placeholder=\"Register or select a version\"></label><label>Input · JSON object<textarea id=\"flow-input\" rows=\"4\" spellcheck=\"false\">{}</textarea></label><label>Max attempts<input id=\"flow-attempts\" type=\"number\" min=\"1\" max=\"100\" value=\"3\"></label><button id=\"flow-run\" type=\"button\" disabled>Run now →</button><h3>Schedule</h3><div class=\"form-row\"><label>Cron · five fields<input id=\"flow-cron\" maxlength=\"120\" placeholder=\"0 6 * * *\"></label><label>Time zone<input id=\"flow-timezone\" maxlength=\"120\" value=\"UTC\"></label></div><label>Interval · seconds, used when cron is empty<input id=\"flow-interval\" type=\"number\" min=\"10\" max=\"31536000\" value=\"3600\"></label><button id=\"flow-schedule\" type=\"button\" disabled>Add schedule</button><p>Versions are immutable and pinned when a run is queued. Completed HTTP, database and mail steps are checkpointed, so a retried run skips them; external side effects are still at least once.</p></div></div>\n<div class=\"table-wrap\"><table><thead><tr><th>FLOW</th><th>VERSION</th><th>STATE / DEFINITION HASH</th><th>ACTIONS</th></tr></thead><tbody id=\"flow-rows\"></tbody></table></div><div class=\"pager\"><button id=\"flows-prev\" class=\"secondary\" type=\"button\">← Previous</button><span id=\"flows-page\"></span><button id=\"flows-next\" class=\"secondary\" type=\"button\">Next →</button></div></section>");
  let flowPage = 0, selectedFlow = null;
  const templates = {
    'orders-sync': {
      title: 'List → foreach → detail → DB → mail',
      definition: {actions: [
        {name: 'list', type: 'http', connection: 'shop', path: '/orders', query: {status: 'open'}},
        {name: 'each', type: 'foreach', items: '{{actions.list.body.items}}', concurrency: 4, actions: [
          {name: 'detail', type: 'http', connection: 'shop', path: '/orders/{{item.id}}'},
          {name: 'save', type: 'database', connection: 'reporting',
           commandText: 'INSERT INTO OrderTotals (OrderId, Total) VALUES (@orderId, @total)',
           parameters: {orderId: '{{item.id}}', total: '{{actions.detail.body.total}}'}}
        ]},
        {name: 'notify', type: 'mail', connection: 'smtp', to: ['ops@example.com'],
         subject: 'Synced {{actions.each.count}} orders', body: 'Run {{run.id}} finished.'}
      ]}
    },
    'check-and-alert': {
      title: 'Call an endpoint, stop on a missing record',
      definition: {actions: [
        {name: 'lookup', type: 'http', connection: 'shop', path: '/customers/{{input.customerId}}', failOnStatus: false},
        {name: 'missing', type: 'condition', if: {left: '{{actions.lookup.status}}', op: 'equals', right: 404},
         actions: [{name: 'stop', type: 'fail', code: 'customer_not_found'}],
         else: [{name: 'summary', type: 'compose', value: {name: '{{actions.lookup.body.name}}', id: '{{input.customerId}}'}}]}
      ]}
    },
    'blank': {title: 'Empty flow', definition: {actions: [{name: 'hello', type: 'compose', value: '{{input}}'}]}}
  };
  $('flow-template').innerHTML = Object.entries(templates).map(([k, t]) => `<option value="${esc(k)}">${esc(t.title)}</option>`).join('');
  const loadTemplate = () => { $('flow-definition').value = JSON.stringify(templates[$('flow-template').value].definition, null, 2); };
  loadTemplate();
  $('flow-template').onchange = loadTemplate;
  const definition = () => { try { return JSON.parse($('flow-definition').value); } catch (e) { throw Error('Definition is not valid JSON: ' + e.message); } };
  const input = () => { try { return JSON.parse($('flow-input').value || '{}'); } catch (e) { throw Error('Input is not valid JSON: ' + e.message); } };
  const selected = () => { if (!selectedFlow) throw Error('Select a flow version first.'); return selectedFlow; };

  async function refreshFlows() {
    const [flows, connections] = await Promise.all([api(`/flows?page=${flowPage}`), api('/flows/connections')]);
    $('flow-connections').innerHTML = connections.length
      ? connections.map(c => `<span class="tag">${esc(c.kind)} · ${esc(c.name)}${c.ready ? '' : ' · incomplete settings'}</span>`).join(' ')
      : 'No connections configured. Add Flows:Http, Flows:Smtp or Operations:Connections entries in configuration.';
    $('flow-rows').innerHTML = flows.length ? flows.map(f => `<tr><td><strong>${esc(f.name)}</strong></td><td>v${f.version}</td>
      <td><span class="badge ${f.enabled ? 'succeeded' : 'cancelled'}">${f.enabled ? 'Enabled' : 'Disabled'}</span><small>sha256:${esc(f.definitionHash.slice(0, 12))}</small></td>
      <td><button class="text" data-flow-action="select" data-name="${esc(f.name)}" data-version="${f.version}">Select</button>
      <button class="text" data-flow-action="view" data-name="${esc(f.name)}" data-version="${f.version}">View</button>
      <button class="text" data-flow-action="${f.enabled ? 'disable' : 'enable'}" data-name="${esc(f.name)}" data-version="${f.version}">${f.enabled ? 'Disable' : 'Enable'}</button></td></tr>`).join('')
      : '<tr><td colspan="4" class="empty">No flows yet. Pick a template, adjust it and register version 1.</td></tr>';
    $('flows-page').textContent = `Page ${flowPage + 1}`; $('flows-prev').disabled = flowPage === 0; $('flows-next').disabled = flows.length < 50;
    flowPermissions();
  }
  function flowPermissions() {
    if (!sessionRoles) return;
    const admin = sessionRoles.includes('Admin'), operator = sessionRoles.includes('Operator');
    for (const id of ['flow-register', 'flow-name', 'flow-version']) $(id).disabled = !admin;
    for (const b of document.querySelectorAll('[data-flow-action="enable"],[data-flow-action="disable"]')) b.disabled = !admin;
    for (const id of ['flow-run', 'flow-schedule']) $(id).disabled = !operator || !selectedFlow;
  }

  $('flow-validate').onclick = () => act(async () => {
    const r = await api('/flows/validate', 'POST', definition());
    $('flow-diagnostics').textContent = r.warnings.length ? 'Valid, with warnings:\n' + r.warnings.join('\n') : 'Valid.';
  }, 'Flow definition checked.');
  $('flow-form').onsubmit = e => { e.preventDefault(); act(async () => {
    const r = await api('/flows', 'POST', {name: $('flow-name').value, version: Number($('flow-version').value), definition: definition()});
    $('flow-diagnostics').textContent = `Registered ${r.name} v${r.version} · sha256:${r.definitionHash}`;
    selectedFlow = {name: r.name, version: r.version}; $('selected-flow').value = `${r.name} v${r.version}`;
    await refreshFlows();
  }, 'Flow version registered.'); };
  $('flow-rows').onclick = e => {
    const b = e.target.closest('[data-flow-action]'); if (!b) return;
    const name = b.dataset.name, version = Number(b.dataset.version), path = `/flows/${encodeURIComponent(name)}/${version}`;
    if (b.dataset.flowAction === 'select') { selectedFlow = {name, version}; $('selected-flow').value = `${name} v${version}`; flowPermissions(); status(`Selected ${name} v${version}.`); }
    else if (b.dataset.flowAction === 'view') act(async () => {
      const f = await api(path);
      $('flow-name').value = f.name; $('flow-version').value = f.version + 1;
      $('flow-definition').value = JSON.stringify(f.definition, null, 2);
      $('flow-diagnostics').textContent = `Loaded ${f.name} v${f.version}. Versions are immutable: edit and register v${f.version + 1}.`;
    }, 'Flow loaded into the editor.');
    else act(async () => { await api(path + '/enabled', 'POST', {enabled: b.dataset.flowAction === 'enable'}); await refreshFlows(); }, 'Flow updated.');
  };
  const payload = () => { const f = selected(); return {flow: f.name, version: f.version, input: input()}; };
  $('flow-run').onclick = () => act(() => api('/jobs', 'POST', {type: 'runner.flow', payload: payload(), maxAttempts: Number($('flow-attempts').value)}),
    'Flow run queued. Follow it under Job activity.');
  $('flow-schedule').onclick = () => act(() => api('/schedules', 'POST', {type: 'runner.flow', payload: payload(),
    intervalSeconds: Number($('flow-interval').value), cron: $('flow-cron').value || null, timeZoneId: $('flow-timezone').value, misfirePolicy: 'Coalesce'}), 'Flow schedule created.');
  $('flows-prev').onclick = () => { flowPage = Math.max(0, flowPage - 1); refreshFlows().catch(e => status(e.message, true)); };
  $('flows-next').onclick = () => { flowPage++; refreshFlows().catch(e => status(e.message, true)); };
  $('flows-refresh').onclick = () => act(refreshFlows, 'Flows loaded.');
  const start = () => sessionRoles === null ? setTimeout(start, 200) : refreshFlows().catch(e => status(e.message, true));
  start();
})();
