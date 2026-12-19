// DbQueue screen: queues and topics in the Runner database. Loaded after app.js and reuses its $, esc, api, act, status and sessionRoles.
// Definitions are Admin-only (/api/queues); test sends, requeue and dead-letter deletion are Operator actions (/api/queue-ops).
(() => {
  mountModule('queues', '⇶ Queues', `<section id="queues" class="panel">
<div class="section-title"><div><h2>Queues</h2><p>Queues and topics in the Runner database · outbox sends publish when the sending job succeeds · peek-lock receive · sessions keep FIFO per session</p></div><button id="queues-refresh" class="secondary" type="button">Refresh</button></div>
<div class="function-grid"><form id="queue-form"><h3>New queue or topic</h3><div class="form-row"><label>Name<input id="queue-name" value="orders" pattern="[a-zA-Z][a-zA-Z0-9_.\\-]{0,119}" maxlength="120" required></label><label>Kind<select id="queue-kind"><option value="queue">Queue · pulled by plugins and flows</option><option value="topic">Topic · pushed to subscriptions as jobs</option></select></label></div>
<label class="fd-check"><input type="checkbox" id="queue-session"> Sessions · FIFO per session ID</label>
<div class="form-row"><label>Lock · seconds<input id="queue-lock" type="number" min="5" max="3600" value="60"></label><label>Max deliveries<input id="queue-deliveries" type="number" min="1" max="1000" value="10"></label></div>
<div class="form-row"><label>Default time to live · seconds, 0 for none<input id="queue-ttl" type="number" min="0" max="31622400" value="0"></label><label>Duplicate window · seconds<input id="queue-duplicates" type="number" min="0" max="604800" value="600"></label></div>
<button id="queue-create">Create →</button></form>
<div class="function-run"><h3>Selected</h3><label>Queue or topic<input id="queue-selected" readonly placeholder="Select a row below"></label>
<h3>Test send</h3><label>Body<textarea id="queue-body" rows="4" spellcheck="false">{"hello":"world"}</textarea></label><div class="form-row"><label>Message ID · optional<input id="queue-message-id" maxlength="128"></label><label>Session ID<input id="queue-session-id" maxlength="128"></label></div>
<button id="queue-send" type="button" disabled>Send now →</button><p>A test send is published at once. Messages sent by jobs are published only when the sending job succeeds.</p>
<div id="queue-settings-editor" hidden><h3>Settings</h3><div class="form-row"><label>Lock · seconds<input id="queue-edit-lock" type="number" min="5" max="3600"></label><label>Max deliveries<input id="queue-edit-deliveries" type="number" min="1" max="1000"></label></div>
<div class="form-row"><label>Default time to live · seconds, 0 for none<input id="queue-edit-ttl" type="number" min="0" max="31622400"></label><label>Duplicate window · seconds<input id="queue-edit-duplicates" type="number" min="0" max="604800"></label></div>
<p>Only changed fields are sent; the others keep their stored value.</p><div class="form-row"><button id="queue-settings-save" type="button">Save settings</button><button id="queue-delete" class="secondary" type="button">Delete queue</button></div></div>
<div id="queue-subscription-editor" hidden><h3>Add subscription</h3><div class="form-row"><label>Name<input id="subscription-name" value="audit" maxlength="120"></label><label>Target<select id="subscription-kind"><option value="job">Job type or plugin package</option><option value="flow">Flow version</option></select></label></div>
<label id="subscription-job-label">Job type or package<select id="subscription-job"></select></label><label id="subscription-flow-label" hidden>Flow version<select id="subscription-flow"></select></label>
<label>Max attempts<input id="subscription-attempts" type="number" min="1" max="100" value="5"></label><button id="subscription-add" type="button">Add subscription</button></div></div></div>
<div class="table-wrap"><table><thead><tr><th>QUEUE</th><th>STATE</th><th>READY</th><th>SCHEDULED</th><th>LOCKED</th><th>DEAD-LETTER</th><th>ACTIONS</th></tr></thead><tbody id="queue-rows"></tbody></table></div>
<div class="pager"><button id="queues-prev" class="secondary" type="button">← Previous</button><span id="queues-page"></span><button id="queues-next" class="secondary" type="button">Next →</button></div>
<div id="queue-subscriptions-wrap" hidden><h3>Subscriptions</h3><div class="table-wrap"><table><thead><tr><th>SUBSCRIPTION</th><th>TARGET</th><th>MAX ATTEMPTS</th><th>ACTIONS</th></tr></thead><tbody id="subscription-rows"></tbody></table></div></div>
<div id="queue-deadletters-wrap" hidden><h3>Dead letters</h3><div class="actions"><button class="text" id="deadletters-requeue-all" data-deadletter="bulk">Requeue all</button><button class="text" id="deadletters-delete-all" data-deadletter="bulk">Delete all</button></div><div class="table-wrap"><table><thead><tr><th>MESSAGE</th><th>REASON</th><th>DELIVERIES</th><th>PREVIEW · FIRST 512 CHARACTERS</th><th>ACTIONS</th></tr></thead><tbody id="deadletter-rows"></tbody></table></div></div>
</section>`);
  let page = 0, selected = null, rows = [], current = null;
  const role = r => Array.isArray(sessionRoles) && sessionRoles.includes(r);
  const path = name => encodeURIComponent(name);

  async function refreshQueues() {
    rows = await api(`/queues?page=${page}`);
    $('queue-rows').innerHTML = rows.length ? rows.map(q => `<tr><td><strong>${esc(q.name)}</strong><small>${esc(q.kind)}${q.requiresSession ? ' · sessions' : ''}${q.kind === 'topic' ? ` · ${q.subscriptions} subscription${q.subscriptions === 1 ? '' : 's'}` : ''}</small></td>
      <td><span class="badge ${q.enabled ? 'succeeded' : 'cancelled'}">${q.enabled ? 'Enabled' : 'Disabled'}</span><small>lock ${q.lockSeconds}s · max ${q.maxDeliveryCount} deliveries</small></td>
      <td>${q.counts.ready}${q.counts.staged ? `<small>${q.counts.staged} staged in running jobs</small>` : ''}</td><td>${q.counts.scheduled}</td><td>${q.counts.locked}</td><td>${q.counts.deadLetter}</td>
      <td><button class="text" data-queue-action="select" data-name="${esc(q.name)}">Select</button>
      <button class="text" data-queue-action="${q.enabled ? 'disable' : 'enable'}" data-name="${esc(q.name)}">${q.enabled ? 'Disable' : 'Enable'}</button></td></tr>`).join('')
      : '<tr><td colspan="7" class="empty">No queues yet. An Admin creates one above.</td></tr>';
    $('queues-page').textContent = `Page ${page + 1}`; $('queues-prev').disabled = page === 0; $('queues-next').disabled = rows.length < 50;
    if (selected) await showSelected();
    permissions();
  }
  function permissions() {
    if (!sessionRoles) return;
    for (const id of ['queue-create', 'queue-name', 'subscription-add', 'queue-settings-save', 'queue-delete']) $(id).disabled = !role('Admin');
    for (const b of document.querySelectorAll('[data-queue-action="enable"],[data-queue-action="disable"],[data-subscription-delete]')) b.disabled = !role('Admin');
    $('queue-send').disabled = !role('Operator') || !selected;
    for (const b of document.querySelectorAll('[data-deadletter]')) b.disabled = !role('Operator');
  }
  async function showSelected() {
    const q = rows.find(x => x.name === selected) ?? await api(`/queues/${path(selected)}/stats`);
    $('queue-selected').value = `${q.name} · ${q.kind}`;
    if (current?.name !== q.name || current.lockSeconds !== q.lockSeconds || current.maxDeliveryCount !== q.maxDeliveryCount
      || current.defaultTtlSeconds !== q.defaultTtlSeconds || current.duplicateWindowSeconds !== q.duplicateWindowSeconds) {
      $('queue-edit-lock').value = q.lockSeconds; $('queue-edit-deliveries').value = q.maxDeliveryCount;
      $('queue-edit-ttl').value = q.defaultTtlSeconds ?? 0; $('queue-edit-duplicates').value = q.duplicateWindowSeconds;
    }
    current = q; $('queue-settings-editor').hidden = false;
    const topic = q.kind === 'topic';
    $('queue-subscription-editor').hidden = !topic; $('queue-subscriptions-wrap').hidden = !topic; $('queue-deadletters-wrap').hidden = false;
    if (topic) {
      const subs = await api(`/queues/${path(q.name)}/subscriptions`);
      $('subscription-rows').innerHTML = subs.length ? subs.map(s => `<tr><td><strong>${esc(s.name)}</strong></td>
        <td>${s.targetKind === 'flow' ? `flow ${esc(s.flowName)} v${s.flowVersion}` : s.packageId ? `package ${esc(s.packageId)} · active version` : `job ${esc(s.jobType)}`}</td>
        <td>${s.maxAttempts}</td><td><button class="text" data-subscription-delete="${esc(s.name)}">Delete</button></td></tr>`).join('')
        : '<tr><td colspan="4" class="empty">No subscriptions: messages wait until one is added.</td></tr>';
    }
    const letters = await api(`/queues/${path(q.name)}/deadletters`);
    $('deadletter-rows').innerHTML = letters.length ? letters.map(d => `<tr><td><strong>${esc(d.messageId ?? 'delivery job')}</strong><small>${esc(d.kind)}${d.subscription ? ' · ' + esc(d.subscription) : ''} · ${esc(d.id)}</small></td>
      <td>${esc(d.reason ?? '')}</td><td>${d.deliveryCount}</td><td>${d.preview === null ? '<small>Operators see a preview</small>' : `<pre class="preview">${esc(d.preview)}</pre>`}</td>
      <td><button class="text" data-deadletter="requeue" data-id="${esc(d.id)}">${d.kind === 'job' ? 'Retry job' : 'Requeue'}</button>
      ${d.kind === 'message' ? `<button class="text" data-deadletter="delete" data-id="${esc(d.id)}">Delete</button>` : ''}</td></tr>`).join('')
      : '<tr><td colspan="5" class="empty">No dead letters.</td></tr>';
    permissions();
  }
  async function loadTargets() {
    const [handlers, packages, flows] = await Promise.all([api('/handlers').catch(() => []), api('/packages').catch(() => []), api('/flows').catch(() => [])]);
    const jobs = handlers.filter(h => !['runner.plugin', 'runner.flow'].includes(h)).map(h => `<option value="job:${esc(h)}">${esc(h)}</option>`);
    const pkgs = (Array.isArray(packages) ? packages : []).map(p => p.packageId ?? p.id).filter(Boolean).map(p => `<option value="package:${esc(p)}">package ${esc(p)}</option>`);
    $('subscription-job').innerHTML = jobs.concat(pkgs).join('');
    $('subscription-flow').innerHTML = (Array.isArray(flows) ? flows : []).map(f => `<option value="${esc(f.name)}:${f.version}">${esc(f.name)} v${f.version}</option>`).join('');
  }
  $('subscription-kind').onchange = () => { const flow = $('subscription-kind').value === 'flow'; $('subscription-flow-label').hidden = !flow; $('subscription-job-label').hidden = flow; };
  const number = id => $(id).value === '' ? null : Number($(id).value);
  $('queue-form').onsubmit = e => { e.preventDefault(); act(async () => {
    await api('/queues', 'POST', {name: $('queue-name').value, kind: $('queue-kind').value, requiresSession: $('queue-session').checked, lockSeconds: number('queue-lock'),
      maxDeliveryCount: number('queue-deliveries'), defaultTtlSeconds: number('queue-ttl') || null, duplicateWindowSeconds: number('queue-duplicates')});
    selected = $('queue-name').value; await refreshQueues();
  }, 'Queue created.'); };
  $('queue-rows').onclick = e => {
    const b = e.target.closest('[data-queue-action]'); if (!b) return;
    const q = rows.find(x => x.name === b.dataset.name);
    if (b.dataset.queueAction === 'select') { selected = q.name; act(showSelected, `Selected ${q.name}.`); return; }
    act(async () => { await api(`/queues/${path(q.name)}`, 'PUT', {enabled: b.dataset.queueAction === 'enable'}); await refreshQueues(); }, 'Queue updated.');
  };
  // Partial update: only the fields that differ from the selected queue are sent.
  $('queue-settings-save').onclick = () => act(async () => {
    const q = current, change = {}, ttl = number('queue-edit-ttl') ?? 0;
    if (number('queue-edit-lock') !== q.lockSeconds) change.lockSeconds = number('queue-edit-lock');
    if (number('queue-edit-deliveries') !== q.maxDeliveryCount) change.maxDeliveryCount = number('queue-edit-deliveries');
    if (ttl !== (q.defaultTtlSeconds ?? 0)) change.defaultTtlSeconds = ttl;
    if (number('queue-edit-duplicates') !== q.duplicateWindowSeconds) change.duplicateWindowSeconds = number('queue-edit-duplicates');
    await api(`/queues/${path(q.name)}`, 'PUT', change); current = null; await refreshQueues();
  }, 'Queue updated.');
  $('queue-delete').onclick = () => {
    const name = current?.name;
    if (!name || !confirm(`Delete ${name}? Its messages, dead letters, subscriptions and sessions are removed permanently.`)) return;
    act(async () => {
      await api(`/queues/${path(name)}`, 'DELETE'); selected = null; current = null; $('queue-selected').value = '';
      for (const id of ['queue-settings-editor', 'queue-subscription-editor', 'queue-subscriptions-wrap', 'queue-deadletters-wrap']) $(id).hidden = true;
      await refreshQueues();
    }, 'Queue deleted.');
  };
  // Not act(): the outcome (sent or duplicate) is the status message.
  $('queue-send').onclick = async () => {
    try {
      const r = await api(`/queue-ops/${path(selected)}/messages`, 'POST', {body: $('queue-body').value, messageId: $('queue-message-id').value || null, sessionId: $('queue-session-id').value || null});
      await refreshQueues(); status(r.published ? `Sent ${r.messageId}.` : `${r.messageId} is a duplicate inside the duplicate window; nothing was sent.`);
    } catch (e) { status(e.message, true); }
  };
  $('subscription-add').onclick = () => act(async () => {
    const flow = $('subscription-kind').value === 'flow', [kind, ...rest] = $('subscription-job').value.split(':'), target = rest.join(':');
    const [flowName, flowVersion] = $('subscription-flow').value.split(':');
    await api(`/queues/${path(selected)}/subscriptions`, 'POST', {name: $('subscription-name').value, targetKind: flow ? 'flow' : 'job', maxAttempts: number('subscription-attempts'),
      jobType: !flow && kind === 'job' ? target : null, packageId: !flow && kind === 'package' ? target : null, flowName: flow ? flowName : null, flowVersion: flow ? Number(flowVersion) : null});
    await refreshQueues();
  }, 'Subscription added.');
  $('subscription-rows').onclick = e => {
    const b = e.target.closest('[data-subscription-delete]'); if (!b || !confirm(`Delete subscription ${b.dataset.subscriptionDelete}? Undelivered copies are removed.`)) return;
    act(async () => { await api(`/queues/${path(selected)}/subscriptions/${path(b.dataset.subscriptionDelete)}`, 'DELETE'); await refreshQueues(); }, 'Subscription deleted.');
  };
  $('deadletter-rows').onclick = e => {
    const b = e.target.closest('[data-deadletter]'); if (!b) return;
    const remove = b.dataset.deadletter === 'delete';
    if (remove && !confirm('Delete this dead-lettered message permanently?')) return;
    act(async () => { await api(`/queue-ops/${path(selected)}/deadletters/${path(b.dataset.id)}${remove ? '' : '/requeue'}`, remove ? 'DELETE' : 'POST'); await refreshQueues(); },
      remove ? 'Dead letter deleted.' : 'Requeued.');
  };
  // Bulk actions handle up to 1000 dead letters per click; the result says how many remain.
  const bulk = async (method, verb) => {
    try {
      const r = await api(`/queue-ops/${path(selected)}/deadletters${method === 'POST' ? '/requeue-all' : ''}`, method); await refreshQueues();
      status(`${verb} ${r.processed} dead letters; ${r.remaining} remaining.`);
    } catch (e) { status(e.message, true); }
  };
  $('deadletters-requeue-all').onclick = () => bulk('POST', 'Requeued');
  $('deadletters-delete-all').onclick = () => {
    if (confirm(`Delete up to 1000 dead-lettered messages of ${selected} permanently? Dead-lettered delivery jobs stay in job history.`)) bulk('DELETE', 'Deleted');
  };
  $('queues-prev').onclick = () => { page = Math.max(0, page - 1); refreshQueues().catch(e => status(e.message, true)); };
  $('queues-next').onclick = () => { page++; refreshQueues().catch(e => status(e.message, true)); };
  $('queues-refresh').onclick = () => act(refreshQueues, 'Queues loaded.');
  const start = () => sessionRoles === null ? setTimeout(start, 200) : Promise.all([refreshQueues(), loadTargets()]).catch(e => status(e.message, true));
  start();
})();
