'use strict';
const byId = id => document.getElementById(id);
const select = byId('devices');
const token = location.hash.slice(1) || sessionStorage.getItem('wpods-token');
if (location.hash) {
  sessionStorage.setItem('wpods-token', token);
  history.replaceState(null, '', location.pathname);
}
let current = null, busy = false, quitting = false, selection = '', controlsKey = '', devicesKey = '';
const controlInputs = [];
function error(message) { byId('error').textContent = message || ''; byId('error').hidden = !message; }
async function api(path, body) {
  const response = await fetch('/api/' + path, {
    method: body ? 'POST' : 'GET',
    headers: { Authorization: 'Bearer ' + token, ...(body ? { 'Content-Type': 'application/json' } : {}) },
    ...(body ? { body: JSON.stringify(body) } : {}),
  });
  if (response.status === 401) throw Error('This session has expired. Launch WPods again from your applications menu.');
  if (!response.ok) {
    const data = await response.json();
    throw Error(data.error || 'The request failed. Try again.');
  }
  return path === 'state' ? response.json() : null;
}
async function command(action, control, value) {
  if (busy && action !== 'cancel') return;
  if (action !== 'cancel') busy = true;
  error('');
  updateDisabled();
  try { await api('command', { action, device: selection, control, value }); }
  catch (e) { error(e.message); }
  finally { if (action !== 'cancel') busy = false; await refresh(); updateDisabled(); }
}
function updateDisabled() {
  const connected = current?.devices.find(d => d.id === selection)?.connected;
  byId('connect').disabled = busy || !selection;
  byId('disconnect').disabled = busy || !connected;
  byId('cancel').hidden = !current?.connecting;
  byId('autoPause').disabled = busy;
  select.disabled = busy;
  for (const input of controlInputs) input.disabled = busy || !current?.state?.ready;
}
function element(tag, text, className) {
  const node = document.createElement(tag);
  if (text !== undefined) node.textContent = text;
  if (className) node.className = className;
  return node;
}
function renderControls(controls) {
  const key = JSON.stringify(controls);
  if (controlsKey === key || busy || byId('controls').contains(document.activeElement)) return;
  controlsKey = key;
  controlInputs.length = 0;
  byId('controls').replaceChildren();
  for (const control of controls) {
    if (control.kind === 'flags') {
      const fieldset = element('fieldset');
      fieldset.append(element('legend', control.label));
      const checks = [];
      for (const choice of control.choices) {
        const label = element('label');
        const input = element('input'); input.type = 'checkbox';
        input.checked = (control.value & choice.value) !== 0;
        checks.push([input, choice.value]); controlInputs.push(input);
        input.addEventListener('change', () => command('set', control.id,
          checks.reduce((mask, [check, value]) => mask | (check.checked ? value : 0), 0)));
        label.append(input, document.createTextNode(choice.label)); fieldset.append(label);
      }
      byId('controls').append(fieldset);
      continue;
    }
    const label = element('label', undefined, 'row');
    const caption = element('span', control.label);
    let input;
    if (control.kind === 'select') {
      input = element('select');
      if (control.value === null) { const unknown = element('option', 'Not reported'); unknown.value = ''; input.append(unknown); }
      for (const choice of control.choices) {
        const option = element('option', choice.label); option.value = String(choice.value); input.append(option);
      }
      input.value = control.value === null ? '' : String(control.value);
    } else {
      input = element('input'); input.type = control.kind === 'toggle' ? 'checkbox' : 'range';
      if (control.kind === 'toggle') { input.checked = control.value === true; input.indeterminate = control.value === null; }
      else { input.min = '0'; input.max = '100'; input.value = String(control.value ?? 50); }
    }
    input.setAttribute('aria-label', control.label);
    input.addEventListener('change', () => command('set', control.id,
      control.kind === 'toggle' ? input.checked : Number(input.value)));
    label.append(caption, input); controlInputs.push(input);
    if (control.kind === 'range') {
      const output = element('output', control.value === null ? '—' : String(control.value));
      input.addEventListener('input', () => { output.textContent = input.value; });
      label.append(output);
    }
    byId('controls').append(label);
  }
}
function render(data) {
  if (quitting) return;
  current = data;
  const newDevicesKey = JSON.stringify(data.devices);
  if (newDevicesKey !== devicesKey) {
    devicesKey = newDevicesKey;
    select.replaceChildren();
    for (const device of data.devices) {
      const option = element('option', device.name + (device.connected ? ' · connected' : ''));
      option.value = device.id; select.append(option);
    }
  }
  if (!data.devices.some(d => d.id === selection)) selection = data.attached || data.devices[0]?.id || '';
  select.value = selection;
  byId('empty').hidden = data.devices.length !== 0;
  byId('autoPause').checked = data.autoPause;
  byId('status').textContent = !data.hasAdapter ? 'No Bluetooth adapter' : !data.powered ? 'Turn on Bluetooth'
    : data.connecting ? 'Connecting…' : data.attached ? 'Connected' : 'Ready to connect';
  if (data.error) error(data.error);
  const state = data.attached === selection ? data.state : null;
  byId('device').hidden = !state;
  if (state) {
    byId('name').textContent = state.name;
    byId('model').textContent = state.model;
    byId('batteries').replaceChildren();
    for (const [id, name] of [['left', 'Left'], ['right', 'Right'], ['case', 'Case'], ['headphones', 'Headphones']]) {
      const battery = state.batteries[id];
      if (id === 'headphones' ? battery.percent === null : state.batteries.headphones.percent !== null) continue;
      const card = element('div', name, 'battery');
      card.append(element('strong', battery.percent === null ? '—' : battery.percent + '%'));
      if (battery.status === 'Charging') card.append(document.createTextNode('Charging'));
      byId('batteries').append(card);
    }
    const earName = value => ({ InEar: 'In ear', OutOfEar: 'Out of ear', InCase: 'In case', Disconnected: 'Disconnected' })[value] || 'Not reported';
    byId('ears').textContent = state.batteries.headphones.percent !== null
      ? 'Head detection: ' + earName(state.ears.primary)
      : 'Left: ' + earName(state.ears.left) + ' · Right: ' + earName(state.ears.right);
    byId('heart').hidden = state.heartRate === 'Off';
    byId('heart').textContent = state.heartRate === 'Streaming' ? state.bpm + ' BPM'
      : ({ Starting: 'Waiting for heart rate…', NoReading: 'No heart rate reading. Check the fit and try again.', Failed: 'Heart rate failed. Try again.' })[state.heartRate] || '';
    renderControls(state.controls);
  }
  updateDisabled();
}
let polling = false;
async function refresh() {
  if (polling || quitting) return;
  polling = true;
  try { render(await api('state')); }
  catch (e) { if (!quitting) { byId('status').textContent = 'Unavailable'; error(e.message); } }
  finally { polling = false; }
}
select.addEventListener('change', () => { selection = select.value; controlsKey = ''; if (current) render(current); });
byId('connect').addEventListener('click', () => command('connect'));
byId('disconnect').addEventListener('click', () => command('disconnect'));
byId('cancel').addEventListener('click', () => command('cancel'));
byId('autoPause').addEventListener('change', () => command('autoPause', null, byId('autoPause').checked));
byId('quit').addEventListener('click', async () => {
  try {
    await api('command', { action: 'quit' });
    quitting = true;
    clearInterval(pollTimer);
    document.body.replaceChildren(element('main', 'WPods has stopped. You can close this tab.'));
  } catch (e) { error(e.message); }
});
refresh();
const pollTimer = setInterval(refresh, 1000);
