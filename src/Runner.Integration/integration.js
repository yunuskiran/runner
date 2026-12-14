// Data integration screen (ODI style). Loaded after app.js and reuses its $, esc, api, act, status and sessionRoles.
(() => {
  mountModule('integrations', '⇄ Integrations', "<section id=\"integrations\" class=\"panel\"><div class=\"section-title\"><div><h2>Data integration</h2><p>Database → database and endpoint → database loads on a schedule · incremental watermarks · batched insert/upsert</p></div><button id=\"integrations-refresh\" class=\"secondary\" type=\"button\">Refresh</button></div>\n<div class=\"function-grid\"><form id=\"integration-form\"><div class=\"form-row\"><label>Integration name<input id=\"integration-name\" value=\"orders.copy\" pattern=\"[a-zA-Z][a-zA-Z0-9_.\\-]{0,119}\" maxlength=\"120\" required></label><label>New version<input id=\"integration-version\" type=\"number\" min=\"1\" max=\"1000000\" value=\"1\" required></label></div><label>Start from a template<select id=\"integration-template\"></select></label><label>Definition · JSON (source, target, mappings, watermark)<textarea id=\"integration-definition\" class=\"code-editor\" rows=\"18\" spellcheck=\"false\" required></textarea></label><div class=\"form-row\"><button id=\"integration-validate\" type=\"button\" class=\"secondary\">Validate &amp; preview SQL</button><button id=\"integration-register\">Register version →</button></div><pre id=\"integration-diagnostics\" role=\"status\"></pre></form>\n<div class=\"function-run\"><h3>Run or schedule a version</h3><p>Sources: a database query (use <code>@watermark</code> for incremental loads) or an HTTP endpoint with page-number pagination (use <code>{{watermark}}</code>). Targets: a table (insert, or upsert on key columns) or an HTTP endpoint. Mappings rename, trim/upper/lower, convert types or set constants.</p><label>Selected integration<input id=\"selected-integration\" readonly placeholder=\"Register or select a version\"></label><label>Max attempts<input id=\"integration-attempts\" type=\"number\" min=\"1\" max=\"100\" value=\"3\"></label><button id=\"integration-run\" type=\"button\" disabled>Run now →</button><h3>Schedule</h3><div class=\"form-row\"><label>Cron · five fields<input id=\"integration-cron\" maxlength=\"120\" placeholder=\"*/15 * * * *\"></label><label>Time zone<input id=\"integration-timezone\" maxlength=\"120\" value=\"UTC\"></label></div><label>Interval · seconds, used when cron is empty<input id=\"integration-interval\" type=\"number\" min=\"10\" max=\"31536000\" value=\"900\"></label><button id=\"integration-schedule\" type=\"button\" disabled>Add schedule</button><p>One run per integration name at a time. The watermark advances only after every batch committed, so a failed run reloads from the previous watermark: upserts converge, plain inserts can duplicate rows.</p></div></div>\n<div class=\"table-wrap\"><table><thead><tr><th>INTEGRATION</th><th>STATE</th><th>WATERMARK</th><th>LAST RUN</th><th>ACTIONS</th></tr></thead><tbody id=\"integration-rows\"></tbody></table></div><div class=\"pager\"><button id=\"integrations-prev\" class=\"secondary\" type=\"button\">← Previous</button><span id=\"integrations-page\"></span><button id=\"integrations-next\" class=\"secondary\" type=\"button\">Next →</button></div></section>");
  let integrationPage = 0, selectedIntegration = null;
  const templates = {
    'db-to-db': {
      title: 'Database → database, incremental upsert',
      definition: {
        source: {type: 'database', connection: 'erp', query: 'SELECT id, customer_name, total, updated_at FROM orders WHERE updated_at > @watermark ORDER BY updated_at'},
        target: {type: 'database', connection: 'reporting', table: 'dbo.OrderCopy', mode: 'upsert', keys: ['OrderId']},
        mappings: [
          {target: 'OrderId', source: 'id', type: 'Int64'},
          {target: 'CustomerName', source: 'customer_name', transform: 'trim'},
          {target: 'Total', source: 'total', type: 'Decimal'},
          {target: 'UpdatedUtc', source: 'updated_at', type: 'DateTime'},
          {target: 'SourceSystem', value: 'erp'}
        ],
        batchSize: 500,
        watermark: {column: 'updated_at', type: 'DateTime', initial: '2020-01-01T00:00:00Z'}
      }
    },
    'api-to-db': {
      title: 'Endpoint → database, paginated',
      definition: {
        source: {type: 'http', connection: 'shop', path: '/customers', queryString: {changedSince: '{{watermark}}'}, itemsPath: 'data',
                 pagination: {parameter: 'page', startAt: 1, sizeParameter: 'pageSize', pageSize: 200, maxPages: 1000}},
        target: {type: 'database', connection: 'reporting', table: 'Customers', mode: 'upsert', keys: ['CustomerId']},
        mappings: [
          {target: 'CustomerId', source: 'id', type: 'Int64'},
          {target: 'Email', source: 'contact.email', transform: 'lower'},
          {target: 'ChangedUtc', source: 'changedAt', type: 'DateTime'}
        ],
        watermark: {column: 'changedAt', type: 'DateTime', initial: '2020-01-01T00:00:00Z'}
      }
    }
  };
  $('integration-template').innerHTML = Object.entries(templates).map(([k, t]) => `<option value="${esc(k)}">${esc(t.title)}</option>`).join('');
  const loadTemplate = () => { $('integration-definition').value = JSON.stringify(templates[$('integration-template').value].definition, null, 2); };
  loadTemplate();
  $('integration-template').onchange = loadTemplate;
  const definition = () => { try { return JSON.parse($('integration-definition').value); } catch (e) { throw Error('Definition is not valid JSON: ' + e.message); } };
  const selected = () => { if (!selectedIntegration) throw Error('Select an integration version first.'); return selectedIntegration; };
  const when = v => v ? new Date(v).toLocaleString() : '—';

  async function refreshIntegrations() {
    const rows = await api(`/integrations?page=${integrationPage}`);
    $('integration-rows').innerHTML = rows.length ? rows.map(i => {
      const s = i.state, attrs = `data-name="${esc(i.name)}" data-version="${i.version}"`;
      return `<tr><td><strong>${esc(i.name)}</strong><small>v${i.version} · sha256:${esc(i.definitionHash.slice(0, 12))}</small></td>
      <td><span class="badge ${s?.running ? 'running' : i.enabled ? 'succeeded' : 'cancelled'}">${s?.running ? 'Running' : i.enabled ? 'Enabled' : 'Disabled'}</span></td>
      <td>${esc(s?.watermark ?? 'Initial value')}<small>updated ${esc(when(s?.watermarkUpdatedUtc))}</small></td>
      <td>${s ? `${s.lastRowsRead} read / ${s.lastRowsWritten} written` : '—'}<small>${esc(when(s?.lastFinishedUtc))}</small></td>
      <td><button class="text" data-integration-action="select" ${attrs}>Select</button>
      <button class="text" data-integration-action="view" ${attrs}>View</button>
      <button class="text" data-integration-action="${i.enabled ? 'disable' : 'enable'}" ${attrs}>${i.enabled ? 'Disable' : 'Enable'}</button>
      <button class="text" data-integration-action="reset" ${attrs}>Reset watermark</button></td></tr>`;
    }).join('') : '<tr><td colspan="5" class="empty">No integrations yet. Pick a template, adjust it and register version 1.</td></tr>';
    $('integrations-page').textContent = `Page ${integrationPage + 1}`; $('integrations-prev').disabled = integrationPage === 0; $('integrations-next').disabled = rows.length < 50;
    integrationPermissions();
  }
  function integrationPermissions() {
    if (!sessionRoles) return;
    const admin = sessionRoles.includes('Admin'), operator = sessionRoles.includes('Operator');
    for (const id of ['integration-register', 'integration-name', 'integration-version']) $(id).disabled = !admin;
    for (const b of document.querySelectorAll('[data-integration-action="enable"],[data-integration-action="disable"],[data-integration-action="reset"]')) b.disabled = !admin;
    for (const id of ['integration-run', 'integration-schedule']) $(id).disabled = !operator || !selectedIntegration;
  }

  $('integration-validate').onclick = () => act(async () => {
    const r = await api('/integrations/validate', 'POST', definition());
    $('integration-diagnostics').textContent = (r.warning ? 'Valid, with a warning: ' + r.warning : 'Valid.') + (r.previewSql ? '\n\nTarget statement per batch (one row shown):\n' + r.previewSql : '');
  }, 'Integration definition checked.');
  $('integration-form').onsubmit = e => { e.preventDefault(); act(async () => {
    const r = await api('/integrations', 'POST', {name: $('integration-name').value, version: Number($('integration-version').value), definition: definition()});
    $('integration-diagnostics').textContent = `Registered ${r.name} v${r.version} · sha256:${r.definitionHash}`;
    selectedIntegration = {name: r.name, version: r.version}; $('selected-integration').value = `${r.name} v${r.version}`;
    await refreshIntegrations();
  }, 'Integration version registered.'); };
  $('integration-rows').onclick = e => {
    const b = e.target.closest('[data-integration-action]'); if (!b) return;
    const name = b.dataset.name, version = Number(b.dataset.version), path = `/integrations/${encodeURIComponent(name)}`;
    const action = b.dataset.integrationAction;
    if (action === 'select') { selectedIntegration = {name, version}; $('selected-integration').value = `${name} v${version}`; integrationPermissions(); status(`Selected ${name} v${version}.`); }
    else if (action === 'view') act(async () => {
      const r = await api(`${path}/${version}`);
      $('integration-name').value = r.name; $('integration-version').value = r.version + 1;
      $('integration-definition').value = JSON.stringify(r.definition, null, 2);
      $('integration-diagnostics').textContent = `Loaded ${r.name} v${r.version}. Versions are immutable: edit and register v${r.version + 1}.`;
    }, 'Integration loaded into the editor.');
    else if (action === 'reset') {
      const value = prompt('New watermark for ' + name + ' (leave empty to restart from the definition\'s initial value):', '');
      if (value !== null) act(async () => { await api(`${path}/watermark`, 'POST', {watermark: value || null}); await refreshIntegrations(); }, 'Watermark reset.');
    }
    else act(async () => { await api(`${path}/${version}/enabled`, 'POST', {enabled: action === 'enable'}); await refreshIntegrations(); }, 'Integration updated.');
  };
  const payload = () => { const i = selected(); return {integration: i.name, version: i.version}; };
  $('integration-run').onclick = () => act(() => api('/jobs', 'POST', {type: 'runner.integration', payload: payload(), maxAttempts: Number($('integration-attempts').value)}),
    'Integration run queued. Follow it under Job activity.');
  $('integration-schedule').onclick = () => act(() => api('/schedules', 'POST', {type: 'runner.integration', payload: payload(),
    intervalSeconds: Number($('integration-interval').value), cron: $('integration-cron').value || null, timeZoneId: $('integration-timezone').value, misfirePolicy: 'Coalesce'}),
    'Integration schedule created.');
  $('integrations-prev').onclick = () => { integrationPage = Math.max(0, integrationPage - 1); refreshIntegrations().catch(e => status(e.message, true)); };
  $('integrations-next').onclick = () => { integrationPage++; refreshIntegrations().catch(e => status(e.message, true)); };
  $('integrations-refresh').onclick = () => act(refreshIntegrations, 'Integrations loaded.');
  const start = () => sessionRoles === null ? setTimeout(start, 200) : refreshIntegrations().catch(e => status(e.message, true));
  start();
})();
