// Automation flows screen. Loaded after app.js and reuses its $, esc, api, act, status and sessionRoles.
// The visual designer edits the same definition object the JSON view shows; the server validates either way.
(() => {
  mountModule('flows', '⟴ Flows', `<section id="flows" class="panel">
<div class="section-title"><div><h2>Automation flows</h2><p>Chain calls, loops, branches, waits, approvals and child flows · each run is a durable, checkpointed job</p></div><button id="flows-refresh" class="secondary" type="button">Refresh</button></div>
<p>Connections this server can use: <span id="flow-connections">Loading…</span></p>
<div class="fd-toolbar"><label>Start from a template<select id="flow-template"></select></label>
<div class="fd-modes" role="tablist" aria-label="Editor"><button id="flow-mode-designer" class="secondary active" type="button" role="tab" aria-selected="true">Designer</button><button id="flow-mode-json" class="secondary" type="button" role="tab" aria-selected="false">JSON</button></div></div>
<div id="flow-designer" class="fd">
<div class="fd-palette" id="fd-palette" aria-label="Actions"><h3>Actions</h3><p>Drag onto the canvas, or click to add after the selected step.</p></div>
<div class="fd-canvas" id="fd-canvas" aria-label="Flow steps"></div>
<div class="fd-props" id="fd-props" aria-live="polite"></div>
</div>
<div id="flow-json" hidden><label>Definition · JSON<textarea id="flow-definition" class="code-editor" rows="18" spellcheck="false"></textarea></label></div>
<div class="function-grid"><form id="flow-form"><div class="form-row"><label>Flow name<input id="flow-name" value="orders.sync" pattern="[a-zA-Z][a-zA-Z0-9_.\\-]{0,119}" maxlength="120" required></label><label>New version<input id="flow-version" type="number" min="1" max="1000000" value="1" required></label></div><div class="form-row"><button id="flow-validate" type="button" class="secondary">Validate</button><button id="flow-register">Register version →</button></div><pre id="flow-diagnostics" role="status"></pre></form>
<div class="function-run"><h3>Run or schedule a version</h3><label>Selected flow<input id="selected-flow" readonly placeholder="Register or select a version"></label><label>Input · JSON object<textarea id="flow-input" rows="4" spellcheck="false">{}</textarea></label><label>Max attempts<input id="flow-attempts" type="number" min="1" max="100" value="3"></label><button id="flow-run" type="button" disabled>Run now →</button><h3>Schedule</h3><div class="form-row"><label>Cron · five fields<input id="flow-cron" maxlength="120" placeholder="0 6 * * *"></label><label>Time zone<input id="flow-timezone" maxlength="120" value="UTC"></label></div><label>Interval · seconds, used when cron is empty<input id="flow-interval" type="number" min="10" max="31536000" value="3600"></label><button id="flow-schedule" type="button" disabled>Add schedule</button><p>Versions are immutable and pinned when a run is queued. Completed HTTP, database and mail steps are checkpointed, so a retried run skips them; external side effects are still at least once.</p></div></div>
<div class="table-wrap"><table><thead><tr><th>FLOW</th><th>VERSION</th><th>STATE / DEFINITION HASH</th><th>ACTIONS</th></tr></thead><tbody id="flow-rows"></tbody></table></div><div class="pager"><button id="flows-prev" class="secondary" type="button">← Previous</button><span id="flows-page"></span><button id="flows-next" class="secondary" type="button">Next →</button></div></section>`);

  let flowPage = 0, selectedFlow = null, connections = [], queues = [], mode = 'designer';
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
    'approval': {
      title: 'Ask for approval, with a time limit',
      definition: {actions: [
        {name: 'approval', type: 'wait', signals: ['approve', 'reject'], timeoutSeconds: 86400, onTimeout: 'continue'},
        {name: 'decision', type: 'switch', on: '{{actions.approval.signal}}',
         cases: [{value: 'approve', actions: [{name: 'approved', type: 'compose', value: 'Approved by {{actions.approval.by}}'}]}],
         default: [{name: 'refused', type: 'fail', code: 'not_approved'}]}
      ]}
    },
    'blank': {title: 'Empty flow', definition: {actions: []}}
  };

  // ---- Action catalog -------------------------------------------------------------------------------------------
  const types = {
    http: {icon: '⇄', label: 'HTTP call', hint: 'Call an endpoint of a named connection', create: () => ({connection: firstConnection('http'), method: 'GET', path: '/'})},
    database: {icon: '⛁', label: 'Database', hint: 'Run static SQL with parameters', create: () => ({connection: firstConnection('database'), mode: 'execute', commandText: '', parameters: {}})},
    mail: {icon: '✉', label: 'Send mail', hint: 'Send a mail through an SMTP connection', create: () => ({connection: firstConnection('smtp'), to: [], subject: '', body: ''})},
    foreach: {icon: '↻', label: 'For each', hint: 'Repeat steps for every item of a list', create: () => ({items: '', concurrency: 1, actions: []})},
    condition: {icon: '◇', label: 'Condition', hint: 'Branch on a comparison', create: () => ({if: {left: '', op: 'equals', right: ''}, actions: [], else: []})},
    compose: {icon: '{ }', label: 'Compose', hint: 'Build a value for later steps', create: () => ({value: ''})},
    fail: {icon: '■', label: 'Stop with error', hint: 'Fail the run with a code', create: () => ({code: 'stopped'})},
    dbqueue: {icon: '⇶', label: 'DbQueue', hint: 'Send to, receive from or dead-letter a Runner queue', create: () => queueFields('send', queues[0]?.name ?? '')},
    delay: {icon: '◷', label: 'Delay', hint: 'Continue later without holding a worker', create: () => ({seconds: 60})},
    wait: {icon: '✋', label: 'Wait for signal', hint: 'Pause until someone approves or an API call arrives', create: () => ({signals: ['approve', 'reject'], timeoutSeconds: 86400})},
    scope: {icon: '⛨', label: 'Scope', hint: 'Handle errors with catch and finally', create: () => ({actions: [], catch: [], finally: []})},
    switch: {icon: '⑃', label: 'Switch', hint: 'Run the case that equals a value', create: () => ({on: '', cases: [{value: '', actions: []}], default: []})},
    parallel: {icon: '⫴', label: 'Parallel', hint: 'Run branches at the same time', create: () => ({branches: [{actions: []}, {actions: []}]})},
    variable: {icon: 'x=', label: 'Variable', hint: 'Set, count or collect a value during the run', create: () => ({op: 'init', variable: 'total', value: 0})},
    flow: {icon: '⟴', label: 'Child flow', hint: 'Run another flow and wait for its result', create: () => ({flow: '', version: 1, input: {}})}
  };
  const retryable = a => ['http', 'database', 'mail'].includes(a.type) || a.type === 'dbqueue' && (a.operation || 'send') === 'send';
  // Each operation keeps only its own fields, so switching operation never leaves stale settings in the definition.
  function queueFields(operation, queue) {
    if (operation === 'receive') return {operation, queue, maxMessages: 10, maxWaitSeconds: 0};
    if (operation === 'deadletter') return {operation, queue, lockToken: '{{item.lockToken}}', reason: ''};
    return {operation: 'send', queue, body: ''};
  }
  const connectionKind = {http: 'http', database: 'database', mail: 'smtp'};
  const ops = ['equals', 'notEquals', 'greaterThan', 'lessThan', 'contains', 'exists', 'notExists'];
  const maxDepth = 4, maxActions = 200, namePattern = /^[A-Za-z][A-Za-z0-9_]{0,63}$/;
  function firstConnection(kind) { return connections.find(c => c.kind === kind)?.name ?? ''; }

  // ---- Model -----------------------------------------------------------------------------------------------------
  let model = {actions: []}, selected = null, knownFlows = [], dragging = null, lastField = null;
  const ids = new WeakMap(); let nextId = 1;
  const idOf = a => { if (!ids.has(a)) ids.set(a, 'a' + nextId++); return ids.get(a); };
  // Every nested list of a step with its canvas title. The first one receives steps added from the palette.
  function branches(a) {
    switch (a.type) {
      case 'foreach': return [{list: a.actions ??= [], title: `For each item in <code>${esc(a.items || '…')}</code> · use <code>{{item}}</code>`}];
      case 'condition': return [{list: a.actions ??= [], title: 'If true'}, {list: a.else ??= [], title: 'Otherwise', other: true}];
      case 'scope': return [{list: a.actions ??= [], title: 'Try'}, {list: a.catch ??= [], title: 'Catch · on failure, use <code>{{error.code}}</code>', other: true}, {list: a.finally ??= [], title: 'Finally · always'}];
      case 'switch': return [...(a.cases ??= []).map(c => ({list: c.actions ??= [], title: `Equals <code>${esc(show(c.value) || '…')}</code>`})), {list: a.default ??= [], title: 'Default', other: true}];
      case 'parallel': return (a.branches ??= []).map((b, i) => ({list: b.actions ??= [], title: `Branch ${i + 1}`}));
      default: return [];
    }
  }
  const children = a => branches(a).map(b => b.list);
  function* walk(list, ancestors = []) { for (const a of list) { yield {action: a, list, ancestors}; for (const c of children(a)) yield* walk(c, [...ancestors, a]); } }
  const find = a => { for (const x of walk(model.actions)) if (x.action === a) return x; return null; };
  const count = () => [...walk(model.actions)].length;
  const nesting = a => { const c = children(a); return c.length ? 1 + Math.max(0, ...c.flat().map(nesting)) : 0; };
  const contains = (a, list) => children(a).some(c => c === list || c.some(x => contains(x, list)));
  function uniqueName(type) {
    const used = new Set([...walk(model.actions)].map(x => x.action.name));
    let i = 1; while (used.has(type + i)) i++; return type + i;
  }
  // The stored definition drops empty optional branches; lists the server requires are kept so that it can report them.
  function clean(list) {
    return list.map(a => {
      const copy = {...a};
      for (const key of ['actions', 'else', 'catch', 'finally', 'default']) {
        if (!Array.isArray(a[key])) continue;
        if (a[key].length === 0 && (key !== 'actions' || a.type === 'condition')) delete copy[key]; else copy[key] = clean(a[key]);
      }
      for (const key of ['cases', 'branches'])
        if (Array.isArray(a[key])) copy[key] = a[key].map(x => ({...x, actions: clean(x.actions ?? [])}));
      return copy;
    });
  }
  const exportDefinition = () => { const d = {...model, actions: clean(model.actions)}; return d; };
  // Text fields accept JSON (numbers, true/false, objects); anything that is not JSON is kept as text.
  const smart = text => { try { return JSON.parse(text); } catch { return text; } };
  const show = v => {
    if (v === undefined) return '';
    if (typeof v === 'string') { try { if (typeof JSON.parse(v) !== 'string') return JSON.stringify(v); } catch { } return v; }
    return JSON.stringify(v, null, typeof v === 'object' && v !== null ? 2 : 0);
  };
  const canEdit = () => Array.isArray(sessionRoles) && sessionRoles.includes('Admin');

  function summary(a) {
    switch (a.type) {
      case 'http': return `${a.method || 'GET'} ${a.connection || '?'} ${a.path || ''}`;
      case 'database': return `${a.mode || 'execute'} · ${a.connection || '?'} · ${(a.commandText || '').slice(0, 48) || 'no SQL yet'}`;
      case 'mail': return `${a.connection || '?'} → ${(a.to || []).join(', ') || 'no recipients'}`;
      case 'foreach': return `${a.items || 'no list yet'} · ${a.concurrency || 1} at a time`;
      case 'condition': return `${a.if?.left || '?'} ${a.if?.op || ''} ${['exists', 'notExists'].includes(a.if?.op) ? '' : show(a.if?.right)}`;
      case 'compose': return show(a.value).slice(0, 60) || 'empty value';
      case 'fail': return 'code ' + (a.code || '?');
      case 'dbqueue': return `${a.operation || 'send'} · ${a.queue || '?'}${a.operation === 'receive' ? ` · up to ${a.maxMessages ?? 1}` : ''}`;
      case 'delay': return a.until !== undefined ? `until ${a.until || '?'}` : `${a.seconds ?? '?'} s`;
      case 'wait': return `${signalNames(a).join(' or ') || 'no signal yet'} · within ${a.timeoutSeconds ?? 604800} s`;
      case 'scope': return `${a.actions?.length || 0} step(s) guarded`;
      case 'switch': return `${show(a.on) || '?'} · ${a.cases?.length || 0} case(s)`;
      case 'parallel': return `${a.branches?.length || 0} branches`;
      case 'variable': return `${a.op || 'init'} ${a.variable || '?'} ${show(a.value).slice(0, 40)}`;
      case 'flow': return `${a.flow || 'no flow yet'} v${a.version ?? '?'}`;
      default: return '';
    }
  }
  const signalNames = a => a.signals ?? (a.signal ? [a.signal] : []);

  // ---- Canvas rendering ------------------------------------------------------------------------------------------
  let lists = []; const depthOf = new Map();
  function slot(list, index, empty) {
    return `<div class="fd-slot${empty ? ' fd-empty' : ''}" data-list="${lists.indexOf(list)}" data-index="${index}">${empty ? 'Drop a step here' : ''}</div>`;
  }
  function renderList(list, depth) {
    lists.push(list); depthOf.set(list, depth);
    if (!list.length) return slot(list, 0, true);
    return slot(list, 0) + list.map((a, i) => card(a, depth) + slot(list, i + 1)).join('');
  }
  function card(a, depth) {
    const t = types[a.type] ?? {icon: '?', label: a.type}, edit = canEdit(), id = idOf(a);
    const layout = {scope: ' fd-stack', foreach: ' fd-stack', switch: ' fd-many', parallel: ' fd-many'}[a.type] ?? '';
    const inner = branches(a).map(b => `<div class="fd-branch${b.other ? ' fd-else' : ''}"><div class="fd-branch-title">${b.title}</div>${renderList(b.list, depth + 1)}</div>`).join('');
    const body = inner && `<div class="fd-branches${layout}">${inner}</div>`;
    const tools = edit ? `<span class="fd-tools"><button type="button" class="text" data-fd="up" title="Move up" aria-label="Move ${esc(a.name)} up">↑</button><button type="button" class="text" data-fd="down" title="Move down" aria-label="Move ${esc(a.name)} down">↓</button><button type="button" class="text" data-fd="remove" title="Delete" aria-label="Delete ${esc(a.name)}">✕</button></span>` : '';
    return `<div class="fd-card fd-t-${esc(a.type)}${a === selected ? ' selected' : ''}" data-card="${id}" draggable="${edit}" tabindex="0" role="button" aria-label="${esc(t.label)} ${esc(a.name)}">
<div class="fd-card-head"><span class="fd-icon">${t.icon}</span><div class="fd-card-text"><strong>${esc(a.name)}</strong><small>${esc(t.label)} · ${esc(summary(a))}${a.retry ? ` · retry ×${esc(a.retry.count ?? 3)}` : ''}</small></div>${tools}</div>${body}</div>`;
  }
  const cardIndex = new Map();
  function renderCanvas() {
    lists = []; depthOf.clear(); cardIndex.clear();
    for (const x of walk(model.actions)) cardIndex.set(idOf(x.action), x.action);
    $('fd-canvas').innerHTML = `<div class="fd-trigger"><span class="fd-icon">▶</span><div><strong>When the flow runs</strong><small>Run now or on a schedule · the run input is available as {{input}}</small></div></div>${renderList(model.actions, 1)}<div class="fd-end">End · ${count()} of ${maxActions} steps</div>`;
    $('fd-palette').classList.toggle('fd-readonly', !canEdit());
  }
  function changed() { renderCanvas(); if (mode === 'json') $('flow-definition').value = JSON.stringify(exportDefinition(), null, 2); }

  // ---- Properties panel ------------------------------------------------------------------------------------------
  const field = (label, prop, value, kind = 'text', extra = '') =>
    `<label>${label}<input data-prop="${prop}" data-kind="${kind}" value="${esc(value)}" ${extra}></label>`;
  const area = (label, prop, value, kind = 'text', rows = 3) =>
    `<label>${label}<textarea data-prop="${prop}" data-kind="${kind}" rows="${rows}" spellcheck="false">${esc(value)}</textarea></label>`;
  const select = (label, prop, value, options) =>
    `<label>${label}<select data-prop="${prop}" data-kind="text">${options.map(o => `<option value="${esc(o.value)}"${o.value === value ? ' selected' : ''}>${esc(o.text)}</option>`).join('')}</select></label>`;
  const check = (label, prop, value) =>
    `<label class="fd-check"><input type="checkbox" data-prop="${prop}" data-kind="bool"${value ? ' checked' : ''}> ${label}</label>`;
  function connectionSelect(a) {
    const kind = connectionKind[a.type], names = connections.filter(c => c.kind === kind).map(c => c.name);
    if (a.connection && !names.includes(a.connection)) names.unshift(a.connection);
    const options = names.map(n => ({value: n, text: n + (connections.some(c => c.kind === kind && c.name === n) ? '' : ' · not configured on this server')}));
    if (!options.length) return `<p class="fd-warn">No ${esc(kind)} connection is configured. Add one in server configuration; secrets stay there, never in the flow.</p>${field('Connection name', 'connection', a.connection || '')}`;
    return select('Connection', 'connection', a.connection || '', options);
  }
  function keyValues(label, prop, obj) {
    const rows = Object.entries(obj || {}).map(([k, v]) => kvRow(k, show(v))).join('');
    return `<div class="fd-kv" data-kv="${prop}"><span class="fd-kv-label">${label}</span><div class="fd-kv-rows">${rows}</div><button type="button" class="text" data-kv-add>+ Add</button></div>`;
  }
  const kvRow = (k, v) => `<div class="fd-kv-row"><input data-k placeholder="name" value="${esc(k)}" aria-label="Name"><input data-v placeholder="value or {{…}}" value="${esc(v)}" aria-label="Value"><button type="button" class="text" data-kv-remove aria-label="Remove">✕</button></div>`;

  function references(a) {
    const where = find(a); if (!where) return [];
    const refs = ['input', 'run.id'];
    if (where.ancestors.some(x => x.type === 'foreach')) refs.push('item', 'index');
    // Looping over received messages offers the message fields, including the lock token a dead-letter step needs.
    if (where.ancestors.some(x => x.type === 'foreach' && /\.messages\s*}}/.test(x.items || ''))) refs.push('item.body', 'item.messageId', 'item.lockToken', 'item.properties', 'item.deliveryCount');
    if (where.ancestors.some(x => x.type === 'scope' && [...walk(x.catch ?? [])].some(y => y.action === a))) refs.push('error.code', 'error.action');
    for (const name of new Set([...walk(model.actions)].filter(x => x.action.type === 'variable' && x.action.op === 'init' && x.action !== a).map(x => x.action.variable))) refs.push(`variables.${name}`);
    // Only earlier siblings of the step and of each enclosing step are in scope. Steps nested in an earlier loop live
    // in per-item scopes, and steps in a condition branch may not have run, so they are not offered.
    const levels = [];
    for (const node of [a, ...[...where.ancestors].reverse()]) {
      const list = find(node).list, level = [];
      for (const x of list.slice(0, list.indexOf(node))) {
        const n = x.name;
        if (x.type === 'http') level.push(`actions.${n}.body`, `actions.${n}.status`);
        else if (x.type === 'foreach') level.push(`actions.${n}.count`);
        else if (x.type === 'database' || x.type === 'compose') level.push(`actions.${n}`);
        else if (x.type === 'dbqueue' && x.operation === 'receive') level.push(`actions.${n}.messages`, `actions.${n}.sessionId`);
        else if (x.type === 'wait') level.push(`actions.${n}.signal`, `actions.${n}.by`, `actions.${n}.payload`, `actions.${n}.timedOut`);
        else if (x.type === 'flow') level.push(`actions.${n}.output`, `actions.${n}.jobId`);
        else if (x.type === 'scope') level.push(`actions.${n}.status`);
        else if (x.type === 'dbqueue' && x.operation !== 'deadletter') level.push(`actions.${n}.messageId`);
      }
      levels.unshift(level);
    }
    return refs.concat(...levels);
  }

  // Renaming a step rewrites {{actions.<old>…}} references in every step, so existing expressions keep working.
  function renameReferences(from, to) {
    const pattern = new RegExp(`(\\{\\{\\s*(?:(?:length|string)\\(\\s*)?actions\\.)${from}(?=[.\\[}\\s)])`, 'g');
    const rewrite = v => typeof v === 'string' ? v.replace(pattern, `$1${to}`)
      : Array.isArray(v) ? v.map(rewrite)
      : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, rewrite(x)])) : v;
    const nested = ['name', 'type', 'actions', 'else', 'catch', 'finally', 'default', 'branches', 'cases'];
    for (const {action} of walk(model.actions)) {
      for (const key of Object.keys(action)) if (!nested.includes(key)) action[key] = rewrite(action[key]);
      if (action.type === 'switch') for (const c of action.cases) c.value = rewrite(c.value);
    }
    if (model.output !== undefined) model.output = rewrite(model.output);
  }

  function renderProps() {
    const a = selected, panel = $('fd-props');
    if (!a || !find(a)) {
      selected = null;
      panel.innerHTML = `<h3>Settings</h3><p>Select a step to edit it. Drag steps from the palette onto the canvas, drop them inside a box such as <strong>For each</strong>, <strong>Condition</strong> or <strong>Scope</strong> to nest them, and drag cards to reorder.</p>${area('Result of the run · optional, JSON or text', 'output', show(model.output), 'smart', 4)}<p>The result is evaluated after the last step. A parent flow reads it as <code>{{actions.&lt;step&gt;.output}}</code>.</p><p>The JSON definition is generated for you; the JSON tab shows it.</p>`;
      if (!canEdit()) panel.querySelector('textarea').disabled = true;
      return;
    }
    const t = types[a.type];
    let html = `<h3>${t.icon} ${esc(t.label)}</h3><p>${esc(t.hint)}</p>${field('Step name', 'name', a.name, 'text', 'maxlength="64" required pattern="[A-Za-z][A-Za-z0-9_]{0,63}"')}<p class="fd-warn" id="fd-name-error" hidden></p>`;
    switch (a.type) {
      case 'http':
        html += connectionSelect(a) + `<div class="form-row">${select('Method', 'method', a.method || 'GET', ['GET', 'POST', 'PUT', 'PATCH', 'DELETE'].map(m => ({value: m, text: m})))}${field('Path under the connection', 'path', a.path || '')}</div>`
          + keyValues('Query string', 'query', a.query);
        if (['POST', 'PUT', 'PATCH'].includes(a.method)) html += area('Body · JSON or text', 'body', show(a.body), 'smart', 5);
        html += check('Fail the run on a non-success status', 'failOnStatus', a.failOnStatus !== false);
        break;
      case 'database':
        html += connectionSelect(a) + select('Mode', 'mode', a.mode || 'execute', [{value: 'execute', text: 'Execute · rows affected'}, {value: 'query', text: 'Query · rows'}, {value: 'scalar', text: 'Scalar · one value'}])
          + area('SQL · static text, use @parameters for values', 'commandText', a.commandText || '', 'text', 5) + keyValues('Parameters', 'parameters', a.parameters);
        break;
      case 'mail':
        html += connectionSelect(a) + field('To · comma separated', 'to', (a.to || []).join(', '), 'list') + field('Cc · comma separated', 'cc', (a.cc || []).join(', '), 'list')
          + field('Subject', 'subject', a.subject || '') + area('Body', 'body', a.body || '', 'text', 5) + check('HTML body', 'html', a.html === true);
        break;
      case 'foreach':
        html += field('List to loop over', 'items', a.items || '', 'text', 'placeholder="{{actions.list.body.items}}"') + field('Items at a time · 1–20', 'concurrency', a.concurrency ?? 1, 'number', 'type="number" min="1" max="20"');
        break;
      case 'condition': {
        const c = a.if ??= {op: 'equals'};
        html += field('Value', 'if.left', show(c.left), 'smart') + select('Comparison', 'if.op', c.op || 'equals', ops.map(o => ({value: o, text: o})));
        if (!['exists', 'notExists'].includes(c.op)) html += field('Compared with', 'if.right', show(c.right), 'smart');
        break;
      }
      case 'compose': html += area('Value · JSON or text', 'value', show(a.value), 'smart', 6); break;
      case 'fail': html += field('Error code', 'code', a.code || '', 'text', 'pattern="[A-Za-z][A-Za-z0-9_]{0,63}"'); break;
      case 'dbqueue': html += queueProps(a); break;
      case 'delay': {
        const until = a.until !== undefined;
        html += `<label>Continue<select data-prop="delay" data-kind="delay"><option value="seconds"${until ? '' : ' selected'}>after a number of seconds</option><option value="until"${until ? ' selected' : ''}>at a point in time</option></select></label>`
          + (until ? field('Time · ISO 8601, UTC without an offset', 'until', a.until, 'text', 'placeholder="2026-01-31T09:00:00Z or {{input.at}}"') : field('Seconds · up to 31 days', 'seconds', a.seconds ?? '', 'number', 'type="number" min="1" max="2678400"'));
        break;
      }
      case 'wait':
        html += field('Signals · comma separated, the first to arrive wins', 'signals', signalNames(a).join(', '), 'list') + field('Time limit · seconds, default 7 days', 'timeoutSeconds', a.timeoutSeconds ?? '', 'number', 'type="number" min="1" max="2678400"')
          + select('When the time is over', 'onTimeout', a.onTimeout || 'fail', [{value: 'fail', text: 'Fail the step'}, {value: 'continue', text: 'Continue · timedOut is true'}])
          + '<p>Operators send a signal from the run\'s details under <strong>Job activity</strong>, or with the API. The run holds no worker while it waits.</p>';
        break;
      case 'scope': html += '<p>When a step in <strong>Try</strong> fails, <strong>Catch</strong> runs with <code>{{error.code}}</code> and <code>{{error.action}}</code>, and the flow continues. <strong>Finally</strong> runs in both cases. Fill Catch, Finally or both.</p>'; break;
      case 'switch':
        html += field('Value', 'on', show(a.on), 'smart') + a.cases.map((c, i) => `<div class="fd-case"><label>Case ${i + 1} equals<input data-prop="${i}" data-kind="case" value="${esc(show(c.value))}"></label><button type="button" class="text" data-part-remove="${i}" aria-label="Remove case ${i + 1}">✕</button></div>`).join('')
          + '<button type="button" class="text" data-part-add>+ Add case</button>';
        break;
      case 'parallel':
        html += a.branches.map((_, i) => `<div class="fd-case"><span>Branch ${i + 1}</span><button type="button" class="text" data-part-remove="${i}" aria-label="Remove branch ${i + 1}">✕</button></div>`).join('') + '<button type="button" class="text" data-part-add>+ Add branch</button><p>The first failure stops the other branches. Variables cannot be written here.</p>';
        break;
      case 'variable':
        html += select('Operation', 'op', a.op || 'init', [{value: 'init', text: 'Create'}, {value: 'set', text: 'Set'}, {value: 'increment', text: 'Increase a number'}, {value: 'append', text: 'Append to a list or text'}])
          + field('Variable', 'variable', a.variable || '', 'text', 'maxlength="64" pattern="[A-Za-z][A-Za-z0-9_]{0,63}"') + area(a.op === 'increment' ? 'Amount · 1 when empty' : 'Value · JSON or text', 'value', show(a.value), a.op === 'increment' ? 'amount' : 'smart', 3)
          + `<p>Read it as <code>{{variables.${esc(a.variable || 'name')}}}</code>.</p>`;
        break;
      case 'flow':
        html += `<div class="form-row">${field('Flow', 'flow', a.flow || '', 'text', 'list="fd-flows" maxlength="120"')}${field('Version', 'version', a.version ?? '', 'number', 'type="number" min="1"')}</div><datalist id="fd-flows">${[...new Set(knownFlows)].map(n => `<option value="${esc(n)}">`).join('')}</datalist>`
          + keyValues('Input', 'input', a.input) + field('Attempts of the child job · 1–20', 'maxAttempts', a.maxAttempts ?? 3, 'number', 'type="number" min="1" max="20"');
        break;
    }
    if (retryable(a)) {
      const r = a.retry;
      html += `<label class="fd-check"><input type="checkbox" data-prop="retry" data-kind="retry"${r ? ' checked' : ''}> Retry this step when it fails</label>`;
      if (r) html += `<div class="form-row">${field('Retries · 1–10', 'retry.count', r.count ?? 3, 'number', 'type="number" min="1" max="10"')}${field('Wait · seconds', 'retry.interval', r.interval ?? 10, 'number', 'type="number" min="1" max="86400"')}</div>`
        + select('Pattern', 'retry.type', r.type || 'fixed', [{value: 'fixed', text: 'Same wait every time'}, {value: 'exponential', text: 'Double the wait each time'}])
        + (r.type === 'exponential' ? field('Longest wait · seconds', 'retry.maxInterval', r.maxInterval ?? 3600, 'number', 'type="number" min="1" max="86400"') : '');
    }
    const refs = references(a);
    html += `<div class="fd-refs"><span>Insert a value into the focused field</span><div>${refs.map(r => `<button type="button" class="fd-ref" data-ref="${esc(r)}">${esc(r)}</button>`).join('')}</div></div>`;
    panel.innerHTML = html;
    if (!canEdit()) for (const c of panel.querySelectorAll('input,select,textarea,button')) c.disabled = true;
    lastField = null;
  }

  function queueSelect(a) {
    const names = queues.filter(q => a.operation === 'send' || q.kind !== 'topic').map(q => q.name);
    if (a.queue && !names.includes(a.queue)) names.unshift(a.queue);
    if (!names.length) return `<p class="fd-warn">No DbQueue is listed. An Admin creates queues on the Queues screen; the name is fixed in the flow.</p>${field('Queue name', 'queue', a.queue || '', 'text', 'maxlength="120" pattern="[a-zA-Z][a-zA-Z0-9_.\\-]{0,119}"')}`;
    return select('Queue', 'queue', a.queue || '', names.map(n => ({value: n, text: n + (queues.some(q => q.name === n) ? '' : ' · not found on this server')})));
  }
  function queueProps(a) {
    let html = select('Operation', 'operation', a.operation || 'send', [{value: 'send', text: 'Send · published when the run succeeds'},
      {value: 'receive', text: 'Receive · completed when the run succeeds'}, {value: 'deadletter', text: 'Dead-letter a received message'}]) + queueSelect(a);
    if (a.operation === 'receive')
      return html + `<div class="form-row">${field('Messages · 1–100', 'maxMessages', a.maxMessages ?? 1, 'number', 'type="number" min="1" max="100"')}${field('Wait · 0–20 s', 'maxWaitSeconds', a.maxWaitSeconds ?? 0, 'number', 'type="number" min="0" max="20"')}</div>`
        + field('Session · empty takes the next free session', 'sessionId', a.sessionId || '')
        + '<p>Loop over <code>{{actions.' + esc(a.name) + '.messages}}</code> with <strong>For each</strong>. Messages not dead-lettered are completed when the run succeeds; a failed run returns them to the queue.</p>';
    if (a.operation === 'deadletter')
      return html + field('Lock token', 'lockToken', a.lockToken || '', 'text', 'placeholder="{{item.lockToken}}"') + field('Reason · up to 256 characters', 'reason', a.reason || '', 'text', 'maxlength="256"');
    return html + area('Body · JSON or text', 'body', show(a.body), 'smart', 5)
      + `<div class="form-row">${field('Message ID · for duplicate detection', 'messageId', a.messageId || '')}${field('Session', 'sessionId', a.sessionId || '')}</div>`
      + field('Correlation ID', 'correlationId', a.correlationId || '') + keyValues('Properties', 'properties', a.properties)
      + field('Delay · seconds', 'delaySeconds', a.delaySeconds ?? '', 'number', 'type="number" min="0" max="2678400"');
  }

  function setProp(a, path, value) {
    const keys = path.split('.'); let target = a;
    for (const k of keys.slice(0, -1)) target = target[k] ??= {};
    const last = keys.at(-1);
    const optional = ['cc', 'body', 'html', 'messageId', 'correlationId', 'sessionId', 'reason', 'output'];
    if (last === 'signals') delete a.signal;
    if (value === undefined || value === '' && optional.includes(last) && !(a.type === 'dbqueue' && last === 'body')) delete target[last]; else target[last] = value;
  }
  function readField(el) {
    switch (el.dataset.kind) {
      case 'bool': return el.checked;
      case 'number': return el.value === '' ? undefined : Number(el.value);
      case 'list': { const items = el.value.split(',').map(x => x.trim()).filter(Boolean); return items.length ? items : (['to', 'signals'].includes(el.dataset.prop) ? [] : undefined); }
      case 'smart': return smart(el.value);
      case 'amount': return el.value === '' ? undefined : smart(el.value);
      case 'retry': return el.checked ? {count: 3, interval: 10, type: 'fixed'} : undefined;
      default: return el.value;
    }
  }
  function readKeyValues(box) {
    const obj = {};
    for (const row of box.querySelectorAll('.fd-kv-row')) { const k = row.querySelector('[data-k]').value.trim(); if (k) obj[k] = smart(row.querySelector('[data-v]').value); }
    setProp(selected, box.dataset.kv, Object.keys(obj).length ? obj : undefined);
  }
  $('fd-props').addEventListener('focusin', e => { if (e.target.matches('input:not([type=checkbox]),textarea')) lastField = e.target; });
  $('fd-props').addEventListener('input', e => {
    if (!canEdit()) return;
    if (!selected) { if (e.target.dataset.prop === 'output') { setProp(model, 'output', readField(e.target)); changed(); } return; }
    const box = e.target.closest('[data-kv]');
    if (box) { readKeyValues(box); changed(); return; }
    const el = e.target.closest('[data-prop]'); if (!el || el.dataset.kind === 'delay') return;
    if (el.dataset.kind === 'case') { selected.cases[Number(el.dataset.prop)].value = smart(el.value); changed(); return; }
    if (el.dataset.prop === 'name') {
      const clash = [...walk(model.actions)].some(x => x.action !== selected && x.action.name === el.value);
      const error = !namePattern.test(el.value) ? 'Use a letter followed by letters, digits or _ (max 64).' : clash ? 'Another step already uses this name.' : '';
      $('fd-name-error').hidden = !error; $('fd-name-error').textContent = error;
      if (error) return;
      if (el.value !== selected.name) renameReferences(selected.name, el.value);
    }
    if (el.dataset.prop === 'commandText' && el.value.includes('{{')) { status('SQL text is static: put values in Parameters and reference them as @name.', true); }
    setProp(selected, el.dataset.prop, readField(el));
    changed();
  });
  // Selects and checkboxes can change which fields apply (method → body, op → right), so they re-render the panel.
  $('fd-props').addEventListener('change', e => {
    if (!e.target.matches('select,[type=checkbox]') || !selected || !canEdit()) return;
    if (selected.type === 'dbqueue' && e.target.dataset.prop === 'operation') {
      for (const key of Object.keys(selected)) if (!['name', 'type'].includes(key)) delete selected[key];
      Object.assign(selected, queueFields(e.target.value, $('fd-props').querySelector('[data-prop="queue"]')?.value ?? ''));
    } else if (e.target.dataset.kind === 'delay') {
      delete selected.seconds; delete selected.until;
      if (e.target.value === 'until') selected.until = ''; else selected.seconds = 60;
    } else setProp(selected, e.target.dataset.prop, readField(e.target));
    changed(); renderProps();
  });
  $('fd-props').addEventListener('click', e => {
    if (!selected || !canEdit()) return;
    if (e.target.closest('[data-kv-add]')) { e.target.closest('[data-kv]').querySelector('.fd-kv-rows').insertAdjacentHTML('beforeend', kvRow('', '')); return; }
    const parts = selected.type === 'switch' ? selected.cases : selected.type === 'parallel' ? selected.branches : null;
    if (parts && e.target.closest('[data-part-add]')) {
      const limit = selected.type === 'switch' ? 20 : 10;
      if (parts.length >= limit) { status(`At most ${limit}.`, true); return; }
      parts.push(selected.type === 'switch' ? {value: '', actions: []} : {actions: []}); changed(); renderProps(); return;
    }
    const part = e.target.closest('[data-part-remove]');
    if (parts && part) {
      const i = Number(part.dataset.partRemove), inside = [...walk(parts[i].actions)].length;
      if (inside && !confirm(`Delete this branch and the ${inside} step(s) inside it?`)) return;
      parts.splice(i, 1); changed(); renderProps(); return;
    }
    const remove = e.target.closest('[data-kv-remove]');
    if (remove) { const box = remove.closest('[data-kv]'); remove.parentElement.remove(); readKeyValues(box); changed(); return; }
    const ref = e.target.closest('[data-ref]'); if (!ref) return;
    const target = lastField ?? $('fd-props').querySelector('[data-prop]:not([data-prop="name"]):not(select):not([type=checkbox]), [data-v]');
    if (!target) return;
    const text = `{{${ref.dataset.ref}}}`, start = target.selectionStart ?? target.value.length, end = target.selectionEnd ?? start;
    target.value = target.value.slice(0, start) + text + target.value.slice(end);
    target.focus(); target.setSelectionRange(start + text.length, start + text.length);
    target.dispatchEvent(new Event('input', {bubbles: true}));
  });

  // ---- Editing operations ----------------------------------------------------------------------------------------
  function choose(a) { selected = a; renderCanvas(); renderProps(); }
  function insert(list, index, source) {
    if (!canEdit()) return;
    let a;
    if (source.kind === 'new') {
      if (count() >= maxActions) { status(`A flow can have at most ${maxActions} steps.`, true); return; }
      a = {name: uniqueName(source.type), type: source.type, ...types[source.type].create()};
    } else {
      a = cardIndex.get(source.id); if (!a) return;
      if (contains(a, list)) { status('A step cannot be moved inside itself.', true); return; }
    }
    const depth = depthOf.get(list) ?? 1;
    if (depth + nesting(a) > maxDepth) { status(`Steps can be nested at most ${maxDepth} levels deep.`, true); return; }
    if (source.kind === 'move') {
      const from = find(a).list, i = from.indexOf(a);
      from.splice(i, 1); if (from === list && i < index) index--;
    }
    list.splice(index, 0, a);
    choose(a); changed();
  }
  function addFromPalette(type) {
    let list = model.actions, index = list.length;
    if (selected && find(selected)) {
      if (children(selected).length) { list = children(selected)[0]; index = list.length; }
      else { const where = find(selected); list = where.list; index = list.indexOf(selected) + 1; }
    }
    if (!depthOf.has(list)) renderCanvas();
    insert(list, index, {kind: 'new', type});
  }

  $('fd-palette').insertAdjacentHTML('beforeend', Object.entries(types).map(([type, t]) =>
    `<button type="button" class="fd-tile fd-t-${type}" draggable="true" data-type="${type}" title="${esc(t.hint)}"><span class="fd-icon">${t.icon}</span><span><strong>${esc(t.label)}</strong><small>${esc(t.hint)}</small></span></button>`).join(''));
  $('fd-palette').addEventListener('dragstart', e => {
    const tile = e.target.closest('[data-type]'); if (!tile || !canEdit()) { e.preventDefault(); return; }
    dragging = {kind: 'new', type: tile.dataset.type};
    e.dataTransfer.setData('text/plain', tile.dataset.type); e.dataTransfer.effectAllowed = 'copy';
    document.body.classList.add('fd-dragging');
  });
  $('fd-palette').addEventListener('click', e => { const tile = e.target.closest('[data-type]'); if (tile) addFromPalette(tile.dataset.type); });

  const canvas = $('fd-canvas');
  canvas.addEventListener('dragstart', e => {
    const c = e.target.closest('[data-card]'); if (!c || !canEdit()) { e.preventDefault(); return; }
    dragging = {kind: 'move', id: c.dataset.card};
    e.dataTransfer.setData('text/plain', c.dataset.card); e.dataTransfer.effectAllowed = 'move';
    // Let the browser capture the drag image before the slots grow.
    setTimeout(() => document.body.classList.add('fd-dragging'));
  });
  const endDrag = () => { dragging = null; document.body.classList.remove('fd-dragging'); for (const s of canvas.querySelectorAll('.fd-slot.over')) s.classList.remove('over'); };
  document.addEventListener('dragend', endDrag);
  canvas.addEventListener('dragover', e => {
    const s = e.target.closest('.fd-slot'); if (!s || !dragging) return;
    e.preventDefault(); e.dataTransfer.dropEffect = dragging.kind === 'new' ? 'copy' : 'move';
    for (const o of canvas.querySelectorAll('.fd-slot.over')) if (o !== s) o.classList.remove('over');
    s.classList.add('over');
  });
  canvas.addEventListener('dragleave', e => { const s = e.target.closest('.fd-slot'); if (s && !s.contains(e.relatedTarget)) s.classList.remove('over'); });
  canvas.addEventListener('drop', e => {
    const s = e.target.closest('.fd-slot'); if (!s || !dragging) return;
    e.preventDefault();
    const source = dragging; endDrag();
    insert(lists[Number(s.dataset.list)], Number(s.dataset.index), source);
  });
  canvas.addEventListener('click', e => {
    const c = e.target.closest('[data-card]'); if (!c) return;
    const a = cardIndex.get(c.dataset.card), tool = e.target.closest('[data-fd]');
    if (!tool) { choose(a); return; }
    if (!canEdit()) return;
    const where = find(a), i = where.list.indexOf(a);
    if (tool.dataset.fd === 'remove') {
      const nested = [...walk(children(a).flat())].length;
      if (nested && !confirm(`Delete ${a.name} and the ${nested} step(s) inside it?`)) return;
      where.list.splice(i, 1); if (selected && !find(selected)) selected = null;
    } else {
      const j = tool.dataset.fd === 'up' ? i - 1 : i + 1;
      if (j < 0 || j >= where.list.length) return;
      [where.list[i], where.list[j]] = [where.list[j], where.list[i]];
    }
    changed(); renderProps();
  });
  canvas.addEventListener('keydown', e => {
    const c = e.target.closest('[data-card]'); if (!c || e.target !== c) return;
    if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); choose(cardIndex.get(c.dataset.card)); }
    if ((e.key === 'Delete' || e.key === 'Backspace') && canEdit()) { e.preventDefault(); c.querySelector('[data-fd="remove"]')?.click(); }
  });

  // ---- Designer / JSON modes -------------------------------------------------------------------------------------
  function load(definition) {
    if (!definition || !Array.isArray(definition.actions)) throw Error('Definition needs an "actions" array.');
    model = structuredClone(definition); selected = null;
    renderCanvas(); renderProps();
    $('flow-definition').value = JSON.stringify(exportDefinition(), null, 2);
  }
  function parseJson() { try { return JSON.parse($('flow-definition').value); } catch (e) { throw Error('Definition is not valid JSON: ' + e.message); } }
  function setMode(next) {
    if (next === mode) return;
    if (next === 'designer') { try { load(parseJson()); } catch (e) { status(e.message, true); return; } }
    else $('flow-definition').value = JSON.stringify(exportDefinition(), null, 2);
    mode = next;
    $('flow-designer').hidden = mode !== 'designer'; $('flow-json').hidden = mode !== 'json';
    for (const [id, m] of [['flow-mode-designer', 'designer'], ['flow-mode-json', 'json']]) {
      $(id).classList.toggle('active', m === mode); $(id).setAttribute('aria-selected', String(m === mode));
    }
  }
  $('flow-mode-designer').onclick = () => setMode('designer');
  $('flow-mode-json').onclick = () => setMode('json');
  const definition = () => mode === 'json' ? parseJson() : exportDefinition();

  $('flow-template').innerHTML = Object.entries(templates).map(([k, t]) => `<option value="${esc(k)}">${esc(t.title)}</option>`).join('');
  $('flow-template').onchange = () => {
    if (count() && !confirm('Replace the current steps with the template?')) return;
    try { load(templates[$('flow-template').value].definition); } catch (e) { status(e.message, true); }
  };
  load(templates['orders-sync'].definition);

  // ---- Registration, runs and list ------------------------------------------------------------------------------
  const input = () => { try { return JSON.parse($('flow-input').value || '{}'); } catch (e) { throw Error('Input is not valid JSON: ' + e.message); } };
  const selectedVersion = () => { if (!selectedFlow) throw Error('Select a flow version first.'); return selectedFlow; };

  async function refreshFlows() {
    // The queue list is optional: it is empty when the dbqueue module is disabled.
    const [flows, available, queueList] = await Promise.all([api(`/flows?page=${flowPage}`), api('/flows/connections'), api('/queues').catch(() => [])]);
    knownFlows = flows.map(f => f.name); connections = available; queues = Array.isArray(queueList) ? queueList : [];
    $('flow-connections').innerHTML = connections.length
      ? connections.map(c => `<span class="tag">${esc(c.kind)} · ${esc(c.name)}${c.ready ? '' : ' · incomplete settings'}</span>`).join(' ')
      : 'No connections configured. Add Flows:Http, Flows:Smtp or Operations:Connections entries in configuration.';
    $('flow-rows').innerHTML = flows.length ? flows.map(f => `<tr><td><strong>${esc(f.name)}</strong></td><td>v${f.version}</td>
      <td><span class="badge ${f.enabled ? 'succeeded' : 'cancelled'}">${f.enabled ? 'Enabled' : 'Disabled'}</span><small>sha256:${esc(f.definitionHash.slice(0, 12))}</small></td>
      <td><button class="text" data-flow-action="select" data-name="${esc(f.name)}" data-version="${f.version}">Select</button>
      <button class="text" data-flow-action="view" data-name="${esc(f.name)}" data-version="${f.version}">Open in designer</button>
      <button class="text" data-flow-action="${f.enabled ? 'disable' : 'enable'}" data-name="${esc(f.name)}" data-version="${f.version}">${f.enabled ? 'Disable' : 'Enable'}</button></td></tr>`).join('')
      : '<tr><td colspan="4" class="empty">No flows yet. Design one above and register version 1.</td></tr>';
    $('flows-page').textContent = `Page ${flowPage + 1}`; $('flows-prev').disabled = flowPage === 0; $('flows-next').disabled = flows.length < 50;
    flowPermissions();
  }
  function flowPermissions() {
    if (!sessionRoles) return;
    const admin = sessionRoles.includes('Admin'), operator = sessionRoles.includes('Operator');
    for (const id of ['flow-register', 'flow-name', 'flow-version', 'flow-template']) $(id).disabled = !admin;
    $('flow-definition').readOnly = !admin;
    for (const b of document.querySelectorAll('[data-flow-action="enable"],[data-flow-action="disable"]')) b.disabled = !admin;
    for (const id of ['flow-run', 'flow-schedule']) $(id).disabled = !operator || !selectedFlow;
    renderCanvas(); renderProps();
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
      load(f.definition); if (mode === 'json') $('flow-definition').value = JSON.stringify(f.definition, null, 2);
      $('flow-diagnostics').textContent = `Loaded ${f.name} v${f.version}. Versions are immutable: edit and register v${f.version + 1}.`;
      $('flows').scrollIntoView({behavior: 'smooth'});
    }, 'Flow loaded into the designer.');
    else act(async () => { await api(path + '/enabled', 'POST', {enabled: b.dataset.flowAction === 'enable'}); await refreshFlows(); }, 'Flow updated.');
  };
  const payload = () => { const f = selectedVersion(); return {flow: f.name, version: f.version, input: input()}; };
  $('flow-run').onclick = () => act(() => api('/jobs', 'POST', {type: 'runner.flow', payload: payload(), maxAttempts: Number($('flow-attempts').value)}),
    'Flow run queued. Follow it under Job activity.');
  $('flow-schedule').onclick = () => act(() => api('/schedules', 'POST', {type: 'runner.flow', payload: payload(),
    intervalSeconds: Number($('flow-interval').value), cron: $('flow-cron').value || null, timeZoneId: $('flow-timezone').value, misfirePolicy: 'Coalesce'}), 'Flow schedule created.');
  $('flows-prev').onclick = () => { flowPage = Math.max(0, flowPage - 1); refreshFlows().catch(e => status(e.message, true)); };
  $('flows-next').onclick = () => { flowPage++; refreshFlows().catch(e => status(e.message, true)); };
  $('flows-refresh').onclick = () => act(refreshFlows, 'Flows loaded.');

  // ---- Waiting runs: signal buttons in the job details dialog -----------------------------------------------------
  let detailJob = null;
  async function showWaits(job) {
    const waits = await api(`/flow-runs/${job.id}/waits`), box = $('job-extra');
    if (detailJob !== job.id || !$('job-detail').open) return; // another job was opened meanwhile
    box.hidden = !waits.length;
    box.innerHTML = waits.map(w => `<div class="flow-wait"><strong>${esc(w.step)} is waiting for ${w.signals.map(esc).join(' or ')}</strong><small>Until ${esc(new Date(w.timeoutUtc).toLocaleString())}</small>
<label>Note · optional<input data-signal-note maxlength="1000"></label><div>${w.signals.map(s => `<button type="button" data-signal="${esc(s)}">Send ${esc(s)}</button>`).join('')}</div></div>`).join('');
    if (!sessionRoles?.includes('Operator')) for (const c of box.querySelectorAll('button,input')) c.disabled = true;
  }
  document.addEventListener('runner:job-detail', e => {
    detailJob = e.detail.id;
    if (e.detail.type === 'runner.flow' && ['Pending', 'Running'].includes(e.detail.state)) showWaits(e.detail).catch(x => status(x.message, true));
  });
  $('job-extra').addEventListener('click', e => {
    const b = e.target.closest('[data-signal]'); if (!b) return;
    const id = detailJob, note = b.closest('.flow-wait').querySelector('[data-signal-note]').value.trim();
    act(async () => { await api(`/flow-runs/${id}/signals/${encodeURIComponent(b.dataset.signal)}`, 'POST', note ? {note} : {}); $('job-detail').close(); }, 'Signal sent. The run continues.');
  });
  const start = () => sessionRoles === null ? setTimeout(start, 200) : refreshFlows().catch(e => status(e.message, true));
  start();
})();
